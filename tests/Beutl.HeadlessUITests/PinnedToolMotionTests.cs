using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;
using Beutl.Testing.Headless;
using Beutl.Views.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using static Beutl.HeadlessUITests.DockMotionScene;

namespace Beutl.HeadlessUITests;

// Tools that hide at an edge of the dock, which Dock calls pinned.
[TestFixture, NonParallelizable]
public sealed class PinnedToolMotionTests
{
    [AvaloniaTest]
    public void The_strip_opens_for_the_first_tool_that_hides_and_closes_after_the_last()
    {
        using var scene = new DockMotionScene();
        var tool = (ColoredTool)scene.Left.VisibleDockables![1];

        scene.Factory.PinDockable(tool);
        List<double> opening = EachFrame(scene, () => scene.PlaceOf(scene.Left).X);
        scene.Factory.PinDockable(tool);
        List<double> closing = EachFrame(scene, () => scene.PlaceOf(scene.Left).X);

        Assert.Multiple(() =>
        {
            Assert.That(opening[0], Is.LessThan(2));
            Assert.That(opening, Is.Ordered.Ascending);
            Assert.That(opening[^1], Is.GreaterThan(20));
            Assert.That(opening.Distinct().Count(), Is.GreaterThan(6));
            Assert.That(closing[0], Is.EqualTo(opening[^1]).Within(2));
            Assert.That(closing, Is.Ordered.Descending);
            Assert.That(closing.Distinct().Count(), Is.GreaterThan(6));
            Assert.That(closing[^1], Is.Zero);
            Assert.That(tool.Owner, Is.SameAs(scene.Left));
        });
    }

    // A control of its own opens the strip, and not the frames that the rest of the dock goes by.
    [AvaloniaTest]
    public void The_strip_opens_as_briskly_as_the_panes_make_way_for_each_other()
    {
        using var scene = new DockMotionScene();
        var tool = (ColoredTool)scene.Left.VisibleDockables![1];
        double start = scene.PlaceOf(scene.Center).Right;
        scene.CloseAll(scene.Right);
        scene.Factory.PinDockable(tool);
        List<(double Strip, double Pane)> frames = EachFrame(scene, () =>
            (scene.PlaceOf(scene.Left).X, scene.PlaceOf(scene.Center).Right)
        );

        (double strip, double pane) = frames[^1];
        (double Strip, double Pane) late = frames[8];
        Assert.Multiple(() =>
        {
            Assert.That(late.Strip / strip, Is.GreaterThan(0.9), string.Join(' ', frames.Select(frame => frame.Strip)));
            Assert.That(
                (late.Pane - start) / (pane - start),
                Is.GreaterThan(0.9),
                string.Join(' ', frames.Select(frame => frame.Pane))
            );
        });
    }

    [AvaloniaTest]
    [TestCase("Left")]
    [TestCase("Bottom")]
    public void The_tools_at_an_edge_open_a_gap_for_one_that_hides_and_close_it_as_it_comes_back(string edge)
    {
        using var scene = new DockMotionScene();
        IToolDock dock = scene.Docks.Single(dock => dock.Id == edge);
        ColoredTool first = Hide(scene, dock);
        double alone = LengthOf(scene, edge);
        var second = (ColoredTool)dock.VisibleDockables!.Single();

        scene.Factory.PinDockable(second);
        List<double> opening = EachFrame(scene, () => LengthOf(scene, edge));
        double start = PlaceInStrip(scene, second);
        Assert.Multiple(() =>
        {
            Assert.That(opening[0], Is.EqualTo(alone).Within(2));
            Assert.That(opening, Is.Ordered.Ascending);
            Assert.That(opening.Distinct().Count(), Is.GreaterThan(6));
            Assert.That(start, Is.EqualTo(PlaceInStrip(scene, first) + alone).Within(1));
        });

        scene.Factory.PinDockable(first);
        List<double> closing = EachFrame(scene, () => PlaceInStrip(scene, second));
        Assert.Multiple(() =>
        {
            Assert.That(closing[0], Is.EqualTo(start).Within(2));
            Assert.That(closing, Is.Ordered.Descending);
            Assert.That(closing.Distinct().Count(), Is.GreaterThan(6));
            Assert.That(closing[^1], Is.EqualTo(start - alone).Within(1));
        });
    }

    [AvaloniaTest]
    [TestCase("Left")]
    [TestCase("Bottom")]
    public void A_tool_dragged_along_its_edge_settles_from_where_it_is_let_go(string edge)
    {
        using var scene = new DockMotionScene();
        IToolDock dock = scene.Docks.Single(dock => dock.Id == edge);
        ColoredTool dragged = Hide(scene, dock);
        ColoredTool other = Hide(scene, dock);
        double origin = PlaceInStrip(scene, dragged);
        double end = PlaceInStrip(scene, other);
        Point at = HeadlessTestHelpers.Center(ItemOf(scene, dragged), scene.Window);
        Vector past = (edge == "Left" ? new Vector(0, 1) : new Vector(1, 0)) * (end - origin) * 0.8;

        scene.Window.MouseMove(at);
        scene.Window.MouseDown(at, MouseButton.Left);
        scene.Window.MouseMove(at + (past / 2), RawInputModifiers.LeftMouseButton);
        scene.Window.MouseMove(at + past, RawInputModifiers.LeftMouseButton);
        List<double> making = EachFrame(scene, () => PlaceInStrip(scene, other));
        double letGo = PlaceInStrip(scene, dragged);
        scene.Window.MouseUp(at + past, MouseButton.Left);
        LayOut(scene.Window);
        double setsOff = PlaceInStrip(scene, dragged);
        List<double> settling = EachFrame(scene, () => PlaceInStrip(scene, dragged));

        Assert.Multiple(() =>
        {
            Assert.That(letGo, Is.EqualTo(origin + past.Length).Within(2), "The tool stays at the pointer.");
            Assert.That(making, Is.Ordered.Descending);
            Assert.That(making[^1], Is.EqualTo(origin).Within(1));
            Assert.That(scene.HiddenTools, Is.EqualTo(new[] { other, dragged }));
            Assert.That(setsOff, Is.EqualTo(letGo).Within(2), "The tool jumped as it was let go.");
            Assert.That(settling, Is.Ordered.Ascending);
            Assert.That(settling[^1], Is.EqualTo(end).Within(1));
        });
    }

    [AvaloniaTest]
    [TestCase("Left")]
    [TestCase("Right")]
    [TestCase("Bottom")]
    public void A_hidden_tool_slides_out_from_its_edge_and_back(string edge)
    {
        using var scene = new DockMotionScene();
        IToolDock dock = scene.Docks.Single(dock => dock.Id == edge);
        ColoredTool tool = Hide(scene, dock);

        scene.Factory.TogglePreviewPinnedDockable(tool);
        List<double> coming = EachFrame(scene, () => WayOf(scene));
        Size size = scene
            .Dock.GetVisualDescendants()
            .OfType<PinnedDockSlide>()
            .Single()
            .GetVisualDescendants()
            .OfType<ToolDockControl>()
            .Single()
            .Bounds.Size;
        double length = edge == "Bottom" ? size.Height : size.Width;
        Assert.Multiple(() =>
        {
            Assert.That(coming[0], Is.EqualTo(length).Within(length * FirstStep), "It starts out of sight.");
            Assert.That(coming, Is.Ordered.Descending);
            Assert.That(coming.Distinct().Count(), Is.GreaterThan(6));
            Assert.That(coming[^1], Is.Zero);
        });

        scene.Factory.HidePreviewingDockables(scene.Root);
        (int, int, int) color = (tool.Color.R, tool.Color.G, tool.Color.B);
        Rect area = scene.PlaceOf(scene.Dock.GetVisualDescendants().OfType<PinnedDockSlide>().Single());
        Point middle = edge switch
        {
            "Left" => new Point(area.Left + 20, area.Center.Y),
            "Right" => new Point(area.Right - 20, area.Center.Y),
            _ => new Point(area.Center.X, area.Bottom - 20),
        };
        List<bool> shown = EachFrame(scene, () => scene.PixelAt(middle) == color);
        Assert.Multiple(() =>
        {
            Assert.That(shown.Count(isShown => isShown), Is.InRange(3, 12), "Its picture goes back under the edge.");
            Assert.That(shown, Is.Ordered.Descending);
            Assert.That(scene.FindFault(), Is.Null);
        });
    }

    [AvaloniaTest]
    public void A_tool_that_takes_the_place_of_another_at_its_edge_is_there_at_once()
    {
        using var scene = new DockMotionScene();
        ColoredTool one = Hide(scene, scene.Left);
        ColoredTool other = Hide(scene, scene.Left);
        ColoredTool below = Hide(scene, scene.Bottom);
        scene.Factory.TogglePreviewPinnedDockable(one);
        scene.Clock.Advance(Settled);

        scene.Factory.TogglePreviewPinnedDockable(other);
        Assert.That(EachFrame(scene, () => WayOf(scene)), Is.All.LessThan(1));

        scene.Factory.TogglePreviewPinnedDockable(below);
        Assert.That(
            EachFrame(scene, () => WayOf(scene)).Distinct().Count(),
            Is.GreaterThan(6),
            "One at another edge slides out from there."
        );
    }

    [AvaloniaTest]
    public void Where_motion_is_reduced_a_hidden_tool_fades_in_place()
    {
        using var scene = new DockMotionScene(reduceMotion: true);
        ColoredTool tool = Hide(scene, scene.Left);
        double strip = scene.PlaceOf(scene.Center).X;

        scene.Factory.TogglePreviewPinnedDockable(tool);
        var grid = (Grid)scene.Dock.GetVisualDescendants().OfType<PinnedDockSlide>().Single().Child!;
        List<double> opacities = EachFrame(scene, () =>
        {
            Assert.That(WayOf(scene), Is.Zero);
            return grid.Opacity;
        });

        Assert.Multiple(() =>
        {
            Assert.That(opacities, Is.Ordered.Ascending);
            Assert.That(opacities[0], Is.LessThan(0.5));
            Assert.That(opacities[^1], Is.EqualTo(1));
            Assert.That(scene.PlaceOf(scene.Center).X, Is.EqualTo(strip), "What it covers stays where it is.");
        });
    }

    [AvaloniaTest]
    public void A_tool_that_is_out_is_there_at_once_as_the_dock_comes_back_into_a_window()
    {
        using var scene = new DockMotionScene();
        scene.Factory.TogglePreviewPinnedDockable(Hide(scene, scene.Left));
        scene.Clock.Advance(Settled);

        scene.Window.Content = null;
        scene.Clock.NextFrame();
        scene.Window.Content = scene.Dock;
        Assert.That(EachFrame(scene, () => WayOf(scene)), Is.All.Zero);
    }

    private static ColoredTool Hide(DockMotionScene scene, IToolDock dock)
    {
        var tool = (ColoredTool)dock.VisibleDockables![^1];
        scene.Factory.PinDockable(tool);
        scene.Clock.Advance(Settled);
        return tool;
    }

    private static ToolPinItemControl ItemOf(DockMotionScene scene, ColoredTool tool) =>
        scene.Dock.GetVisualDescendants().OfType<ToolPinItemControl>().Single(item => item.DataContext == tool);

    // Where the tool is drawn in the strip at its edge, along that edge.
    private static double PlaceInStrip(DockMotionScene scene, ColoredTool tool)
    {
        ToolPinItemControl item = ItemOf(scene, tool);
        Point at = item.TranslatePoint(default, scene.Dock)!.Value;
        Vector3D offset = ElementComposition.GetElementVisual(item)!.Translation;
        return item.Orientation == Orientation.Vertical ? at.Y + offset.Y : at.X + offset.X;
    }

    // How long the tools at an edge are together.
    private static double LengthOf(DockMotionScene scene, string edge)
    {
        Size size = scene
            .Dock.GetVisualDescendants()
            .OfType<ToolPinnedControl>()
            .Single()
            .GetVisualDescendants()
            .OfType<ToolTabsPanel>()
            .Single()
            .DesiredSize;
        return edge == "Bottom" ? size.Width : size.Height;
    }

    // How far the tool that is out still has to go.
    private static double WayOf(DockMotionScene scene)
    {
        Control grid = scene.Dock.GetVisualDescendants().OfType<PinnedDockSlide>().Single().Child!;
        Vector3D offset = ElementComposition.GetElementVisual(grid)!.Translation;
        return Math.Abs(offset.X) + Math.Abs(offset.Y);
    }

    private static List<T> EachFrame<T>(DockMotionScene scene, Func<T> read)
    {
        List<T> values = [];
        for (TimeSpan at = TimeSpan.Zero; at < Settled; at += FrameClock.Frame)
        {
            scene.Clock.NextFrame();
            Assert.That(scene.FindFault(), Is.Null);
            values.Add(read());
        }

        return values;
    }
}
