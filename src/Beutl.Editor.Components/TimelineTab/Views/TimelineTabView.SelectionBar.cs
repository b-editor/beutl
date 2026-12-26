using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    // How far the pointer goes before a press is a drag.
    private const double PointerDragDistance = 4;

    private Point? _pointerPressedAt;

    // Tells the view model while the pointer drags something: elements, their edges, a rectangle that selects elements,
    // or what comes from another tab or program.
    private void TrackPointerDrag()
    {
        TimelinePanel.AddHandler(
            PointerPressedEvent,
            (_, e) => _pointerPressedAt = e.GetPosition(this),
            RoutingStrategies.Tunnel,
            true
        );
        TimelinePanel.AddHandler(
            PointerMovedEvent,
            (_, e) =>
            {
                if (!e.Properties.IsLeftButtonPressed)
                    EndPointerDrag();
                else if (
                    _pointerPressedAt is { } start
                    && ViewModel is { } viewModel
                    && Point.Distance(start, e.GetPosition(this)) >= PointerDragDistance
                )
                    viewModel.IsPointerDragging.Value = true;
            },
            RoutingStrategies.Tunnel,
            true
        );
        TimelinePanel.AddHandler(PointerReleasedEvent, (_, _) => EndPointerDrag(), RoutingStrategies.Tunnel, true);
        TimelinePanel.AddHandler(PointerCaptureLostEvent, (_, _) => EndPointerDrag(), RoutingStrategies.Direct, true);

        TimelinePanel.AddHandler(DragDrop.DragEnterEvent, OnDraggedOver, handledEventsToo: true);
        TimelinePanel.AddHandler(DragDrop.DragOverEvent, OnDraggedOver, handledEventsToo: true);
        TimelinePanel.AddHandler(DragDrop.DragLeaveEvent, (_, _) => EndPointerDrag(), handledEventsToo: true);
        TimelinePanel.AddHandler(DragDrop.DropEvent, (_, _) => EndPointerDrag(), handledEventsToo: true);
    }

    private void OnDraggedOver(object? sender, DragEventArgs e)
    {
        if (ViewModel is { } viewModel)
            viewModel.IsPointerDragging.Value = true;
    }

    private void EndPointerDrag()
    {
        _pointerPressedAt = null;
        if (ViewModel is { } viewModel)
            viewModel.IsPointerDragging.Value = false;
    }
}
