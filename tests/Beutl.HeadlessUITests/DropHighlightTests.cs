using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Testing.Headless;
using Beutl.Views.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using static Beutl.HeadlessUITests.DockMotionScene;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class DropHighlightTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void The_highlight_fades_in_and_glides_from_zone_to_zone(bool reduceMotion)
    {
        using var scene = new DockMotionScene(reduceMotion);
        Drag(scene, scene.Left.VisibleDockables![1], scene.Center);
        Rect pane = scene.PlaceOf(scene.Center);

        MoveTo(scene, DockOperation.Fill);
        List<(Rect Place, double Opacity)> appearing = EachFrame(scene);
        Assert.Multiple(() =>
        {
            Assert.That(appearing.Select(frame => frame.Opacity), Is.Ordered.Ascending);
            Assert.That(appearing.Select(frame => frame.Opacity).Distinct().Count(), Is.GreaterThan(3));
            Assert.That(appearing[^1].Opacity, Is.EqualTo(1));
            Assert.That(
                appearing.Select(frame => frame.Place).Distinct(),
                Is.EqualTo(new[] { new Rect(pane.Size) }),
                "It appears in place."
            );
        });

        MoveTo(scene, DockOperation.Right);
        List<(Rect Place, double Opacity)> gliding = EachFrame(scene);
        var half = new Rect(pane.Width / 2, 0, pane.Width / 2, pane.Height);
        Assert.Multiple(() =>
        {
            Assert.That(gliding.Select(frame => frame.Opacity), Is.All.EqualTo(1));
            Assert.That(gliding.Select(frame => frame.Place.X), Is.Ordered.Ascending);
            Assert.That(gliding.Select(frame => frame.Place.Right), Is.All.EqualTo(pane.Width));
            Assert.That(
                gliding.Select(frame => frame.Place.X).Distinct().Count(),
                reduceMotion ? Is.EqualTo(1) : Is.GreaterThan(6)
            );
            Assert.That(gliding[^1].Place, Is.EqualTo(half));
        });
    }

    // Where the tabs of the pane that the tab is from are joined, there is nothing to do.
    [AvaloniaTest]
    public void The_highlight_stays_as_the_pointer_crosses_a_place_without_a_zone_and_goes_when_it_rests_there()
    {
        using var scene = new DockMotionScene();
        Drag(scene, scene.Left.VisibleDockables![1], scene.Left);
        MoveTo(scene, DockOperation.Right);
        scene.Clock.Advance(Settled);
        Point middle = HeadlessTestHelpers.Center(scene.PaneOf(scene.Left), scene.Window);

        scene.Window.MouseMove(middle, RawInputModifiers.LeftMouseButton);
        List<(Rect Place, double Opacity)> crossing = EachFrame(scene, FrameClock.Frame * 2);
        MoveTo(scene, DockOperation.Left);
        crossing.AddRange(EachFrame(scene));
        Assert.That(crossing.Select(frame => frame.Opacity), Is.All.EqualTo(1));

        scene.Window.MouseMove(middle, RawInputModifiers.LeftMouseButton);
        List<(Rect Place, double Opacity)> resting = EachFrame(scene);
        Assert.Multiple(() =>
        {
            Assert.That(resting.Select(frame => frame.Opacity), Is.Ordered.Descending);
            Assert.That(resting.Select(frame => frame.Opacity).Distinct().Count(), Is.GreaterThan(3));
            Assert.That(resting[^1].Opacity, Is.Zero);
        });
    }

    [AvaloniaTest]
    public void A_tab_dropped_on_the_tabs_of_another_pane_joins_them()
    {
        using var scene = new DockMotionScene();
        IDockable tool = scene.Left.VisibleDockables![1];
        Drag(scene, tool, scene.Center);
        Point at = HeadlessTestHelpers.Center(scene.TabOf(scene.Center.VisibleDockables![0]), scene.Window);
        scene.Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
        (Rect place, double opacity) = EachFrame(scene)[^1];

        scene.Window.MouseUp(at, MouseButton.Left);

        Assert.Multiple(() =>
        {
            Assert.That((place, opacity), Is.EqualTo((new Rect(scene.PlaceOf(scene.Center).Size), 1d)));
            Assert.That(tool.Owner, Is.SameAs(scene.Center));
        });
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    public void A_tab_that_comes_back_to_its_own_strip_stays_where_it_was(int index)
    {
        using var scene = new DockMotionScene();
        IDockable tool = scene.Left.VisibleDockables![index];
        IDockable[] tabs = [.. scene.Left.VisibleDockables];
        Point first = HeadlessTestHelpers.Center(scene.TabOf(scene.Left.VisibleDockables![0]), scene.Window);
        Drag(scene, tool, scene.Center);
        scene.Window.MouseMove(first, RawInputModifiers.LeftMouseButton);
        scene.Window.MouseUp(first, MouseButton.Left);
        scene.Clock.Advance(Settled);
        Assert.That(scene.Left.VisibleDockables, Is.EqualTo(tabs));

        // The strip takes the tabs of other panes again.
        tool = scene.Center.VisibleDockables![1];
        Drag(scene, tool, scene.Left);
        scene.Window.MouseMove(first, RawInputModifiers.LeftMouseButton);
        Assert.That(EachFrame(scene)[^1].Opacity, Is.EqualTo(1));
        scene.Window.MouseUp(first, MouseButton.Left);
        Assert.That(tool.Owner, Is.SameAs(scene.Left));
    }

    [AvaloniaTest]
    public void The_only_tab_of_a_pane_can_come_back_too()
    {
        using var scene = new DockMotionScene();
        scene.Factory.CloseDockable(scene.Left.VisibleDockables![1]);
        scene.Clock.Advance(Settled);
        IDockable tool = scene.Left.VisibleDockables![0];
        Point home = HeadlessTestHelpers.Center(scene.TabOf(tool), scene.Window);

        Drag(scene, tool, scene.Center);
        scene.Window.MouseMove(home, RawInputModifiers.LeftMouseButton);
        scene.Window.MouseUp(home, MouseButton.Left);

        Assert.That(scene.Left.VisibleDockables, Is.EqualTo(new[] { tool }));
        Assert.That(scene.Dock.IsDraggingDock, Is.False);
    }

    // Dock's target still has the size of the pane before as the pointer comes in.
    [AvaloniaTest]
    public void The_first_place_in_another_pane_is_already_told_by_the_size_of_that_pane()
    {
        using var scene = new DockMotionScene();
        IDockable tool = scene.Left.VisibleDockables![1];
        Drag(scene, tool, scene.Left);
        Rect pane = scene.PlaceOf(scene.Center);
        // In the middle of this one, and at the right side of the narrower one.
        Point at = pane.Position + new Point(pane.Width * 0.45, pane.Height * 0.5);

        scene.Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
        scene.Window.MouseUp(at, MouseButton.Left);

        Assert.That(tool.Owner, Is.SameAs(scene.Center));
    }

    // Every place in a pane is in a zone: its sides split it, and the header and the middle join the tabs.
    [AvaloniaTest]
    [TestCase(0.02, 0.5, DockOperation.Left)]
    [TestCase(0.24, 0.95, DockOperation.Left)]
    [TestCase(0.98, 0.5, DockOperation.Right)]
    [TestCase(0.5, 0.15, DockOperation.Top)]
    [TestCase(0.5, 0.95, DockOperation.Bottom)]
    [TestCase(0.5, 0.5, DockOperation.Fill)]
    [TestCase(0.98, 0.05, DockOperation.Fill)]
    public void The_place_of_the_pointer_in_a_pane_tells_where_the_tab_goes(double x, double y, DockOperation operation)
    {
        using var scene = new DockMotionScene();
        IDockable tool = scene.Left.VisibleDockables![1];
        Drag(scene, tool, scene.Center);
        Rect pane = scene.PlaceOf(scene.Center);
        Point at = pane.Position + new Point(pane.Width * x, pane.Height * y);
        scene.Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
        Rect shown = EachFrame(scene)[^1].Place;

        scene.Window.MouseUp(at, MouseButton.Left);
        scene.Clock.Advance(Settled);
        IToolDock owner = (IToolDock)tool.Owner!;
        Assert.Multiple(() =>
        {
            Assert.That(
                shown,
                Is.EqualTo(
                        operation switch
                        {
                            DockOperation.Left => new Rect(0, 0, pane.Width / 2, pane.Height),
                            DockOperation.Right => new Rect(pane.Width / 2, 0, pane.Width / 2, pane.Height),
                            DockOperation.Top => new Rect(0, 0, pane.Width, pane.Height / 2),
                            DockOperation.Bottom => new Rect(0, pane.Height / 2, pane.Width, pane.Height / 2),
                            _ => new Rect(pane.Size),
                        }
                    )
                    .Using<Rect>(
                        (a, b) =>
                            Math.Abs(a.X - b.X)
                                + Math.Abs(a.Y - b.Y)
                                + Math.Abs(a.Right - b.Right)
                                + Math.Abs(a.Bottom - b.Bottom)
                            < 2.01
                    )
            );
            Assert.That(ReferenceEquals(owner, scene.Center), Is.EqualTo(operation == DockOperation.Fill));
            Rect placed = scene.PlaceOf(owner);
            Rect other = scene.PlaceOf(scene.Center);
            Assert.That(
                operation switch
                {
                    DockOperation.Left => placed.Right <= other.Left,
                    DockOperation.Right => placed.Left >= other.Right,
                    DockOperation.Top => placed.Bottom <= other.Top,
                    DockOperation.Bottom => placed.Top >= other.Bottom,
                    _ => placed == other,
                },
                Is.True
            );
        });
    }

    // Also over the names of the tools that hide at that edge.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void At_an_edge_of_the_window_only_the_highlight_beside_everything_shows(bool hidesTool)
    {
        using var scene = new DockMotionScene();
        IDockable tool = scene.Center.VisibleDockables![1];
        if (hidesTool)
        {
            scene.Factory.PinDockable(scene.Left.VisibleDockables![1]);
            scene.Clock.Advance(Settled);
        }

        Drag(scene, tool, scene.Left);
        MoveTo(scene, DockOperation.Left);
        scene.Clock.Advance(Settled);
        var edge = new Point(scene.PlaceOf(scene.Left).X + 4, 300);
        scene.Window.MouseMove(edge, RawInputModifiers.LeftMouseButton);
        scene.Clock.Advance(Settled);

        Assert.Multiple(() =>
        {
            DropHighlight[] shown =
            [
                .. scene
                    .Window.GetVisualDescendants()
                    .OfType<DropHighlight>()
                    .Where(highlight => highlight.Opacity > 0),
            ];
            Assert.That(shown, Has.Length.EqualTo(1));
            Assert.That(shown[0].TemplatedParent, Is.InstanceOf<GlobalDockTarget>());
        });

        scene.Window.MouseUp(edge, MouseButton.Left);
        scene.Clock.Advance(Settled);
        Rect placed = scene.PlaceOf((IDockable)tool.Owner!);
        Assert.That(placed.Right, Is.LessThanOrEqualTo(scene.PlaceOf(scene.Left).Left));
        Assert.That(placed.Height, Is.EqualTo(scene.PlaceOf(scene.Left).Height));
    }

    // Dock keeps the size of the window that carries the name.
    [AvaloniaTest]
    public void What_the_pointer_carries_says_that_the_tab_would_float_or_which_key_floats_it()
    {
        using var scene = new DockMotionScene();
        List<DragPreviewWindow> opened = [];
        using IDisposable watch = Window.WindowOpenedEvent.AddClassHandler<DragPreviewWindow>(
            (window, _) => opened.Add(window)
        );
        Drag(scene, scene.Left.VisibleDockables![1], scene.Center);
        HeadlessTestHelpers.Settle();
        var carried = (DragPreviewControl)opened.Single().Content!;
        Control says = Part("PART_Float");
        Control key = Part("PART_FloatKey");
        Control surface = Part("PART_Surface");
        double docked = surface.Bounds.Width;
        Assert.That((carried.Status, says.Opacity, key.Opacity), Is.EqualTo(("Dock", 0d, 1d)));

        scene.Window.MouseMove(
            HeadlessTestHelpers.Center(scene.PaneOf(scene.Left), scene.Window),
            RawInputModifiers.LeftMouseButton
        );
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That((carried.Status, says.Opacity, key.Opacity), Is.EqualTo(("Float", 1d, 0d)));
            Assert.That(surface.Bounds.Width, Is.EqualTo(docked));
            Assert.That(TopLevel.GetTopLevel(carried)!.ClientSize.Width, Is.GreaterThanOrEqualTo(surface.Bounds.Width));
        });

        Control Part(string name) =>
            carried.GetVisualDescendants().OfType<Control>().Single(control => control.Name == name);
    }

    [AvaloniaTest]
    public void The_highlight_fades_out_where_the_tab_is_dropped_and_leaves_nothing_behind()
    {
        using var scene = new DockMotionScene();
        IDockable tool = scene.Left.VisibleDockables![1];
        Drag(scene, tool, scene.Center);
        Point zone = MoveTo(scene, DockOperation.Right);
        scene.Clock.Advance(Settled);
        OverlayLayer layer = OverlayLayer.GetOverlayLayer(scene.Window)!;
        int before = layer.Children.Count;

        scene.Window.MouseUp(zone, MouseButton.Left);
        List<double> opacities = [];
        for (TimeSpan at = TimeSpan.Zero; at < Settled; at += FrameClock.Frame)
        {
            scene.Clock.NextFrame();
            if (layer.Children.Count > before)
                opacities.Add(layer.Children[^1].Opacity);
            Assert.That(scene.FindFault(), Is.Null);
        }

        Assert.Multiple(() =>
        {
            Assert.That(tool.Owner, Is.Not.SameAs(scene.Left));
            Assert.That(opacities, Has.Count.GreaterThan(3));
            Assert.That(opacities, Is.Ordered.Descending);
            Assert.That(layer.Children, Has.Count.EqualTo(before));
        });
    }

    // Takes hold of a tab and carries it to the middle of a pane.
    private static void Drag(DockMotionScene scene, IDockable tool, IDockable target)
    {
        Point at = HeadlessTestHelpers.Center(scene.TabOf(tool), scene.Window);
        scene.Window.MouseMove(at);
        scene.Window.MouseDown(at, MouseButton.Left);
        scene.Window.MouseMove(at + new Vector(12, 12), RawInputModifiers.LeftMouseButton);
        scene.Window.MouseMove(at + new Vector(20, 80), RawInputModifiers.LeftMouseButton);
        scene.Window.MouseMove(
            HeadlessTestHelpers.Center(scene.PaneOf(target), scene.Window),
            RawInputModifiers.LeftMouseButton
        );
        scene.Clock.NextFrame();
    }

    private static Point MoveTo(DockMotionScene scene, DockOperation operation)
    {
        Point at = CenterOf(scene, operation);
        scene.Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
        return at;
    }

    // Joining the tabs is what the pane does where none of its sides is.
    private static Point CenterOf(DockMotionScene scene, DockOperation operation) =>
        HeadlessTestHelpers.Center(
            operation == DockOperation.Fill ? Target(scene) : Target(scene).GetSelector(operation)!,
            scene.Window
        );

    private static List<(Rect Place, double Opacity)> EachFrame(DockMotionScene scene, TimeSpan? time = null)
    {
        DropHighlight highlight = Target(scene).GetVisualDescendants().OfType<DropHighlight>().Single();
        List<(Rect, double)> frames = [];
        for (TimeSpan at = TimeSpan.Zero; at < (time ?? Settled); at += FrameClock.Frame)
        {
            scene.Clock.NextFrame();
            frames.Add((highlight.Child!.Bounds.Inflate(highlight.Child.Margin), highlight.Opacity));
        }

        return frames;
    }

    private static DockTarget Target(DockMotionScene scene) =>
        scene.Window.GetVisualDescendants().OfType<DockTarget>().Single(target => target.IsEffectivelyVisible);
}
