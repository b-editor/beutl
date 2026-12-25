using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    // How far the pointer goes before a press is a drag.
    private const double PointerDragDistance = 4;

    private Point? _pointerPressedAt;

    // Tells the view model while the pointer drags something: elements, their edges, or a rectangle that selects elements.
    private void TrackPointerDrag()
    {
        TimelinePanel.AddHandler(PointerPressedEvent, (_, e) => _pointerPressedAt = e.GetPosition(this), RoutingStrategies.Tunnel, true);
        TimelinePanel.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (!e.Properties.IsLeftButtonPressed)
                EndPointerDrag();
            else if (_pointerPressedAt is { } start && ViewModel is { } viewModel
                     && Point.Distance(start, e.GetPosition(this)) >= PointerDragDistance)
                viewModel.IsPointerDragging.Value = true;
        }, RoutingStrategies.Tunnel, true);
        TimelinePanel.AddHandler(PointerReleasedEvent, (_, _) => EndPointerDrag(), RoutingStrategies.Tunnel, true);
    }

    private void EndPointerDrag()
    {
        _pointerPressedAt = null;
        if (ViewModel is { } viewModel) viewModel.IsPointerDragging.Value = false;
    }
}
