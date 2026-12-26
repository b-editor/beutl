using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Beutl.Editor.Components.Helpers;

internal static partial class NativeScrollInput
{
    private static readonly Dictionary<TopLevel, WheelGestureTracker> s_wheelGestures = [];
    private static Pointer? s_gesturePointer;

    public static IDisposable? Attach(TopLevel root)
    {
        IDisposable gestureTracking = AttachWheelGestureTracking(root);
        IDisposable? windows =
            OperatingSystem.IsWindows() && root.TryGetPlatformHandle()?.HandleDescriptor == "HWND"
                ? Windows.Attach(root)
                : null;
        if (windows == null)
            return gestureTracking;
        return System.Reactive.Disposables.Disposable.Create(() =>
        {
            try
            {
                windows.Dispose();
            }
            finally
            {
                gestureTracking.Dispose();
            }
        });
    }

    // Keeps the native scroll input of control's window attached while control is in a visual tree and the window is
    // open. Tests pass attach to stand in for Attach.
    public static void AttachWhileShown(Visual control, Func<TopLevel, IDisposable?>? attach = null)
    {
        attach ??= Attach;
        TopLevel? root = null;
        IDisposable? registration = null;
        control.AttachedToVisualTree += (_, _) =>
        {
            Detach();
            if (TopLevel.GetTopLevel(control) is not { } shownIn)
                return;
            registration = attach(shownIn);
            root = shownIn;
            root.Closed += OnRootClosed;
        };
        control.DetachedFromVisualTree += (_, _) => Detach();

        void OnRootClosed(object? sender, EventArgs e) => Detach();

        void Detach()
        {
            if (root != null)
                root.Closed -= OnRootClosed;
            root = null;
            registration?.Dispose();
            registration = null;
        }
    }

    // Call synchronously from PointerWheelChanged: wheel gesture events, inertia, platform delta info and
    // Windows' current input message all describe the event currently being dispatched.
    public static bool UsesGestureAxes(PointerWheelEventArgs e)
    {
        if (e.Source is not Visual source || TopLevel.GetTopLevel(source) is not { PlatformImpl: not null } root)
        {
            return false;
        }

        if (
            e.PlatformDeltaInfo.Format == KnownPointerWheelPlatformDeltaFormats.MacOS
            && e.PlatformDeltaInfo.Unit == PointerWheelPlatformDeltaUnit.Lines
        )
        {
            return false;
        }

        if (
            e.IsInertial
            || (s_wheelGestures.TryGetValue(root, out WheelGestureTracker? tracker) && tracker.IsGestureActive(e))
        )
        {
            return true;
        }

        if (IsContinuousLinuxScroll(e.PlatformDeltaInfo))
        {
            return true;
        }

        if (OperatingSystem.IsWindows() && root.TryGetPlatformHandle()?.HandleDescriptor == "HWND")
        {
            return Windows.IsTouchpadScroll();
        }

        return false;
    }

    internal static bool IsContinuousLinuxScroll(PointerWheelPlatformDeltaInfo deltaInfo)
    {
        return (
                deltaInfo.Format == KnownPointerWheelPlatformDeltaFormats.X11
                && deltaInfo.Unit == PointerWheelPlatformDeltaUnit.DeviceUnits
            )
            || (
                deltaInfo.Format == KnownPointerWheelPlatformDeltaFormats.Wayland
                && deltaInfo.Unit == PointerWheelPlatformDeltaUnit.Pixels
            );
    }

    // Delivers a pinch as Avalonia delivers a native trackpad magnification on macOS, so the views
    // that zoom on a Mac pinch zoom by the same handlers. The element under the pointer, or its first
    // enabled ancestor, receives the event; pointer capture is not consulted.
    internal static bool RaiseMagnify(
        TopLevel root,
        Point position,
        double magnification,
        KeyModifiers modifiers,
        ulong timestamp
    )
    {
        IInputElement? source = root.InputHitTest(position, enabledElementsOnly: false);
        while (source is { IsEffectivelyEnabled: false })
        {
            source = (source as Visual)?.GetVisualParent() as IInputElement;
        }

        if (source == null)
            return false;
        s_gesturePointer ??= new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var e = new PointerDeltaEventArgs(
            InputElement.PointerTouchPadGestureMagnifyEvent,
            source,
            s_gesturePointer,
            root,
            position,
            timestamp,
            PointerPointProperties.None,
            modifiers,
            new Vector(magnification, magnification)
        );
        source.RaiseEvent(e);
        return e.Handled;
    }

    // A magnification is the relative scale change (macOS's, and RaiseMagnify's factor - 1), not a wheel delta.
    internal static bool TryGetMagnifyFactor(PointerDeltaEventArgs e, out double factor)
    {
        factor = 1 + e.Delta.X;
        return double.IsFinite(factor) && factor > 0;
    }

    private static IDisposable AttachWheelGestureTracking(TopLevel root)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!s_wheelGestures.TryGetValue(root, out WheelGestureTracker? tracker))
        {
            tracker = new WheelGestureTracker(root, () => s_wheelGestures.Remove(root));
            s_wheelGestures.Add(root, tracker);
        }

        return tracker.Acquire();
    }

    // Tracks continuous touchpad scroll gestures per top level using Avalonia's started/ended wheel gesture events.
    // Avalonia latches all wheel events of a gesture onto the element that received the started event until it ends
    // or leaves the visual tree.
    private sealed class WheelGestureTracker
    {
        private readonly TopLevel _root;
        private readonly Action _onReleased;
        private int _owners;
        private bool _detached;
        private object? _activeSource;
        private IPointer? _activePointer;
        private Visual? _activeVisual;

        public WheelGestureTracker(TopLevel root, Action onReleased)
        {
            _root = root;
            _onReleased = onReleased;
            _root.AddHandler(
                InputElement.PointerTouchPadWheelGestureStartedEvent,
                OnStarted,
                RoutingStrategies.Bubble,
                handledEventsToo: true
            );
            _root.AddHandler(
                InputElement.PointerTouchPadWheelGestureEndedEvent,
                OnEnded,
                RoutingStrategies.Bubble,
                handledEventsToo: true
            );
            _root.Closed += OnClosed;
        }

        public IDisposable Acquire()
        {
            _owners++;
            bool disposed = false;
            return System.Reactive.Disposables.Disposable.Create(() =>
            {
                Dispatcher.UIThread.VerifyAccess();
                if (disposed)
                    return;
                disposed = true;
                if (--_owners == 0)
                    Detach();
            });
        }

        public bool IsGestureActive(PointerWheelEventArgs e)
        {
            if (_activeSource == null)
                return false;
            if (_activeVisual != null && TopLevel.GetTopLevel(_activeVisual) != _root)
            {
                ClearActive();
                return false;
            }

            return ReferenceEquals(e.Source, _activeSource) && ReferenceEquals(e.Pointer, _activePointer);
        }

        private void OnStarted(object? sender, PointerTouchPadWheelGestureStartedEventArgs e)
        {
            ClearActive();
            _activeSource = e.Source;
            _activePointer = e.Pointer;
            if (e.Source is Visual visual)
            {
                _activeVisual = visual;
                _activeVisual.DetachedFromVisualTree += OnActiveVisualDetached;
            }
        }

        private void OnEnded(object? sender, PointerTouchPadWheelGestureEndedEventArgs e)
        {
            if (ReferenceEquals(e.Source, _activeSource) && ReferenceEquals(e.Pointer, _activePointer))
            {
                ClearActive();
            }
        }

        private void OnActiveVisualDetached(object? sender, VisualTreeAttachmentEventArgs e) => ClearActive();

        private void OnClosed(object? sender, EventArgs e) => Detach();

        private void ClearActive()
        {
            if (_activeVisual != null)
            {
                _activeVisual.DetachedFromVisualTree -= OnActiveVisualDetached;
                _activeVisual = null;
            }

            _activeSource = null;
            _activePointer = null;
        }

        private void Detach()
        {
            if (_detached)
                return;
            _detached = true;
            ClearActive();
            _root.RemoveHandler(InputElement.PointerTouchPadWheelGestureStartedEvent, OnStarted);
            _root.RemoveHandler(InputElement.PointerTouchPadWheelGestureEndedEvent, OnEnded);
            _root.Closed -= OnClosed;
            _onReleased();
        }
    }
}
