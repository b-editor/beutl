using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using BtlPoint = Beutl.Graphics.Point;

namespace Beutl.Views;

// Markers pinned to points of the frame. "Add marker here" in the frame's menu pins one where the menu was opened, at the
// frame shown; with the move tool, a click on a pin edits it and a drag moves it across the frame.
public partial class PlayerView
{
    // How far, in pixels of the view, the pointer moves before a press on a pin becomes a drag, leaving a click to edit it.
    private const double PinDragThreshold = 4;

    // The point of the frame under the last right press, which the menu that press opens takes.
    private BtlPoint? _rightPressFramePoint;

    // The same point of the preview image, which can be beside the frame.
    private AvaPoint? _rightPressImagePoint;

    // The pin under it. As a click, a right click finds the pins with the move tool, and none in the frame-only view, which hides them.
    private SceneMarker? _rightPressPin;

    // The point of the frame the open menu was opened at, or null for a menu opened from the keyboard or off the frame.
    private BtlPoint? _menuFramePoint;

    private void SetupMarkerPins()
    {
        // Ahead of the menu, which opens on the release.
        framePanel.AddHandler(PointerPressedEvent, RememberMenuPoint, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void RememberMenuPoint(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(framePanel).Properties.IsRightButtonPressed)
        {
            _rightPressFramePoint = FramePointUnder(e);
            _rightPressImagePoint = e.GetPosition(image);
            _rightPressPin = DataContext is PlayerViewModel { IsMoveMode.Value: true, IsFrameOnlyView.Value: false }
                ? markerOverlay.HitTest(e.GetPosition(markerOverlay))
                : null;
        }
    }

    // Called as the frame's menu opens. The press is used up, so a menu opened next from the keyboard has no point.
    private void TakeMenuFramePoint()
    {
        _menuFramePoint = _rightPressFramePoint;
        _rightPressFramePoint = null;
        _rightPressImagePoint = null;
        _rightPressPin = null;
    }

    private bool OpenPinMenu(SceneMarker? pin)
    {
        if (pin is null || DataContext is not PlayerViewModel viewModel) return false;

        MarkerEditing.ShowMenu(framePanel, () => ShowPinEditor(viewModel, pin), () => RemovePin(viewModel, pin));
        return true;
    }

    private static void RemovePin(PlayerViewModel viewModel, SceneMarker marker)
    {
        if (viewModel.Scene?.Markers.Remove(marker) == true)
            viewModel.EditViewModel.GetRequiredService<HistoryManager>().Commit(CommandNames.RemoveMarker);
    }

    private void OnAddMarkerHereClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel { Scene: { } scene } viewModel || _menuFramePoint is not { } point) return;

        Rational rate = viewModel.GetFrameRate();
        MediaTime time = viewModel.CurrentFrame.Value.RoundToFrame(rate, MidpointRounding.AwayFromZero);
        if (time < MediaTime.Zero) time = MediaTime.Zero;

        var marker = new SceneMarker(time, MarkerEditing.DefaultName(scene.Markers.Count)) { Position = { Value = point } };
        HistoryManager history = viewModel.EditViewModel.GetRequiredService<HistoryManager>();
        scene.Markers.Add(marker);
        history.Commit(CommandNames.AddMarker);
        // The menu closes on the click, and the marker's editor opens at its pin once it has.
        Dispatcher.UIThread.Post(() => ShowPinEditor(viewModel, marker), DispatcherPriority.Loaded);
    }

    // Opens the marker's editor above its pin, which leaves the point it marks in view.
    private void ShowPinEditor(PlayerViewModel viewModel, SceneMarker marker)
    {
        if (!ReferenceEquals(DataContext, viewModel) || viewModel.Scene is not { } scene || !scene.Markers.Contains(marker)
            || markerOverlay.GetHeadBounds(marker) is not { } head)
        {
            return;
        }

        HistoryManager history = viewModel.EditViewModel.GetRequiredService<HistoryManager>();
        MarkerEditing.ShowEditFlyout(marker, markerOverlay, head, history, () => RemovePin(viewModel, marker), AgentReviewSession.SenderOf(viewModel.EditViewModel, marker), placementMode: PlacementMode.TopEdgeAlignedLeft);
    }

    private sealed class MouseControlMarkerPin(PlayerView view, PlayerViewModel model, SceneMarker marker) : IEditingInteraction
    {
        private IPointer? _pointer;
        private AvaPoint _pressInView;
        private AvaPoint _pressOnFrame;
        private BtlPoint _startPosition;
        private DragSession? _drag;

        public void OnPressed(PointerPressedEventArgs e)
        {
            if (model.IsPlaybackActive || marker.Position.Value is not { } position
                || view.markerOverlay.ToFrame(e.GetPosition(view.markerOverlay)) is not { } onFrame)
            {
                return;
            }

            _pressInView = e.GetPosition(view);
            _pressOnFrame = onFrame;
            _startPosition = position;
            _pointer = e.Pointer;
            _pointer.Capture(view.framePanel);
            e.Handled = true;
        }

        public void OnMoved(PointerEventArgs e)
        {
            if (_pointer is null) return;
            if (model.IsPlaybackActive)
            {
                EndInteraction();
                return;
            }

            e.Handled = true;
            AvaPoint inView = e.GetPosition(view);
            if (_drag is null
                && Math.Abs(inView.X - _pressInView.X) < PinDragThreshold
                && Math.Abs(inView.Y - _pressInView.Y) < PinDragThreshold)
            {
                return;
            }

            if (view.markerOverlay.ToFrame(e.GetPosition(view.markerOverlay)) is not { } onFrame) return;

            _drag ??= DragSession.Begin(model.EditViewModel, view.framePanel, CommandNames.MoveMarker, Reset, Reset);
            if (_drag is null)
            {
                // Another gesture holds the history.
                Reset();
                return;
            }

            using (_drag.Enter())
            {
                marker.Position.Value = KeepOnFrame(new BtlPoint(
                    _startPosition.X + (float)(onFrame.X - _pressOnFrame.X),
                    _startPosition.Y + (float)(onFrame.Y - _pressOnFrame.Y)));
            }
        }

        // A pin stays on the frame, where the preview can show it.
        private BtlPoint KeepOnFrame(BtlPoint point)
        {
            Beutl.Media.PixelSize size = model.Scene?.FrameSize.Value ?? default;
            return new BtlPoint(Math.Clamp(point.X, 0, size.Width), Math.Clamp(point.Y, 0, size.Height));
        }

        public void OnReleased(PointerReleasedEventArgs e)
        {
            e.Handled = true;
            if (_drag is { } drag)
            {
                drag.Confirm();
                return;
            }

            bool pressed = _pointer is not null;
            Reset();
            if (pressed)
                view.ShowPinEditor(model, marker);
        }

        public void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => EndInteraction();

        // Release, capture loss and playback start keep the pin where it reached; Escape and Undo put it back.
        public void EndInteraction()
        {
            if (_drag is { } drag) drag.Confirm();
            else Reset();
        }

        private void Reset()
        {
            IPointer? pointer = _pointer;
            _pointer = null;
            _drag = null;
            if (pointer is not null && ReferenceEquals(pointer.Captured, view.framePanel))
                pointer.Capture(null);
        }
    }
}
