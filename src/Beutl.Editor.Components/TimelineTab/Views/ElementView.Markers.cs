using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The element's markers on the clip: a click on a pin edits the marker, a drag moves it along the clip.
public sealed partial class ElementView
{
    // How far the pointer moves before a press on a pin becomes a drag, leaving a click to open the editor.
    private const double MarkerDragThreshold = 4;

    private ElementMarker? _pressedMarker;
    private double _markerPressX;
    private MediaTime _markerPressTime;
    private DragSession? _markerDrag;

    private void InitializeMarkerStrip()
    {
        markerStrip.AddHandler(PointerPressedEvent, OnMarkerPressed);
        markerStrip.AddHandler(PointerMovedEvent, OnMarkerMoved);
        markerStrip.AddHandler(PointerReleasedEvent, OnMarkerReleased);
        markerStrip.AddHandler(PointerCaptureLostEvent, OnMarkerCaptureLost);
        markerStrip.AddHandler(ContextRequestedEvent, OnMarkerContextRequested);
    }

    private void AddMarker_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ElementViewModel { IsEditable.Value: true } viewModel) return;

        HistoryManager history = viewModel.Timeline.EditorContext.GetRequiredService<HistoryManager>();
        ElementMarker marker = MarkerEditing.AddElementMarker(viewModel.Model, _pointerPosition, null, history);
        // The pin is laid out once the strip has drawn the new marker.
        Dispatcher.UIThread.Post(() => ShowMarkerEditor(viewModel, marker), DispatcherPriority.Loaded);
    }

    // In place of the element's menu, which a pin of a locked element still opens.
    private void OnMarkerContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not ElementViewModel { IsEditable.Value: true } viewModel
            || !e.TryGetPosition(markerStrip, out Point position)
            || markerStrip.HitTestMarker(position) is not { } marker)
        {
            return;
        }

        e.Handled = true;
        KeepRealizedWhileOpen(MarkerEditing.ShowMenu(
            markerStrip, () => ShowMarkerEditor(viewModel, marker), () => RemoveMarker(viewModel, marker)));
    }

    private static void RemoveMarker(ElementViewModel viewModel, ElementMarker marker)
    {
        if (viewModel.Model.Markers.Remove(marker))
            viewModel.Timeline.EditorContext.GetRequiredService<HistoryManager>().Commit(CommandNames.RemoveMarker);
    }

    private void OnMarkerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not ElementViewModel { IsEditable.Value: true } viewModel
            || viewModel.Timeline.IsRazorMode.Value
            || TimelineHelper.IsTouchOrPen(e)
            || !e.GetCurrentPoint(markerStrip).Properties.IsLeftButtonPressed
            || markerStrip.HitTestMarker(e.GetPosition(markerStrip)) is not { } marker)
        {
            return;
        }

        _pressedMarker = marker;
        _markerPressX = e.GetPosition(markerStrip).X;
        _markerPressTime = marker.Time.Value;
        // The press does not reach the clip, which a press on it would have selected.
        viewModel.Timeline.EditorContext.GetRequiredService<IEditorSelection>().Select(viewModel.Model);
        e.Pointer.Capture(markerStrip);
        e.Handled = true;
    }

    private void OnMarkerMoved(object? sender, PointerEventArgs e)
    {
        if (_pressedMarker is not { } marker || DataContext is not ElementViewModel viewModel) return;

        e.Handled = true;
        double delta = e.GetPosition(markerStrip).X - _markerPressX;
        if (_markerDrag is null && Math.Abs(delta) < MarkerDragThreshold) return;

        _markerDrag ??= DragSession.Begin(
            viewModel.Timeline.EditorContext, markerStrip, CommandNames.MoveMarker, EndMarkerDrag, EndMarkerDrag);
        if (_markerDrag is null)
        {
            // Another gesture holds the history.
            EndMarkerDrag();
            return;
        }

        float scale = viewModel.Timeline.Options.Value.Scale;
        using (_markerDrag.Enter())
        {
            marker.Time.Value = MarkerEditing.ToElementTime(
                viewModel.Model, viewModel.Model.Start.Value + _markerPressTime + delta.PixelToTime(scale));
        }
    }

    private void OnMarkerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressedMarker is not { } marker) return;

        e.Handled = true;
        if (_markerDrag is { } drag)
        {
            // Releasing the capture below would confirm it too; confirming first keeps the order plain.
            drag.Confirm();
            e.Pointer.Capture(null);
            return;
        }

        _pressedMarker = null;
        e.Pointer.Capture(null);
        if (DataContext is ElementViewModel viewModel)
            ShowMarkerEditor(viewModel, marker);
    }

    private void OnMarkerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // A drag confirms itself on capture loss; a press that never moved is simply dropped.
        if (_markerDrag is null)
            _pressedMarker = null;
    }

    // Release, capture loss and playback start keep the marker where it reached; Escape and Undo put it back.
    private void EndMarkerDrag()
    {
        _markerDrag = null;
        _pressedMarker = null;
    }

    private void ShowMarkerEditor(ElementViewModel viewModel, ElementMarker marker)
    {
        Element element = viewModel.Model;
        if (!ReferenceEquals(DataContext, viewModel) || !element.Markers.Contains(marker)) return;

        HistoryManager history = viewModel.Timeline.EditorContext.GetRequiredService<HistoryManager>();
        Rect pin = markerStrip.GetPinBounds(marker) ?? new Rect(0, 0, ElementMarkerStrip.PinWidth, ElementMarkerStrip.PinHeight);
        KeepRealizedWhileOpen(MarkerEditing.ShowEditFlyout(marker, markerStrip, pin, history, () => RemoveMarker(viewModel, marker), AgentReviewSession.SenderOf(viewModel.Timeline.EditorContext, marker), MarkerEditing.DescribeTarget(marker, element)));
    }
}
