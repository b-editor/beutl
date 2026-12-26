using System.Runtime.CompilerServices;
using Avalonia;
using Beutl.Views.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.ViewModels.Dock;

// Tabs that float in windows of their own: where one goes back to in the dock, and where its window opens the next time.
public partial class BeutlDockFactory
{
    private sealed class FloatingPlace
    {
        // The dock it was in last in the layout of the main window.
        public IToolDock? Dock { get; set; }

        // The last window that it had to itself.
        public (double X, double Y, double Width, double Height)? Window { get; set; }
    }

    private readonly ConditionalWeakTable<IDockable, FloatingPlace> _floatingPlaces = new();

    // The ids of the tabs of each dock there in their order, with those that have left it. The tabs themselves would be kept alive
    // after they are closed.
    private readonly ConditionalWeakTable<IToolDock, List<string>> _tabOrders = new();
    private bool _isDropping;

    // The tabs of a floating window, in all of its panes.
    internal static IDockable[] TabsOf(IDockWindow window) =>
        window.Layout is { } layout ? [.. Traverse(layout).OfType<ITool>()] : [];

    /// <summary>
    /// Puts a tab that floats back into the dock: where it was before, or where its tool opens by default.
    /// </summary>
    public void DockBack(IDockable dockable)
    {
        if (
            dockable.Owner is not IDock from
            || FindFloatingWindow(dockable) is null
            || FindDockToReturnTo(dockable) is not { VisibleDockables: { } tabs } to
        )
        {
            return;
        }

        int index = FindPlace(dockable.Id, _tabOrders.GetOrCreateValue(to), [.. tabs.Select(tab => tab.Id)]);
        MoveDockable(from, to, dockable, index > 0 ? tabs[index - 1] : null);
        // Dock has no way to say that it goes before all the others.
        if (tabs.IndexOf(dockable) != index)
            MoveDockable(to, dockable, tabs[index]);

        SetActiveDockable(dockable);
        SetFocusedDockable(to, dockable);
    }

    // Floats a tab that is dropped, with its corner at the place on the screen.
    internal void FloatAt(IDockable dockable, PixelPoint place)
    {
        dockable.SetPointerScreenPosition(place.X, place.Y);
        _isDropping = true;
        try
        {
            FloatDockable(dockable);
        }
        finally
        {
            _isDropping = false;
        }
    }

    public override void SplitToWindow(
        IDock dock,
        IDockable dockable,
        double x,
        double y,
        double width,
        double height,
        DockWindowOptions? options
    )
    {
        // The only tab of a floating window takes that window along, rather than get another one.
        if (FindFloatingWindow(dockable) is { } window && TabsOf(window).Length == 1)
        {
            (window.Host as FloatingToolWindow)?.MoveTo(new PixelPoint((int)x, (int)y));
            return;
        }

        // Its window opens where it was the last time, unless the tab is dropped somewhere, by Dock or here.
        if (
            _floatingPlaces.TryGetValue(dockable, out FloatingPlace? place)
            && place.Window is { } last
            && !_isDropping
            && !DockControls.OfType<DockControl>().Any(control => control.IsDraggingDock)
        )
        {
            (x, y, width, height) = last;
        }

        PutMainDockControlFirst();
        using CompositeDisposable reparentingScopes = BeginToolContentReparenting(dockable);
        base.SplitToWindow(dock, dockable, x, y, width, height, options);
    }

    public override void FloatAllDockables(IDockable dockable, DockWindowOptions? options)
    {
        PutMainDockControlFirst();
        IDockable reparentingRoot = dockable.Owner is IDock owner ? owner : dockable;
        using CompositeDisposable reparentingScopes = BeginToolContentReparenting(reparentingRoot);
        base.FloatAllDockables(dockable, options);
    }

    // Dock gives a floating window the window of the first dock control as its owner, and with its owner a window closes. The one of
    // the main window goes to the end of the list each time that its editor is shown again, behind those of floating windows.
    private void PutMainDockControlFirst()
    {
        if (
            DockControls.FirstOrDefault(control => ReferenceEquals(control.Layout, _rootDock)) is { } main
            && !ReferenceEquals(DockControls[0], main)
        )
        {
            DockControls.Remove(main);
            DockControls.Insert(0, main);
        }
    }

    // As a tab leaves its dock, to go to another one or to be closed.
    private void RememberPlace(IDockable dockable)
    {
        if (
            dockable is not ITool
            || dockable.Owner is not IToolDock { VisibleDockables: { } tabs } dock
            || !tabs.Contains(dockable)
        )
        {
            return;
        }

        if (IsInMainLayout(dock))
        {
            _floatingPlaces.GetOrCreateValue(dockable).Dock = dock;
            RememberOrder(dock, tabs);
        }
        else if (FindFloatingWindow(dockable) is { } window && TabsOf(window).Length == 1)
        {
            _floatingPlaces.GetOrCreateValue(dockable).Window = (window.X, window.Y, window.Width, window.Height);
        }
    }

    // The tabs that are there count in the order that they have now. Those that have left go in between as they would go back.
    private void RememberOrder(IToolDock dock, IList<IDockable> tabs)
    {
        List<string> last = _tabOrders.GetOrCreateValue(dock);
        List<string> order = [.. tabs.Select(tab => tab.Id)];
        foreach (string id in last)
        {
            if (!order.Contains(id))
                order.Insert(FindPlace(id, last, order), id);
        }

        _tabOrders.AddOrUpdate(dock, order);
    }

    // Where a tab goes among others, by the order that they had: behind the last one that it was behind, or else before the first one
    // that was behind it.
    private static int FindPlace(string id, List<string> order, List<string> tabs)
    {
        int index = tabs.Count;
        int own = order.IndexOf(id);
        for (int i = tabs.Count - 1; own >= 0 && i >= 0; i--)
        {
            // Negative for a tab that was opened since.
            int at = order.IndexOf(tabs[i]);
            if (at > own)
                index = i;
            else if (at >= 0)
                return i + 1;
        }

        return index;
    }

    private IDockWindow? FindFloatingWindow(IDockable dockable) =>
        FindRoot(dockable, _ => true) is { } root && !ReferenceEquals(root, _rootDock) ? root.Window : null;

    private IToolDock? FindDockToReturnTo(IDockable dockable)
    {
        if (
            _floatingPlaces.TryGetValue(dockable, out FloatingPlace? place)
            && place.Dock is { } dock
            && IsShownInMainLayout(dock)
        )
            return dock;

        DockAnchor anchor =
            dockable is PlayerToolDockable ? DockAnchor.Player : AnchorFromId((dockable.Owner as IDock)?.Id);
        // A window that was restored with the layout has the id of the dock that its first tab was floated from.
        if (anchor == DockAnchor.None && dockable is BeutlToolDockable tool)
            anchor = tool.ToolContext.Extension.DefaultAnchor;

        return FindAnchoredDockInLayout(anchor) as IToolDock ?? FindFirstToolDock();
    }

    // A dock that was taken out of the layout still has its owner.
    private bool IsShownInMainLayout(IDockable dockable)
    {
        IDockable? node = dockable;
        while (node is not null && !ReferenceEquals(node, _rootDock))
        {
            if ((node.Owner as IDock)?.VisibleDockables?.Contains(node) != true)
                return false;
            node = node.Owner;
        }

        return node is not null;
    }
}
