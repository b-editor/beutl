using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.ViewModels.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Core;

namespace Beutl.Views.Dock;

// What the tabs of the dock do with the pointer beyond what Dock does.
internal static class TabDrag
{
    // The strip that a drag comes from, if one does, and the way from the pointer to the corner of the tab.
    private static WeakReference<ToolTabStrip>? s_from;
    private static PixelPoint s_toCorner;

    // The last move of the drag that goes on.
    private static (DockControl Dock, PointerEventArgs Args)? s_lastMove;

    public static void Watch()
    {
        InputElement.PointerPressedEvent.AddClassHandler<DockControl>(OnPressed, RoutingStrategies.Tunnel);
        InputElement.PointerMovedEvent.AddClassHandler<DockControl>(OnMoved, RoutingStrategies.Tunnel);
        InputElement.PointerReleasedEvent.AddClassHandler<DockControl>(OnReleased, RoutingStrategies.Tunnel);
        InputElement.KeyDownEvent.AddClassHandler<TopLevel>(
            static (_, e) => OnKey(e, isDown: true),
            RoutingStrategies.Tunnel,
            true
        );
        InputElement.KeyUpEvent.AddClassHandler<TopLevel>(
            static (_, e) => OnKey(e, isDown: false),
            RoutingStrategies.Tunnel,
            true
        );
        InputElement.DoubleTappedEvent.AddClassHandler<ToolTabStripItem>(OnDoubleTapped);
    }

    private static void OnPressed(DockControl dock, PointerPressedEventArgs e)
    {
        s_lastMove = null;
        var source = e.Source as Visual;
        s_from = source?.FindAncestorOfType<ToolTabStrip>(includeSelf: true) is { } strip ? new(strip) : null;
        if (source?.FindAncestorOfType<ToolTabStripItem>(includeSelf: true) is { } tab)
            s_toCorner = tab.PointToScreen(default) - dock.PointToScreen(e.GetPosition(dock));
    }

    private static void OnMoved(DockControl dock, PointerEventArgs e) =>
        s_lastMove = dock.IsDraggingDock ? (dock, e) : null;

    private static void OnReleased(DockControl dock, PointerReleasedEventArgs e)
    {
        s_lastMove = null;
        if (
            !dock.IsDraggingDock
            || s_from?.TryGetTarget(out ToolTabStrip? strip) != true
            || TopLevel.GetTopLevel(strip) != TopLevel.GetTopLevel(dock)
            || IsHighlighted(dock)
        )
        {
            return;
        }

        if (IsOver(strip, e))
        {
            // A tab that comes back to its own strip stays where it was, as if it had not been dragged. Dock would float it.
            GiveUp(e);
        }
        else if (
            strip
                is {
                    ItemCount: 1,
                    DataContext: IDock { VisibleDockables: [{ Factory: BeutlDockFactory factory } tab] }
                }
            && strip.FindAncestorOfType<ToolControl>() is { } pane
            && IsOver(pane, e)
        )
        {
            // The only tab of a pane floats when it is dropped in that pane, as what the pointer carries says. Dock would do nothing.
            PixelPoint place = dock.PointToScreen(e.GetPosition(dock)) + s_toCorner;
            GiveUp(e);
            factory.FloatAt(tab, place);
        }
    }

    // Whether the highlight shows a place where the tab would dock. An edge of the window can lie over the strip, and another
    // window over the pane.
    private static bool IsHighlighted(DockControl dock) =>
        dock.Layout?.Factory?.DockControls.OfType<DockControl>()
            .SelectMany(control => AdornerLayer.GetAdornerLayer(control)?.GetVisualDescendants() ?? [])
            .Any(visual => visual is DropZone { Opacity: > 0, IsEffectivelyVisible: true }) == true;

    private static bool IsOver(Visual visual, PointerEventArgs e) =>
        new Rect(visual.Bounds.Size).Contains(e.GetPosition(visual));

    // Dock ends a drag that loses the pointer.
    private static void GiveUp(PointerEventArgs e) => e.Pointer.Capture(null);

    // Ctrl lets a tab float where it would dock otherwise. To Dock the key asks for a copy, which no pane takes, but it only looks at
    // it as the pointer moves. So that the key also counts under a pointer that rests, the last move comes again with it.
    private static void OnKey(KeyEventArgs e, bool isDown)
    {
        if (
            e.Key is not (Key.LeftCtrl or Key.RightCtrl)
            || s_lastMove is not ({ IsDraggingDock: true } dock, { } move)
            || TopLevel.GetTopLevel(dock) is not { } topLevel
        )
        {
            return;
        }

        KeyModifiers modifiers = isDown
            ? move.KeyModifiers | KeyModifiers.Control
            : move.KeyModifiers & ~KeyModifiers.Control;
        // A key that is held comes again and again.
        if (modifiers == move.KeyModifiers)
            return;

        dock.RaiseEvent(
            new PointerEventArgs(
                InputElement.PointerMovedEvent,
                dock,
                move.Pointer,
                topLevel,
                move.GetPosition(topLevel),
                move.Timestamp,
                move.GetCurrentPoint(topLevel).Properties,
                modifiers
            )
        );
    }

    // Dock floats a tab that is double-clicked. One that floats already goes back into the dock.
    private static void OnDoubleTapped(ToolTabStripItem tab, TappedEventArgs e)
    {
        if (
            TopLevel.GetTopLevel(tab) is not FloatingToolWindow
            || tab.DataContext is not IDockable { Factory: BeutlDockFactory factory } dockable
        )
        {
            return;
        }

        e.Handled = true;
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is null)
            factory.DockBack(dockable);
    }
}
