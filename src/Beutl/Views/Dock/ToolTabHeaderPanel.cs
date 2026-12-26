using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.ViewModels.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Core;

namespace Beutl.Views.Dock;

/// <summary>
/// Lays out a tool dock header as [tab strip][add button][free space]. The add button is
/// measured first so it keeps its width even when the tabs overflow; the strip is then
/// measured with the remaining width so it clips instead of pushing the button out of view.
/// In a floating window the free space is the title bar, and the buttons of the window lie over its right end.
/// </summary>
public sealed class ToolTabHeaderPanel : Panel
{
    // What stays free of tabs in a floating window, to take hold of the window there.
    private const double TitleBarMinWidth = 32;

    // Null in the main window.
    private FloatingToolWindow? _window;

    static ToolTabHeaderPanel() => TabDrag.Watch();

    public ToolTabHeaderPanel()
    {
        AddHandler(PointerPressedEvent, OnInteraction, RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, OnInteraction, RoutingStrategies.Bubble);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragHover);
        AddHandler(DragDrop.DragOverEvent, OnDragHover);
        AddHandler(DragDrop.DropEvent, (_, e) => e.DragEffects = DragDropEffects.None);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as FloatingToolWindow;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _window = null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (
            e.Handled
            || _window is null
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || (e.Source as Visual)
                ?.GetSelfAndVisualAncestors()
                .TakeWhile(visual => visual != this)
                .Any(static visual => visual is ToolTabStrip or Button) == true
        )
        {
            return;
        }

        e.Handled = true;
        _window.OnTitleBarPressed(e);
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
        if (args.Source is not Visual source)
            return;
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
            strip.Measure(
                new Size(Math.Max(0, availableSize.Width - buttonWidth - GetTitleBarWidth()), availableSize.Height)
            );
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
            double width = Math.Min(
                strip.DesiredSize.Width,
                Math.Max(0, finalSize.Width - buttonWidth - GetTitleBarWidth())
            );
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

    // The least that the free space takes at the right end.
    private double GetTitleBarWidth()
    {
        if (_window is null)
            return 0;

        return DataContext is IDockable pane && FloatingToolWindow.IsAtTopRight(pane)
            ? TitleBarMinWidth + FloatingWindowButtons.RoomWidth
            : TitleBarMinWidth;
    }

    private (Control? Strip, Control? AddButton, Control? FreeSpace) GetSlots()
    {
        return (
            Children.Count > 0 ? Children[0] : null,
            Children.Count > 1 ? Children[1] : null,
            Children.Count > 2 ? Children[2] : null
        );
    }
}
