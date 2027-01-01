using Avalonia.Input;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.SubjectFraming;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using AvaImage = Avalonia.Controls.Image;
using AvaPoint = Avalonia.Point;
using BtlRect = Beutl.Graphics.Rect;

namespace Beutl.Views;

public partial class PlayerView
{
    private sealed class KeyFrameState<T>(KeyFrame<T>? previous, KeyFrame<T>? next)
    {
        public AddedKeyFrames Easings { get; init; } = new();
        public KeyFrameAnimation<T>? Animation { get; init; }
        public IComponentAnimation<T>? Components { get; init; }
        public MediaTime Time { get; init; }
        public KeyFrame<T>? Previous { get; } = previous;

        public KeyFrame<T>? Next { get; } = next;

        // Holds the parts beside the pair, unless they are held as they are now.
        public void Hold()
        {
            if (Animation is { } animation) Easings.HoldForDelta(animation, Previous, Next);
        }
    }

    // edit holds the parts beside the pair for all the states that one edit makes, so that a property that is found again
    // keeps what was held first.
    private static KeyFrameState<T>? FindKeyFramePair<T>(
        IProperty<T> property, IEditorClock clock, Scene scene, AddedKeyFrames? edit = null)
    {
        Rational rate = scene.GetFrameRate();
        MediaTime globalKeyTime = clock.CurrentTime.Value.RoundToFrame(rate, MidpointRounding.AwayFromZero);

        if (property.GetPropertyAnimation() is IComponentAnimation<T> components)
            return new(null, null) { Components = components, Time = globalKeyTime };

        if (property.GetKeyFrameAnimation() is KeyFrameAnimation<T> animation)
        {
            (KeyFrame<T>? previous, KeyFrame<T>? next) = AnimationOperations.FindKeyFramePair(animation, globalKeyTime, rate);
            var state = new KeyFrameState<T>(previous, next) { Animation = animation, Easings = edit ?? new() };
            state.Hold();
            return state;
        }

        return null;
    }

    private interface IMouseControlHandler
    {
        // Whether it does more than a press that ends where it began.
        bool IsDragging => true;

        void OnMoved(PointerEventArgs e);

        void OnPressed(PointerPressedEventArgs e);

        void OnReleased(PointerReleasedEventArgs e);

        void OnKeyDown(KeyEventArgs e)
        {
        }

        void OnKeyUp(KeyEventArgs e)
        {
        }

        void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
        }
    }

    private interface IEditingInteraction : IMouseControlHandler
    {
        void EndInteraction();
    }

    private class MouseControlHand : IMouseControlHandler
    {
        private bool _pressed;
        private AvaPoint _position;

        public required PlayerView View { get; init; }

        public required PlayerViewModel ViewModel { get; init; }

        private Player Player => View.Player;

        public void OnMoved(PointerEventArgs e)
        {
            if (_pressed)
            {
                AvaPoint position = e.GetPosition(Player);
                AvaPoint delta = position - _position;
                ViewModel.FrameMatrix.Value *= Matrix.CreateTranslation((float)delta.X, (float)delta.Y);

                _position = position;

                View.framePanel.Cursor = Cursors.HandGrab;
                e.Handled = true;
            }
        }

        public void OnReleased(PointerReleasedEventArgs e) => EndPan();

        public void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => EndPan();

        public void EndPan()
        {
            if (_pressed)
            {
                View.framePanel.Cursor = Cursors.Hand;
                _pressed = false;
            }
        }

        public void OnPressed(PointerPressedEventArgs e)
        {
            PointerPoint pointerPoint = e.GetCurrentPoint(Player);
            _pressed = pointerPoint.Properties.IsLeftButtonPressed || pointerPoint.Properties.IsMiddleButtonPressed;
            _position = pointerPoint.Position;
            if (_pressed)
            {
                View.framePanel.Cursor = Cursors.HandGrab;

                e.Handled = true;
            }
        }
    }

    private static readonly TimeSpan s_readOnlyNoticeTime = TimeSpan.FromSeconds(3);
    private readonly WeakReference<Drawable?> _lastSelected = new(null);
    private IMouseControlHandler? _mouseState;
    private PlayerViewModel? _temporaryHandPlayer;
    private long _readOnlyNoticeEnd;

    // Refuses edits of a locked or recovery-protected element, which saving would not write; one notice covers a drag.
    private bool RefusesEdit(IHierarchical? target)
    {
        Element? element = target as Element ?? target?.FindHierarchicalParent<Element>();
        if (element is null || ElementEditability.IsEditable(element)) return false;

        long now = Environment.TickCount64;
        if (now >= _readOnlyNoticeEnd)
        {
            _readOnlyNoticeEnd = now + (long)s_readOnlyNoticeTime.TotalMilliseconds;
            if (element.IsRecoveryProtected)
            {
                Notifications.ShowWarning(MessageStrings.RecoveryProtectedElementsTitle,
                    MessageStrings.RecoveryProtectedElementToolTip, s_readOnlyNoticeTime);
            }
            else
            {
                Notifications.ShowWarning(Strings.Lock, Strings.LayerIsLocked, s_readOnlyNoticeTime);
            }
        }

        return true;
    }

    private void FinishEditingInteraction()
    {
        if (_mouseState is not IEditingInteraction handler) return;
        // Release capture only after detaching the handler, so CaptureLost cannot roll it back.
        _mouseState = null;
        handler.EndInteraction();
    }

    private void EndTemporaryHand()
    {
        if (_temporaryHandPlayer is not { } player) return;

        _temporaryHandPlayer = null;
        if (_mouseState is MouseControlHand pan) pan.EndPan();
        _mouseState = null;
        player.EndTemporaryHand();
    }

    private void ZoomFrameAtPointer(PointerWheelEventArgs e, PlayerViewModel viewModel)
    {
        const float ZoomSpeed = 1.2f;
        ZoomFrameAt(viewModel, MathF.Pow(ZoomSpeed, (float)e.Delta.Y), e.GetPosition(framePanel));
        e.Handled = true;
    }

    private static void PanFrameByWheel(PointerWheelEventArgs e, PlayerViewModel viewModel)
    {
        AvaPoint delta = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            ? new AvaPoint(e.Delta.Y, e.Delta.X) : new AvaPoint(e.Delta.X, e.Delta.Y);
        viewModel.FrameMatrix.Value *= Matrix.CreateTranslation((float)delta.X * 24, (float)delta.Y * 24);
        e.Handled = true;
    }

    private void OnFramePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is PlayerViewModel viewModel)
        {
            if (HandleFrameOnlyWheel(e, viewModel))
                return;

            // The same modifier zooms the timeline and the graph editor, so it works with every preview tool.
            if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            {
                ZoomFrameAtPointer(e, viewModel);
                return;
            }

            if (viewModel.PathEditor.IsVisible.Value)
            {
                PanFrameByWheel(e, viewModel);
                return;
            }

            if (viewModel.IsHandMode.Value)
                ZoomFrameAtPointer(e, viewModel);
            // During a drag (a held left or right button) the wheel step would commit the drag's unfinished edit
            // with its own.
            else if (viewModel.IsCameraMode.Value)
            {
                if (e.GetCurrentPoint(null).Properties is { IsLeftButtonPressed: false, IsRightButtonPressed: false })
                    CreateCameraHandler(viewModel).OnWheelChanged(e);
            }
            // A frame that fits has nowhere to go, and a stray scroll should not knock it off center.
            else if (viewModel.FrameMatrix.Value != Matrix.Identity)
                PanFrameByWheel(e, viewModel);
        }
    }

    private void OnFrameMagnify(object? sender, PointerDeltaEventArgs e)
    {
        if (DataContext is PlayerViewModel viewModel && NativeScrollInput.TryGetMagnifyFactor(e, out double factor))
        {
            ZoomFrameAt(viewModel, (float)factor, e.GetPosition(framePanel));
            e.Handled = true;
        }
    }

    private void OnFrameKeyDown(object? sender, KeyEventArgs e)
    {
        if (HandleColorMatchKey(e) || HandleSubjectPickKey(e) || HandleBrushKey(e) || HandlePersonPickKey(e))
        {
            e.Handled = true;
            return;
        }

        if (_mouseState is not null)
        {
            _mouseState.OnKeyDown(e);
            return;
        }

        // The property tab ends the adding of inputs as well, but it can be in another window.
        if (e.Key == Key.Escape && DataContext is PlayerViewModel { AddsSceneInputs.Value: true } adding)
        {
            adding.EditViewModel.GetRequiredService<IPropertyLinkSelection>().FinishLinkSelection();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape
            && DataContext is PlayerViewModel { IsCameraMode.Value: true, HasSelected3DObject.Value: true } vm)
        {
            vm.Clear3DSelection();
            e.Handled = true;
        }
        else if (DataContext is PlayerViewModel viewModel && HandleSelectionKey(viewModel, e))
        {
            e.Handled = true;
        }
    }

    private void OnFrameKeyUp(object? sender, KeyEventArgs e)
    {
        HandleBrushKeyUp(e);
        _mouseState?.OnKeyUp(e);
    }

    private void OnFramePointerMoved(object? sender, PointerEventArgs e)
    {
        MarkLinesAt(_mouseState is null && _textEdit is null ? e.GetPosition(image) : null);
        if (_mouseState is null)
        {
            if (ShowInputTargetAt(e) || ShowPersonAt(e.GetPosition(image))) return;
            if (_textEdit is not null) ShowTextCursor(e);
            else if (!ShowMotionPathCursor(e)) ShowGradientCursor(e);
            return;
        }

        _mouseState.OnMoved(e);
        UpdateSelectionBar();
    }

    private void OnFramePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // OnFramePointerReleased nulls _mouseState on the normal path; this only fires when capture
        // was taken away externally before Release reached us.
        _mouseState?.OnPointerCaptureLost(e);
        _mouseState = null;
        _pressedPerson = null;
        UpdateSelectionBar();
        _frameOnlyPressPosition = null;
        EndTemporaryHand();
    }

    private void OnFramePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // The end of the press gives the capture back, which forgets the person.
        PickablePerson? person = _mouseState is { IsDragging: false } ? _pressedPerson : null;
        _mouseState?.OnReleased(e);
        _mouseState = null;
        PickPressedPerson(person);
        UpdateSelectionBar();

        if (_temporaryHandPlayer is not null && !e.GetCurrentPoint(null).Properties.IsMiddleButtonPressed)
        {
            EndTemporaryHand();
        }
    }

    private IMouseControlHandler CreateMouseHandler(PlayerViewModel viewModel)
    {
        if (viewModel.IsHandMode.Value)
        {
            return new MouseControlHand { ViewModel = viewModel, View = this };
        }
        else if (viewModel.IsCameraMode.Value)
        {
            return CreateCameraHandler(viewModel);
        }
        else if (viewModel.IsNoteMode.Value)
        {
            return new MouseControlNote(this, viewModel);
        }
        else
        {
            return new MouseControlCrop { ViewModel = viewModel, View = this };
        }
    }

    private MouseControl3DCamera CreateCameraHandler(PlayerViewModel viewModel)
    {
        return new MouseControl3DCamera
        {
            ViewModel = viewModel,
            Clock = viewModel.EditViewModel.GetRequiredService<IEditorClock>(),
            EditorSelection = viewModel.EditViewModel.GetRequiredService<IEditorSelection>(),
            View = this
        };
    }

    private MouseControlTransformHandles CreateTransformHandlesHandler(
        PlayerViewModel viewModel, TransformHandlesOverlay.HandleKind kind)
    {
        return new MouseControlTransformHandles
        {
            View = this,
            ViewModel = viewModel,
            Clock = viewModel.EditViewModel.GetRequiredService<IEditorClock>(),
            EditorSelection = viewModel.EditViewModel.GetRequiredService<IEditorSelection>(),
            Kind = kind,
        };
    }

    private void OnFramePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(null);
        if (DataContext is PlayerViewModel viewModel)
        {
            // A press beside the text ends its editing, and is then for what is there.
            if (_textEdit is { } edit && point.Properties.IsLeftButtonPressed)
            {
                if (CreateTextHandler(e.GetPosition(image)) is { } textHandler)
                {
                    _mouseState = textHandler;
                    textHandler.OnPressed(e);
                    return;
                }

                edit.End();
            }

            if (point.Properties.IsLeftButtonPressed || point.Properties.IsMiddleButtonPressed
                || (viewModel.IsCameraMode.Value && point.Properties.IsRightButtonPressed))
            {
                framePanel.Focus(NavigationMethod.Pointer, e.KeyModifiers);
            }

            // With any tool but the hand, which still moves the frame.
            if (point.Properties.IsLeftButtonPressed && CreateInputHandler(viewModel) is { } inputHandler)
            {
                _mouseState = inputHandler;
                inputHandler.OnPressed(e);
                return;
            }

            if (viewModel.IsCameraMode.Value)
            {
                if (viewModel.IsPlaybackActive)
                {
                    FinishEditingInteraction();
                    e.Handled = true;
                    return;
                }

                if (point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed)
                {
                    _mouseState = CreateMouseHandler(viewModel);
                    _mouseState.OnPressed(e);
                }

                return;
            }

            if (point.Properties.IsLeftButtonPressed || point.Properties.IsMiddleButtonPressed)
            {
                if (point.Properties.IsMiddleButtonPressed)
                {
                    _temporaryHandPlayer = viewModel;
                    viewModel.BeginTemporaryHand();
                }

                // In Move mode, left button funnels through MouseControlTransformHandles whether or not
                // it hit a handle (Kind == None takes the hit-test/double-click/translate-drag path).
                if (viewModel.IsMoveMode.Value && point.Properties.IsLeftButtonPressed)
                {
                    // Playback owns the render dispatcher until its producer exits. A synchronous
                    // hit-test here would block the UI until playback ends.
                    if (viewModel.IsPlaybackActive)
                    {
                        e.Handled = true;
                        return;
                    }

                    AvaPoint imagePoint = e.GetCurrentPoint(image).Position;
                    // The pins lie over the handles.
                    if (markerOverlay.HitTest(e.GetPosition(markerOverlay)) is { } pinned)
                    {
                        _mouseState = new MouseControlMarkerPin(this, viewModel, pinned);
                        _mouseState.OnPressed(e);
                        return;
                    }

                    if (CreateGradientHandler(viewModel, imagePoint) is { } gradientHandler)
                    {
                        _mouseState = gradientHandler;
                        gradientHandler.OnPressed(e);
                        return;
                    }

                    if (CreateMotionPathHandler(viewModel, imagePoint, e.ClickCount) is { } motionPathHandler)
                    {
                        _mouseState = motionPathHandler;
                        motionPathHandler.OnPressed(e);
                        return;
                    }

                    if (transformHandlesOverlay.HitTestEditingHandle(imagePoint) is { } editingHandle)
                    {
                        _mouseState = new MouseControlEditingHandle(this, viewModel, editingHandle.Provider, editingHandle.Handle);
                        _mouseState.OnPressed(e);
                        return;
                    }
                    _pressedPerson = e.ClickCount == 1 ? _pointedPerson : null;
                    TransformHandlesOverlay.HandleKind kind = transformHandlesOverlay.HitTest(imagePoint);
                    var handler = CreateTransformHandlesHandler(viewModel, kind);
                    _mouseState = handler;
                    handler.OnPressed(e);
                    // What lies on a person is pressed in their place.
                    if (handler.Drawable?.FindHierarchicalParent<Element>() != _pressedPerson?.Element) _pressedPerson = null;
                    // A press with no hit-test answer keeps the drawable the handles follow, and one that edits a text has set it.
                    if (!handler.TimedOut && _textEdit is null)
                        _lastSelected.SetTarget(handler.Drawable);
                    UpdateSelectionBar();
                    return;
                }

                _mouseState = CreateMouseHandler(viewModel);
                _mouseState.OnPressed(e);
            }
        }
    }
}
