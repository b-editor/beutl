using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.HeadlessUITests;

// The window that a tool floats in: how it is moved, and how its tabs get back into the dock.
[TestFixture, NonParallelizable]
public sealed class FloatingToolWindowTests
{
    // Dock's own title bar took a window that was let go over the main window for a drop, so that it could not stay there.
    [AvaloniaTest]
    public async Task The_free_part_of_the_tab_row_moves_the_window_and_docks_nothing()
    {
        await using Scene scene = await Scene.CreateAsync("floating-move");
        FloatingToolWindow window = scene.Float(scene.Library);
        ToolTabHeaderPanel header = window.GetVisualDescendants().OfType<ToolTabHeaderPanel>().Single();
        Point free = header
            .TranslatePoint(new Point(header.Bounds.Width - FloatingWindowButtons.RoomWidth - 10, 14), window)!
            .Value;

        window.MouseMove(free);
        window.MouseDown(free, MouseButton.Left);
        window.MouseMove(free + new Vector(20, 20), RawInputModifiers.LeftMouseButton);
        // As the system moves it.
        window.Position = scene.Main.PointToScreen(HeadlessTestHelpers.Center(scene.Main, scene.Main));
        HeadlessTestHelpers.Render(2);
        bool showsTarget = scene
            .Main.GetVisualDescendants()
            .OfType<DockTargetBase>()
            .Any(target => target.IsEffectivelyVisible);
        window.MouseUp(free, MouseButton.Left);
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(showsTarget, Is.False);
            Assert.That(scene.WindowOf(scene.Library), Is.SameAs(window));
            Assert.That(
                window.GetVisualDescendants().OfType<ToolTabStripItem>().Single().Bounds.Width,
                Is.GreaterThan(40)
            );
        });
    }

    [AvaloniaTest]
    public async Task A_double_click_on_the_free_part_of_the_tab_row_maximizes_the_window_and_back()
    {
        await using Scene scene = await Scene.CreateAsync("floating-maximize");
        FloatingToolWindow window = scene.Float(scene.Library);
        ToolTabHeaderPanel header = window.GetVisualDescendants().OfType<ToolTabHeaderPanel>().Single();
        Point free = header
            .TranslatePoint(new Point(header.Bounds.Width - FloatingWindowButtons.RoomWidth - 10, 14), window)!
            .Value;

        DoubleClick(window, free);
        Assert.That(window.WindowState, Is.EqualTo(WindowState.Maximized));

        HeadlessTestHelpers.Click(
            window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "MaximizeButton")
        );
        Assert.That(window.WindowState, Is.EqualTo(WindowState.Normal));
    }

    [AvaloniaTest]
    [TestCase(Way.Button)]
    [TestCase(Way.DoubleClick)]
    [TestCase(Way.Menu)]
    public async Task A_floating_tab_goes_back_to_its_place_in_the_dock(Way way)
    {
        await using Scene scene = await Scene.CreateAsync($"floating-back-{way}");
        var home = (IDock)scene.Library.Owner!;
        IDockable[] tabs = [.. home.VisibleDockables!];
        Assert.That(tabs, Has.Length.GreaterThan(1).And.ItemAt(0).SameAs(scene.Library));
        FloatingToolWindow window = scene.Float(scene.Library);

        switch (way)
        {
            case Way.Button:
                HeadlessTestHelpers.Click(
                    window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "DockButton")
                );
                break;
            case Way.DoubleClick:
                DoubleClick(window, HeadlessTestHelpers.Center(TabOf(window, scene.Library), window));
                break;
            default:
                MenuItem item = OpenMenu(window, scene.Library)
                    .Single(item => (item.Header as string)?.Contains("Dock") == true);
                item.Command!.Execute(item.CommandParameter);
                break;
        }

        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(home.VisibleDockables, Is.EqualTo(tabs));
            Assert.That(home.ActiveDockable, Is.SameAs(scene.Library));
            Assert.That(window.IsVisible, Is.False, "The window goes with its last tab.");
        });
    }

    // The timeline is alone in its dock, which stays there with no room of its own.
    [AvaloniaTest]
    public async Task All_tabs_of_a_window_go_back_to_the_docks_they_are_from()
    {
        await using Scene scene = await Scene.CreateAsync("floating-back-all");
        IDockable library = scene.Library,
            timeline = scene.Timeline;
        IDockable? libraryDock = library.Owner,
            timelineDock = timeline.Owner;
        FloatingToolWindow window = scene.Float(library);
        scene.Factory.MoveDockable((IDock)timeline.Owner!, (IDock)library.Owner!, timeline, library);
        HeadlessTestHelpers.Render(2);
        Assert.That(BeutlDockFactory.TabsOf(window.Window!), Is.EqualTo(new[] { library, timeline }));

        window.DockBack();
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That((library.Owner, timeline.Owner), Is.EqualTo((libraryDock, timelineDock)));
            Assert.That(window.IsVisible, Is.False);
        });
    }

    // Floated together they leave one after the other, and each was the first of those that were left. The order that they get in
    // their window does not count.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Tabs_that_floated_together_come_back_in_their_order(bool reversedInWindow)
    {
        await using Scene scene = await Scene.CreateAsync($"floating-back-order-{reversedInWindow}");
        var home = (IToolDock)scene.Library.Owner!;
        scene.Factory.OpenNewToolTab(home);
        IDockable[] tabs = [.. home.VisibleDockables!];
        Assert.That(tabs, Has.Length.EqualTo(3));

        scene.Factory.FloatAllDockables(scene.Library);
        HeadlessTestHelpers.Render(2);
        Assert.That(home.VisibleDockables, Is.Empty);
        var floating = (IDock)scene.Library.Owner!;
        if (reversedInWindow)
        {
            foreach (IDockable tab in tabs[1..])
                scene.Factory.MoveDockable(floating, tab, floating.VisibleDockables![0]);
        }

        Assert.That(floating.VisibleDockables, Is.EqualTo(reversedInWindow ? Enumerable.Reverse(tabs) : tabs));
        scene.WindowOf(scene.Library)!.DockBack();
        HeadlessTestHelpers.Render(2);

        Assert.That(home.VisibleDockables, Is.EqualTo(tabs));
    }

    // Each tab in turn floats, or goes back where it floats already. Each one leaves other tabs behind.
    [AvaloniaTest]
    [TestCase("0101")]
    [TestCase("1010")]
    [TestCase("201120")]
    [TestCase("010010")]
    public async Task Tabs_that_floated_one_by_one_come_back_in_their_order(string turns)
    {
        await using Scene scene = await Scene.CreateAsync($"floating-back-one-by-one-{turns}");
        var home = (IToolDock)scene.Library.Owner!;
        scene.Factory.OpenNewToolTab(home);
        IDockable[] tabs = [.. home.VisibleDockables!];
        Assert.That(tabs, Has.Length.EqualTo(3));

        foreach (IDockable tab in turns.Select(index => tabs[index - '0']))
        {
            if (ReferenceEquals(tab.Owner, home))
                scene.Float(tab);
            else
                scene.Factory.DockBack(tab);
        }

        Assert.That(home.VisibleDockables, Is.EqualTo(tabs));
    }

    [AvaloniaTest]
    public async Task A_tab_comes_back_at_its_place_in_an_order_that_was_changed_meanwhile()
    {
        await using Scene scene = await Scene.CreateAsync("floating-back-reordered");
        var home = (IToolDock)scene.Library.Owner!;
        scene.Factory.OpenNewToolTab(home);
        IDockable[] tabs = [.. home.VisibleDockables!];
        Assert.That(tabs, Has.Length.EqualTo(3));

        scene.Float(tabs[2]);
        scene.Factory.MoveDockable(home, tabs[0], tabs[1]);
        scene.Float(tabs[1]);
        scene.Factory.DockBack(tabs[2]);
        scene.Factory.DockBack(tabs[1]);

        Assert.That(home.VisibleDockables, Is.EqualTo(new[] { tabs[1], tabs[0], tabs[2] }));
    }

    [AvaloniaTest]
    public async Task A_tab_comes_back_behind_the_tool_that_was_picked_in_an_empty_tab_before_it()
    {
        await using Scene scene = await Scene.CreateAsync("floating-back-picked");
        var home = (IToolDock)scene.Library.Owner!;
        IDockable last = home.VisibleDockables![1];
        NewToolTabDockable empty = scene.Factory.OpenNewToolTab(home);
        scene.Factory.MoveDockable(home, empty, last);
        Assert.That(home.VisibleDockables, Is.EqualTo(new IDockable[] { scene.Library, empty, last }));

        scene.Float(last);
        Assert.That(scene.Factory.ReplaceNewToolTab(empty, SceneSettingsTabExtension.Instance), Is.True);
        IDockable picked = home.VisibleDockables[1];
        scene.Factory.DockBack(last);

        Assert.That(home.VisibleDockables, Is.EqualTo(new IDockable[] { scene.Library, picked, last }));
    }

    [AvaloniaTest]
    public async Task A_tab_whose_dock_has_gone_returns_to_the_dock_that_its_tool_opens_in()
    {
        await using Scene scene = await Scene.CreateAsync("floating-back-gone");
        IDockable? anchored = scene.Library.Owner;
        IToolDock beside = scene.Factory.CreateToolDock();
        beside.VisibleDockables = scene.Factory.CreateList<IDockable>();
        scene.Factory.SplitToDock((IDock)scene.Timeline.Owner!, beside, DockOperation.Right);
        scene.Factory.MoveDockable((IDock)scene.Library.Owner!, beside, scene.Library, null);
        scene.Float(scene.Library);
        Assert.That(BeutlDockFactory.Traverse(scene.Editor.DockHost.Layout.Value), Does.Not.Contain(beside));

        scene.Factory.DockBack(scene.Library);

        Assert.That(scene.Library.Owner, Is.SameAs(anchored));
    }

    [AvaloniaTest]
    public async Task A_window_opens_again_where_it_was()
    {
        await using Scene scene = await Scene.CreateAsync("floating-again");
        FloatingToolWindow window = scene.Float(scene.Library);
        window.Position = new PixelPoint(420, 310);
        window.Width = 512;
        window.Height = 333;
        HeadlessTestHelpers.Render(2);
        scene.Factory.DockBack(scene.Library);
        HeadlessTestHelpers.Render(2);

        window = scene.Float(scene.Library);

        Assert.That((window.Position, window.ClientSize), Is.EqualTo((new PixelPoint(420, 310), new Size(512, 333))));
    }

    [AvaloniaTest]
    public async Task The_only_tab_of_a_window_takes_the_window_along_when_it_is_dropped()
    {
        await using Scene scene = await Scene.CreateAsync("floating-only-tab");
        FloatingToolWindow window = scene.Float(scene.Library);
        window.Position = new PixelPoint(100, 100);
        HeadlessTestHelpers.Render(2);
        Point at = HeadlessTestHelpers.Center(TabOf(window, scene.Library), window);

        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseMove(at + new Vector(12, 40), RawInputModifiers.LeftMouseButton);
        window.MouseMove(at + new Vector(50, 120), RawInputModifiers.LeftMouseButton);
        window.MouseUp(at + new Vector(50, 120), MouseButton.Left);
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(scene.WindowOf(scene.Library), Is.SameAs(window));
            Assert.That(window.Position, Is.EqualTo(new PixelPoint(150, 220)));
        });
    }

    // As what the pointer carries says. It docks in every other pane, so in a maximized window there is no other place for it.
    [AvaloniaTest]
    public async Task The_only_tab_of_a_pane_floats_when_it_is_dropped_in_that_pane()
    {
        await using Scene scene = await Scene.CreateAsync("floating-own-pane");
        List<DragPreviewWindow> opened = [];
        using IDisposable watch = Window.WindowOpenedEvent.AddClassHandler<DragPreviewWindow>(
            (window, _) => opened.Add(window)
        );
        ToolTabStripItem tab = TabOf(scene.Main, scene.Timeline);
        Point at = HeadlessTestHelpers.Center(tab, scene.Main);
        PixelPoint corner = tab.PointToScreen(default);
        var by = new Vector(200, 90);

        scene.Main.MouseMove(at);
        scene.Main.MouseDown(at, MouseButton.Left);
        scene.Main.MouseMove(at + new Vector(12, 40), RawInputModifiers.LeftMouseButton);
        scene.Main.MouseMove(at + by, RawInputModifiers.LeftMouseButton);
        string says = ((DragPreviewControl)opened.Single().Content!).Status;
        scene.Main.MouseUp(at + by, MouseButton.Left);
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(says, Is.EqualTo("Float"));
            Assert.That(
                scene.WindowOf(scene.Timeline)?.Position,
                Is.EqualTo(corner + new PixelPoint((int)by.X, (int)by.Y))
            );
        });
    }

    [AvaloniaTest]
    public async Task The_only_tab_of_a_pane_docks_in_a_window_that_lies_over_that_pane()
    {
        await using Scene scene = await Scene.CreateAsync("floating-over-pane");
        FloatingToolWindow window = scene.Float(scene.Library);
        ToolTabStripItem tab = TabOf(scene.Main, scene.Timeline);
        ToolControl pane = tab.FindAncestorOfType<ToolControl>()!;
        window.Position = pane.PointToScreen(new Point(300, 40));
        window.Width = 400;
        window.Height = 260;
        HeadlessTestHelpers.Render(2);
        Point at = HeadlessTestHelpers.Center(tab, scene.Main);
        Point over = scene.Main.PointToClient(window.PointToScreen(new Point(200, 150)));

        scene.Main.MouseMove(at);
        scene.Main.MouseDown(at, MouseButton.Left);
        scene.Main.MouseMove(at + new Vector(12, 40), RawInputModifiers.LeftMouseButton);
        scene.Main.MouseMove(over - new Vector(20, 0), RawInputModifiers.LeftMouseButton);
        scene.Main.MouseMove(over, RawInputModifiers.LeftMouseButton);
        scene.Main.MouseUp(over, MouseButton.Left);
        HeadlessTestHelpers.Render(2);

        Assert.That(
            BeutlDockFactory.TabsOf(window.Window!),
            Is.EquivalentTo(new IDockable[] { scene.Library, scene.Timeline })
        );
    }

    // Nothing else shows the preview, and it cannot be opened again.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_preview_goes_back_into_the_dock_as_its_window_closes(bool withButton)
    {
        await using Scene scene = await Scene.CreateAsync($"floating-preview-{withButton}");
        IDockable? home = scene.Preview.Owner;
        FloatingToolWindow window = scene.Float(scene.Preview);

        if (withButton)
            HeadlessTestHelpers.Click(
                window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CloseButton")
            );
        else
            window.Close();

        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(scene.Preview.Owner, Is.SameAs(home));
            Assert.That(((IDock)home!).VisibleDockables, Does.Contain(scene.Preview));
            Assert.That(window.IsVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task The_close_button_closes_all_tabs_of_the_window()
    {
        await using Scene scene = await Scene.CreateAsync("floating-close");
        FloatingToolWindow window = scene.Float(scene.Library);
        scene.Factory.MoveDockable((IDock)scene.Timeline.Owner!, (IDock)scene.Library.Owner!, scene.Timeline, null);
        HeadlessTestHelpers.Render(2);

        HeadlessTestHelpers.Click(
            window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CloseButton")
        );
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(
                scene.Factory.EnumerateTools(),
                Does.Not.Contain(scene.Library).And.Not.Contain(scene.Timeline)
            );
            Assert.That(window.IsVisible, Is.False);
        });
    }

    // Its buttons would be out of reach.
    [AvaloniaTest]
    public async Task A_window_opens_inside_the_screen()
    {
        await using Scene scene = await Scene.CreateAsync("floating-screen");
        PixelRect area = scene.Main.Screens.ScreenFromWindow(scene.Main)!.WorkingArea;

        scene.Factory.SplitToWindow(
            (IDock)scene.Library.Owner!,
            scene.Library,
            area.Right - 200,
            area.Bottom - 150,
            500,
            400,
            null
        );
        HeadlessTestHelpers.Render(2);
        FloatingToolWindow window = scene.WindowOf(scene.Library)!;
        Assert.That(
            new PixelRect(window.Position, PixelSize.FromSize(window.ClientSize, 1)),
            Is.EqualTo(new PixelRect(area.Right - 500, area.Bottom - 400, 500, 400))
        );
    }

    // Over the main window, which owns it, but not over dialogs and other applications.
    [AvaloniaTest]
    public async Task A_window_belongs_to_the_main_window_and_is_not_above_everything()
    {
        await using Scene scene = await Scene.CreateAsync("floating-owner");
        FloatingToolWindow window = scene.Float(scene.Library);

        Assert.That((window.Topmost, window.Owner), Is.EqualTo((false, (WindowBase)scene.Main)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_windows_of_a_layout_go_as_another_one_takes_its_place(bool resets)
    {
        await using Scene scene = await Scene.CreateAsync($"floating-layout-{resets}");
        FloatingToolWindow library = scene.Float(scene.Library);
        FloatingToolWindow preview = scene.Float(scene.Preview);

        if (resets)
            scene.Editor.DockHost.ResetLayout();
        else
            scene.Editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Portrait);
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That((library.IsVisible, preview.IsVisible), Is.EqualTo((false, false)));
            Assert.That(scene.Factory.HostWindows, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task The_window_of_the_preview_goes_with_its_scene()
    {
        await using Scene scene = await Scene.CreateAsync("floating-preview-scene");
        FloatingToolWindow window = scene.Float(scene.Preview);
        int closed = 0;
        window.Closed += (_, _) => closed++;

        await TestShell.Editor.CloseTabItem(scene.Editor.Scene);
        HeadlessTestHelpers.Settle();

        Assert.That((window.IsVisible, closed), Is.EqualTo((false, 1)));
    }

    // With its owner a window closes, and its tools with it. The editor is shown again as the user comes back to its scene.
    [AvaloniaTest]
    public async Task A_window_does_not_go_with_another_one_that_was_floated_before_it()
    {
        await using Scene scene = await Scene.CreateAsync("floating-two-windows");
        FloatingToolWindow first = scene.Float(scene.Library);
        object? editor = scene.Main.Content;
        scene.Main.Content = null;
        HeadlessTestHelpers.Render();
        scene.Main.Content = editor;
        HeadlessTestHelpers.Render(2);
        FloatingToolWindow second = scene.Float(scene.Timeline);

        first.DockBack();
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(second.Owner, Is.SameAs(scene.Main));
            Assert.That((first.IsVisible, second.IsVisible), Is.EqualTo((false, true)));
            Assert.That(scene.WindowOf(scene.Timeline), Is.SameAs(second));
        });
    }

    [AvaloniaTest]
    public async Task Only_the_pane_at_the_top_right_keeps_clear_of_the_buttons_and_every_pane_leaves_room_to_move_the_window()
    {
        await using Scene scene = await Scene.CreateAsync("floating-split");
        FloatingToolWindow window = scene.Float(scene.Library);
        window.Width = 640;
        IDockable timeline = scene.Timeline;
        IToolDock right = AddPane(DockOperation.Right);
        scene.Factory.MoveDockable((IDock)timeline.Owner!, right, timeline, null);
        for (int i = 0; i < 8; i++)
            scene.Factory.OpenNewToolTab((IToolDock)scene.Library.Owner!);
        for (int i = 0; i < 8; i++)
            scene.Factory.OpenNewToolTab(right);
        HeadlessTestHelpers.Render(4);
        FrameClock.SkipMotion(window);

        Rect buttons = PlaceOf(window.GetVisualDescendants().OfType<FloatingWindowButtons>().Single());
        Assert.Multiple(() =>
        {
            Assert.That((buttons.Right, buttons.Top), Is.EqualTo((window.ClientSize.Width, 0d)));
            Assert.That(FreeRoom(scene.Library), Is.InRange(32, 60));
            Assert.That(FreeRoom(timeline), Is.InRange(32 + buttons.Width, 60 + buttons.Width));
        });

        IToolDock AddPane(DockOperation side)
        {
            IToolDock pane = scene.Factory.CreateToolDock();
            pane.VisibleDockables = scene.Factory.CreateList<IDockable>();
            scene.Factory.SplitToDock((IDock)scene.Library.Owner!, pane, side);
            return pane;
        }

        // Beside the tabs and the add button.
        double FreeRoom(IDockable tab)
        {
            ToolTabHeaderPanel header = window
                .GetVisualDescendants()
                .OfType<ToolTabHeaderPanel>()
                .Single(header => ReferenceEquals(header.DataContext, tab.Owner));
            Rect add = PlaceOf(header.GetVisualDescendants().OfType<ToolTabAddButton>().Single());
            return PlaceOf(header).Right - add.Right;
        }

        Rect PlaceOf(Visual visual) => new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);
    }

    [AvaloniaTest]
    public async Task The_menu_of_a_tab_offers_what_can_be_done_where_the_tab_is()
    {
        await using Scene scene = await Scene.CreateAsync("floating-menu");
        string[] docked = [.. OpenMenu(scene.Main, scene.Library).Select(item => $"{item.Header}".Replace("_", ""))];
        FloatingToolWindow window = scene.Float(scene.Library);
        string[] alone = [.. OpenMenu(window, scene.Library).Select(item => $"{item.Header}".Replace("_", ""))];
        scene.Factory.OpenNewToolTab((IToolDock)scene.Library.Owner!);
        HeadlessTestHelpers.Render(2);
        string[] besideAnother = [.. OpenMenu(window, scene.Library).Select(item => $"{item.Header}".Replace("_", ""))];

        Assert.Multiple(() =>
        {
            Assert.That(docked, Is.EqualTo(new[] { "Float", "Float all", "Auto Hide", "Close" }));
            Assert.That(alone, Is.EqualTo(new[] { "Dock", "Close" }));
            Assert.That(besideAnother, Is.EqualTo(new[] { "Float", "Dock", "Close" }));
        });
    }

    // The pointer rests over a pane that would take the tab.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Ctrl_floats_a_dragged_tab_where_it_would_dock(bool letsGo)
    {
        using var scene = new DockMotionScene();
        List<DragPreviewWindow> opened = [];
        using IDisposable watch = Window.WindowOpenedEvent.AddClassHandler<DragPreviewWindow>(
            (window, _) => opened.Add(window)
        );
        IDockable tool = scene.Left.VisibleDockables![1];
        Point from = HeadlessTestHelpers.Center(scene.TabOf(tool), scene.Window);
        Point over = HeadlessTestHelpers.Center(scene.PaneOf(scene.Center), scene.Window);
        scene.Window.MouseMove(from);
        scene.Window.MouseDown(from, MouseButton.Left);
        scene.Window.MouseMove(from + new Vector(12, 12), RawInputModifiers.LeftMouseButton);
        scene.Window.MouseMove(from + new Vector(20, 80), RawInputModifiers.LeftMouseButton);
        scene.Window.MouseMove(over, RawInputModifiers.LeftMouseButton);
        var carried = (DragPreviewControl)opened.Single().Content!;
        List<string> says = [carried.Status];

        scene.Window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
        says.Add(carried.Status);
        if (letsGo)
        {
            scene.Window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);
            says.Add(carried.Status);
        }

        scene.Window.MouseUp(over, MouseButton.Left, letsGo ? RawInputModifiers.None : RawInputModifiers.Control);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(says, Is.EqualTo(letsGo ? new[] { "Dock", "Float", "Dock" } : ["Dock", "Float"]));
            Assert.That(ReferenceEquals(tool.Owner, scene.Center), Is.EqualTo(letsGo));
            Assert.That(tool.Owner, Is.Not.SameAs(scene.Left));
        });
    }

    public enum Way
    {
        Button,
        DoubleClick,
        Menu,
    }

    private static ToolTabStripItem TabOf(Visual root, IDockable tool) =>
        root.GetVisualDescendants().OfType<ToolTabStripItem>().Single(tab => ReferenceEquals(tab.DataContext, tool));

    // The second press can close the window.
    private static void DoubleClick(Window window, Point at)
    {
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        window.MouseDown(at, MouseButton.Left);
        if (window.IsVisible)
            window.MouseUp(at, MouseButton.Left);
        HeadlessTestHelpers.Render();
    }

    // The entries that the menu of the tab shows.
    private static MenuItem[] OpenMenu(TopLevel topLevel, IDockable tool)
    {
        ToolTabStripItem tab = TabOf(topLevel, tool);
        HeadlessTestHelpers.Click(tab, button: MouseButton.Right, ticks: 2);
        ContextMenu menu = tab.GetVisualDescendants()
            .OfType<Control>()
            .Prepend(tab)
            .Select(control => control.ContextMenu)
            .First(menu => menu is not null)!;
        Assert.That(menu.IsOpen, Is.True);
        MenuItem[] shown =
        [
            .. menu.Items.OfType<MenuItem>().Where(item => item is { IsVisible: true, IsEffectivelyEnabled: true }),
        ];
        menu.Close();
        HeadlessTestHelpers.Render();
        return shown;
    }

    // An editor in a window of its own.
    private sealed class Scene : IAsyncDisposable
    {
        private Scene(Window main, EditViewModel editor)
        {
            Main = main;
            Editor = editor;
            Library = Factory.EnumerateTools().First(tool => tool.ToolContext is LibraryTabViewModel);
            Timeline = Factory.EnumerateTools().First(tool => tool.ToolContext is TimelineTabViewModel);
            Preview = BeutlDockFactory.Traverse(editor.DockHost.Layout.Value).OfType<PlayerToolDockable>().Single();
        }

        public Window Main { get; }

        public EditViewModel Editor { get; }

        public BeutlDockFactory Factory => Editor.DockHost.Factory;

        public BeutlToolDockable Library { get; }

        public BeutlToolDockable Timeline { get; }

        public PlayerToolDockable Preview { get; }

        public static async Task<Scene> CreateAsync(string name)
        {
            await TestReset.ResetShellAsync();
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name);
            var main = new Window
            {
                Content = new EditView { DataContext = editor },
                Width = 1200,
                Height = 760,
            };
            main.Show();
            HeadlessTestHelpers.Render(3);
            return new Scene(main, editor);
        }

        public FloatingToolWindow? WindowOf(IDockable tool) =>
            Factory.FindRoot(tool, _ => true)?.Window?.Host as FloatingToolWindow;

        public FloatingToolWindow Float(IDockable tool)
        {
            Factory.FloatDockable(tool);
            HeadlessTestHelpers.Render(2);
            return WindowOf(tool)!;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (IHostWindow window in Factory.HostWindows.ToArray())
                window.Exit();
            Main.Close();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }
}
