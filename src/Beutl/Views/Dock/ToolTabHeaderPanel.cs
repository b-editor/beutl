using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.ViewModels.Dock;
using Dock.Avalonia.Controls;

namespace Beutl.Views.Dock;

/// <summary>
/// Lays out a tool dock header as [tab strip][add button][free space]. The add button is
/// measured first so it keeps its width even when the tabs overflow; the strip is then
/// measured with the remaining width so it clips instead of pushing the button out of view.
/// </summary>
public sealed class ToolTabHeaderPanel : Panel
{
    // The strip that a drag comes from, if one does.
    private static WeakReference<ToolTabStrip>? s_pressed;

    static ToolTabHeaderPanel()
    {
        PointerPressedEvent.AddClassHandler<DockControl>(OnDockPressed, RoutingStrategies.Tunnel);
        PointerReleasedEvent.AddClassHandler<DockControl>(OnDockReleased, RoutingStrategies.Tunnel);
    }

    public ToolTabHeaderPanel()
    {
        AddHandler(PointerPressedEvent, OnInteraction, RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, OnInteraction, RoutingStrategies.Bubble);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragHover);
        AddHandler(DragDrop.DragOverEvent, OnDragHover);
        AddHandler(DragDrop.DropEvent, (_, e) => e.DragEffects = DragDropEffects.None);
    }

    private static void OnDockPressed(DockControl dock, PointerPressedEventArgs e)
        => s_pressed = (e.Source as Visual)?.FindAncestorOfType<ToolTabStrip>(includeSelf: true) is { } strip ? new(strip) : null;

    // A tab that comes back to its own strip stays where it was, as if it had not been dragged. Dock would
    // float it. An edge of the window can lie over the strip, and then the highlight shows that.
    private static void OnDockReleased(DockControl dock, PointerReleasedEventArgs e)
    {
        if (dock.IsDraggingDock
            && s_pressed?.TryGetTarget(out ToolTabStrip? strip) == true
            && TopLevel.GetTopLevel(strip) == TopLevel.GetTopLevel(dock)
            && new Rect(strip.Bounds.Size).Contains(e.GetPosition(strip))
            && AdornerLayer.GetAdornerLayer(dock)?.GetVisualDescendants().OfType<DropZone>()
                .Any(zone => zone is { Opacity: > 0, IsEffectivelyVisible: true }) != true)
        {
            // Dock gives a drag up that loses the pointer.
            e.Pointer.Capture(null);
        }
    }

    private static void OnDragHover(object? sender, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.None;
        if ((e.Source as Visual)?.FindAncestorOfType<ToolTabStripItem>(includeSelf: true) is { IsSelected: false } tab)
        {
            tab.SetCurrentValue(ToolTabStripItem.IsSelectedProperty, true);
        }
    }

    private void OnInteraction(object? sender, RoutedEventArgs args)
    {
        if (args.Source is not Visual source) return;
        foreach (Visual visual in source.GetVisualAncestors().Prepend(source).TakeWhile(v => !ReferenceEquals(v, this)))
        {
            if (visual is Control { DataContext: BeutlToolDockable dockable })
            {
                dockable.RecordInteraction();
                return;
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        (Control? strip, Control? addButton, Control? freeSpace) = GetSlots();

        double buttonWidth = 0;
        if (addButton is not null)
        {
            addButton.Measure(availableSize);
            buttonWidth = addButton.DesiredSize.Width;
        }

        double stripWidth = 0;
        if (strip is not null)
        {
            strip.Measure(new Size(Math.Max(0, availableSize.Width - buttonWidth), availableSize.Height));
            stripWidth = strip.DesiredSize.Width;
        }

        freeSpace?.Measure(new Size(Math.Max(0, availableSize.Width - stripWidth - buttonWidth), availableSize.Height));

        double height = 0;
        foreach (Control child in Children)
        {
            height = Math.Max(height, child.DesiredSize.Height);
        }

        // Docking can change the measured tab widths while the header keeps the same arrange rect.
        InvalidateArrange();

        return new Size(stripWidth + buttonWidth, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        (Control? strip, Control? addButton, Control? freeSpace) = GetSlots();

        // Reserve the button's width before handing the rest to the strip, so the button survives
        // an arrange that is narrower than the measure pass (e.g. mid-resize).
        double buttonWidth = addButton is null ? 0 : Math.Min(addButton.DesiredSize.Width, finalSize.Width);

        double x = 0;
        if (strip is not null)
        {
            double width = Math.Min(strip.DesiredSize.Width, Math.Max(0, finalSize.Width - buttonWidth));
            strip.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }

        if (addButton is not null)
        {
            addButton.Arrange(new Rect(x, 0, buttonWidth, finalSize.Height));
            x += buttonWidth;
        }

        freeSpace?.Arrange(new Rect(x, 0, Math.Max(0, finalSize.Width - x), finalSize.Height));

        return finalSize;
    }

    private (Control? Strip, Control? AddButton, Control? FreeSpace) GetSlots()
    {
        return (
            Children.Count > 0 ? Children[0] : null,
            Children.Count > 1 ? Children[1] : null,
            Children.Count > 2 ? Children[2] : null);
    }
}
