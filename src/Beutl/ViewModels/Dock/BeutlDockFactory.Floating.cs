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
        // The dock it was in last in the layout of the main window, and the ids of the tabs there as it left, its own included.
        // To hold the tabs themselves would keep closed ones alive.
        public IToolDock? Dock { get; set; }

        public string[] Tabs { get; set; } = [];

        // The last window that it had to itself.
        public (double X, double Y, double Width, double Height)? Window { get; set; }
    }

    private readonly ConditionalWeakTable<IDockable, FloatingPlace> _floatingPlaces = new();
    private bool _isDropping;

    // The tabs of a floating window, in all of its panes.
    internal static IDockable[] TabsOf(IDockWindow window)
        => window.Layout is { } layout ? [.. Traverse(layout).OfType<ITool>()] : [];

    /// <summary>
    /// Puts a tab that floats back into the dock: where it was before, or where its tool opens by default.
    /// </summary>
    public void DockBack(IDockable dockable)
    {
        if (dockable.Owner is not IDock from
            || FindFloatingWindow(dockable) is null
            || FindDockToReturnTo(dockable) is not { VisibleDockables: { } tabs } to)
        {
            return;
        }

        int index = FindIndexToReturnTo(dockable, to, tabs);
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
        DockWindowOptions? options)
    {
        // The only tab of a floating window takes that window along, rather than get another one.
        if (FindFloatingWindow(dockable) is { } window && TabsOf(window).Length == 1)
        {
            (window.Host as FloatingToolWindow)?.MoveTo(new PixelPoint((int)x, (int)y));
            return;
        }

        // Its window opens where it was the last time, unless the tab is dropped somewhere, by Dock or here.
        if (_floatingPlaces.TryGetValue(dockable, out FloatingPlace? place)
            && place.Window is { } last
            && !_isDropping
            && !DockControls.OfType<DockControl>().Any(control => control.IsDraggingDock))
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
        if (DockControls.FirstOrDefault(control => ReferenceEquals(control.Layout, _rootDock)) is { } main
            && !ReferenceEquals(DockControls[0], main))
        {
            DockControls.Remove(main);
            DockControls.Insert(0, main);
        }
    }

    // As a tab leaves its dock, to go to another one or to be closed.
    private void RememberPlace(IDockable dockable)
    {
        if (dockable is not ITool
            || dockable.Owner is not IToolDock { VisibleDockables: { } tabs } dock
            || !tabs.Contains(dockable))
        {
            return;
        }

        if (IsInMainLayout(dock))
        {
            FloatingPlace place = _floatingPlaces.GetOrCreateValue(dockable);
            place.Dock = dock;
            place.Tabs = [.. tabs.Select(tab => tab.Id)];
        }
        else if (FindFloatingWindow(dockable) is { } window && TabsOf(window).Length == 1)
        {
            _floatingPlaces.GetOrCreateValue(dockable).Window = (window.X, window.Y, window.Width, window.Height);
        }
    }

    private IDockWindow? FindFloatingWindow(IDockable dockable)
        => FindRoot(dockable, _ => true) is { } root && !ReferenceEquals(root, _rootDock) ? root.Window : null;

    private IToolDock? FindDockToReturnTo(IDockable dockable)
    {
        if (_floatingPlaces.TryGetValue(dockable, out FloatingPlace? place) && place.Dock is { } dock && IsShownInMainLayout(dock))
            return dock;

        DockAnchor anchor = dockable is PlayerToolDockable ? DockAnchor.Player : AnchorFromId((dockable.Owner as IDock)?.Id);
        // A window that was restored with the layout has the id of the dock that its first tab was floated from.
        if (anchor == DockAnchor.None && dockable is BeutlToolDockable tool)
            anchor = tool.ToolContext.Extension.DefaultAnchor;

        return FindAnchoredDockInLayout(anchor) as IToolDock ?? FindFirstToolDock();
    }

    // Behind the last of the tabs that it was behind, or else before the first of those that were behind it.
    private int FindIndexToReturnTo(IDockable dockable, IToolDock dock, IList<IDockable> tabs)
    {
        int index = tabs.Count;
        for (int i = tabs.Count - 1; i >= 0; i--)
        {
            if (WasBefore(tabs[i], dockable, dock) is not { } wasBefore) continue;
            if (wasBefore) return i + 1;
            index = i;
        }

        return index;
    }

    // Whether tab was before dockable in the dock: as dockable left it, or else, where tab was away by then, as tab left it.
    // Null where neither left the other one behind.
    private bool? WasBefore(IDockable tab, IDockable dockable, IToolDock dock)
    {
        foreach (IDockable left in (IDockable[])[dockable, tab])
        {
            if (!_floatingPlaces.TryGetValue(left, out FloatingPlace? place) || !ReferenceEquals(place.Dock, dock)) continue;

            int at = Array.IndexOf(place.Tabs, tab.Id);
            int own = Array.IndexOf(place.Tabs, dockable.Id);
            if (at >= 0 && own >= 0) return at < own;
        }

        return null;
    }

    // A dock that was taken out of the layout still has its owner.
    private bool IsShownInMainLayout(IDockable dockable)
    {
        IDockable? node = dockable;
        while (node is not null && !ReferenceEquals(node, _rootDock))
        {
            if ((node.Owner as IDock)?.VisibleDockables?.Contains(node) != true) return false;
            node = node.Owner;
        }

        return node is not null;
    }
}
