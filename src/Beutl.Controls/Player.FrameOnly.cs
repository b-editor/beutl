using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Beutl.Controls;

// The frame-only view: the content takes the whole control, the rails are hidden, and the footer lies over the
// bottom of the content while the pointer moves, like a video player's controls.
public partial class Player
{
    private const string FrameOnlyClass = ":frameonly";

    // While the footer shows over the content in the frame-only view.
    private const string RevealedClass = ":revealed";

    // How long the footer stays after the pointer stops, unless something in it is in use.
    internal static TimeSpan FooterRevealDuration { get; set; } = TimeSpan.FromSeconds(2);

    private Control? _footerHost;
    private DispatcherTimer? _revealTimer;
    private Point? _lastPointerPosition;
    private bool _footerPressed;
    private int _revealHolds;

    /// <summary>
    /// Gets or sets whether the content takes the whole control: the rails are hidden, and the footer lies over the
    /// content only while <see cref="IsFooterRevealed"/>.
    /// </summary>
    [GeneratedStyledProperty]
    internal partial bool IsFrameOnly { get; set; }

    /// <summary>Gets whether the footer shows over the content in the frame-only view.</summary>
    [GeneratedDirectProperty]
    internal partial bool IsFooterRevealed { get; private set; }

    /// <summary>
    /// Shows the footer in the frame-only view, and hides it again once the pointer has been still for a while and
    /// nothing in it is in use.
    /// </summary>
    internal void RevealFooter()
    {
        if (!IsFrameOnly)
            return;

        SetFooterRevealed(true);
        _revealTimer ??= CreateRevealTimer();
        _revealTimer.Stop();
        _revealTimer.Start();
    }

    /// <summary>
    /// Keeps the footer shown until the returned object is disposed, as while a list opened from it is open: the list
    /// lies outside the control, so the pointer over it leaves the footer.
    /// </summary>
    internal IDisposable HoldFooterRevealed()
    {
        _revealHolds++;
        RevealFooter();
        return new RevealHold(this);
    }

    private DispatcherTimer CreateRevealTimer()
    {
        var timer = new DispatcherTimer { Interval = FooterRevealDuration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (IsFooterInUse)
                timer.Start();
            else
                SetFooterRevealed(false);
        };
        return timer;
    }

    // A press holds the pointer, and the footer reports it gone until the release.
    private bool IsFooterInUse =>
        _revealHolds > 0
        || _footerPressed
        || _footerHost?.IsPointerOver == true
        || PseudoClasses.Contains(EditingClass)
        || HasKeyboardFocusInFooter;

    // A control the keyboard moved to in the footer keeps it shown, so that what Space would press stays in sight. One a
    // click focused does not, or the footer would stay after every click on it until the frame took the focus.
    private bool HasKeyboardFocusInFooter =>
        _footerHost?.IsKeyboardFocusWithin == true
        && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is StyledElement focused
        && focused.Classes.Contains(":focus-visible");

    private void SetFooterRevealed(bool value)
    {
        IsFooterRevealed = value;
        PseudoClasses.Set(RevealedClass, value);
    }

    private void OnIsFrameOnlyChanged(bool frameOnly)
    {
        PseudoClasses.Set(FrameOnlyClass, frameOnly);
        UpdateContentMargin();
        _footerPressed = false;
        _lastPointerPosition = null;
        if (frameOnly)
        {
            // Shown at first, so that a view entered from the keyboard says where its controls went.
            RevealFooter();
        }
        else
        {
            _revealTimer?.Stop();
            SetFooterRevealed(false);
        }
    }

    private void AttachFooterHost(Control? host)
    {
        _footerHost?.RemoveHandler(PointerPressedEvent, OnFooterPointerPressed);
        _footerHost?.RemoveHandler(GotFocusEvent, OnFooterGotFocus);
        _footerHost = host;
        _footerHost?.AddHandler(
            PointerPressedEvent,
            OnFooterPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );
        _footerHost?.AddHandler(GotFocusEvent, OnFooterGotFocus, handledEventsToo: true);
    }

    // Tab can move into the footer from outside while it is hidden, and the focus there must be in sight.
    private void OnFooterGotFocus(object? sender, FocusChangedEventArgs e) => RevealFooter();

    private void OnFooterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsFrameOnly)
            _footerPressed = true;
    }

    // The parts under the pointer may take its moves and releases, so these listen to handled ones too.
    private void AttachFrameOnlyPointerHandlers()
    {
        AddHandler(PointerMovedEvent, OnAnyPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnAnyPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnAnyPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnAnyPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!IsFrameOnly)
            return;

        // Only a real move shows the footer. The footer appearing or going under a still pointer must not show it again.
        Point position = e.GetPosition(this);
        if (_lastPointerPosition == position)
            return;

        _lastPointerPosition = position;
        RevealFooter();
    }

    private void OnAnyPointerReleased(object? sender, RoutedEventArgs e)
    {
        if (!_footerPressed)
            return;

        _footerPressed = false;
        RevealFooter();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        // A press reads as the pointer leaving the parts above the pressed one, until the release.
        if (!IsFrameOnly || e.Pointer.Captured is not null)
            return;

        _lastPointerPosition = null;
        if (!IsFooterInUse)
        {
            _revealTimer?.Stop();
            SetFooterRevealed(false);
        }
    }

    private sealed class RevealHold(Player owner) : IDisposable
    {
        private Player? _owner = owner;

        public void Dispose()
        {
            if (_owner is not { } player)
                return;

            _owner = null;
            player._revealHolds--;
            // The timer starts over, so the footer stays a moment after the list closes.
            player.RevealFooter();
        }
    }
}
