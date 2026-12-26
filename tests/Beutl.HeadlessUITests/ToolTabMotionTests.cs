using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Testing.Headless;
using Beutl.Views.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Core;
using static Beutl.HeadlessUITests.DockMotionScene;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class ToolTabMotionTests
{
    [AvaloniaTest]
    public void A_tab_opens_a_gap_for_itself_and_closes_it_as_it_goes()
    {
        using var scene = new DockMotionScene();
        IDockable first = scene.Center.VisibleDockables![0];
        IDockable last = scene.Center.VisibleDockables[1];
        double start = scene.DrawnX(scene.TabOf(last));

        ColoredTool added = scene.Open(scene.Center, index: 1);
        List<double> opening = EachFrame(scene, () => scene.DrawnX(scene.TabOf(last)));
        double end = opening[^1];
        Assert.Multiple(() =>
        {
            Assert.That(opening[0], Is.EqualTo(start).Within(1), "The next tab starts where it was.");
            Assert.That(opening, Is.Ordered.Ascending);
            Assert.That(opening.Distinct().Count(), Is.GreaterThan(6), string.Join(' ', opening));
            Assert.That(end, Is.EqualTo(start + scene.TabOf(added).Bounds.Width).Within(1));
        });

        scene.Factory.CloseDockable(added);
        List<double> closing = EachFrame(scene, () => scene.DrawnX(scene.TabOf(last)));
        Assert.Multiple(() =>
        {
            Assert.That(closing[0], Is.EqualTo(end).Within(1));
            Assert.That(closing, Is.Ordered.Descending);
            Assert.That(closing[^1], Is.EqualTo(start).Within(0.01));
            Assert.That(scene.DrawnX(scene.TabOf(first)), Is.EqualTo(scene.PlaceOf(scene.Center).X).Within(1));
        });
    }

    [AvaloniaTest]
    public void The_line_slides_to_the_tab_that_is_selected_and_what_it_shows_is_there_at_once()
    {
        using var scene = new DockMotionScene();
        var next = (ColoredTool)scene.Center.VisibleDockables![1];
        Border line = LineOf(scene, scene.Center);
        double start = line.Bounds.X;

        scene.Factory.SetActiveDockable(next);
        bool isShown = false;
        List<double> places = EachFrame(scene, () =>
        {
            double at = line.Bounds.X;
            isShown |= scene.PixelAt(scene.PlaceOf(scene.Center).Center) == (next.Color.R, next.Color.G, next.Color.B);
            Assert.That(isShown, Is.True, "The tool waits for the line.");
            return at;
        });

        ToolTabStripItem tab = scene.TabOf(next);
        Assert.Multiple(() =>
        {
            Assert.That(places[0], Is.EqualTo(start).Within(1));
            Assert.That(places, Is.Ordered.Ascending);
            Assert.That(places.Distinct().Count(), Is.GreaterThan(6));
            Assert.That(line.Bounds.X, Is.EqualTo(tab.Bounds.X).Within(0.01));
            Assert.That(line.Bounds.Width, Is.EqualTo(tab.Bounds.Width).Within(0.01));
        });
    }

    [AvaloniaTest]
    public void A_dragged_tab_settles_from_where_it_is_let_go_and_the_others_make_way()
    {
        using var scene = new DockMotionScene();
        IDockable dragged = scene.Center.VisibleDockables![0];
        IDockable other = scene.Center.VisibleDockables[1];
        double origin = scene.PlaceOf(scene.Center).X;
        double width = scene.TabOf(dragged).Bounds.Width;
        Point at = HeadlessTestHelpers.Center(scene.TabOf(dragged), scene.Window);
        var past = new Vector(width * 0.8, 0);

        scene.Window.MouseMove(at);
        scene.Window.MouseDown(at, MouseButton.Left);
        scene.Window.MouseMove(at + new Vector(10, 0), RawInputModifiers.LeftMouseButton);
        scene.Window.MouseMove(at + past, RawInputModifiers.LeftMouseButton);
        List<double> making = EachFrame(scene, () => DrawnWithDrag(scene, other));
        double letGo = DrawnWithDrag(scene, dragged);
        Assert.Multiple(() =>
        {
            Assert.That(letGo, Is.EqualTo(origin + past.X).Within(2), "The tab stays at the pointer.");
            Assert.That(
                making[0],
                Is.EqualTo(origin + width).Within(width * FirstStep),
                "The other tab starts where it was."
            );
            Assert.That(making, Is.Ordered.Descending);
            Assert.That(making[^1], Is.EqualTo(origin).Within(1));
        });

        scene.Window.MouseUp(at + past, MouseButton.Left);
        List<double> settling = EachFrame(scene, () => DrawnWithDrag(scene, dragged));
        Assert.Multiple(() =>
        {
            Assert.That(scene.Center.VisibleDockables, Is.EqualTo(new[] { other, dragged }));
            Assert.That(settling[0], Is.EqualTo(letGo).Within(2), "The tab jumped as it was let go.");
            Assert.That(settling, Is.Ordered.Ascending);
            Assert.That(settling[^1], Is.EqualTo(origin + scene.TabOf(other).Bounds.Width).Within(1));
            Assert.That(DrawnWithDrag(scene, other), Is.EqualTo(origin).Within(0.01));
            Assert.That(scene.TabOf(dragged).Classes, Does.Not.Contain("settling"));
        });
    }

    // Dock hides it there until it is dropped.
    [AvaloniaTest]
    public void A_tab_that_is_dragged_to_another_pane_fades_as_its_gap_closes()
    {
        using var scene = new DockMotionScene();
        // Wide enough to be seen in some frames of the few that it takes to go.
        ((ColoredTool)scene.Center.VisibleDockables![0]).Title = "A tool with a long name";
        scene.Clock.Advance(Settled);
        ToolTabStripItem dragged = scene.TabOf(scene.Center.VisibleDockables[0]);
        IDockable next = scene.Center.VisibleDockables[1];
        Point at = HeadlessTestHelpers.Center(dragged, scene.Window);
        Rect place = scene.PlaceOf(dragged);

        scene.Window.MouseMove(at);
        scene.Window.MouseDown(at, MouseButton.Left);
        scene.Window.MouseMove(at + new Vector(0, 40), RawInputModifiers.LeftMouseButton);
        scene.Window.MouseMove(scene.PlaceOf(scene.Right).Center, RawInputModifiers.LeftMouseButton);
        Assert.That(dragged.IsVisible, Is.False);
        List<(double Gap, int Brightest)> frames = [];
        EachFrame(scene, () =>
        {
            double gap = scene.DrawnX(scene.TabOf(next)) - place.X;
            if (gap > place.Width / 3)
            {
                byte[] pixels = scene.PixelsIn(new Rect(place.X, place.Y + 4, Math.Floor(gap) - 1, place.Height - 10));
                frames.Add((gap, pixels.Where((_, index) => index % 4 == 1).Max()));
            }

            return gap;
        });
        scene.Window.MouseUp(scene.PlaceOf(scene.Right).Center, MouseButton.Left);

        string seen = string.Join(", ", frames);
        Assert.Multiple(() =>
        {
            Assert.That(frames, Has.Count.GreaterThan(2), seen);
            Assert.That(
                frames.Select(frame => frame.Brightest),
                Is.All.GreaterThan(30),
                $"Its title is not there: {seen}"
            );
            Assert.That(frames.Select(frame => frame.Brightest), Is.Ordered.Descending, seen);
        });
    }

    // It has no width yet as the strip is scrolled to it.
    [AvaloniaTest]
    public void A_tab_that_opens_in_a_full_strip_ends_in_sight()
    {
        using var scene = new DockMotionScene();
        for (int i = 0; i < 8; i++)
        {
            ToolTabStripItem tab = scene.TabOf(scene.Open(scene.Left));
            scene.Clock.Advance(Settled);
            Rect pane = scene.PlaceOf(scene.Left);
            Rect place = scene.PlaceOf(tab);
            Assert.That(
                (place.Left, place.Right),
                Is.EqualTo((Math.Max(place.Left, pane.Left), Math.Min(place.Right, pane.Right))),
                $"tab {i} at {place}"
            );
        }
    }

    [AvaloniaTest]
    public void Where_motion_is_reduced_the_tabs_and_the_line_are_in_place_at_once_and_a_new_tab_fades_in()
    {
        using var scene = new DockMotionScene(reduceMotion: true);
        IDockable last = scene.Center.VisibleDockables![1];
        double start = scene.DrawnX(scene.TabOf(last));

        ColoredTool added = scene.Open(scene.Center, index: 1);
        scene.Clock.NextFrame();
        Assert.Multiple(() =>
        {
            Assert.That(
                scene.DrawnX(scene.TabOf(last)),
                Is.EqualTo(start + scene.TabOf(added).Bounds.Width).Within(0.01)
            );
            Assert.That(LineOf(scene, scene.Center).Bounds.X, Is.EqualTo(scene.TabOf(added).Bounds.X).Within(0.01));
        });

        List<double> opacities = EachFrame(scene, () =>
        {
            Assert.That(scene.TabOf(last).Opacity, Is.EqualTo(1));
            return scene.TabOf(added).Opacity;
        });
        Assert.Multiple(() =>
        {
            Assert.That(opacities[0], Is.LessThan(0.7));
            Assert.That(opacities, Is.Ordered.Ascending);
            Assert.That(opacities[^1], Is.EqualTo(1));
        });

        scene.Factory.CloseDockable(added);
        scene.Clock.NextFrame();
        Assert.That(scene.DrawnX(scene.TabOf(last)), Is.EqualTo(start).Within(0.01));
    }

    // As the change is laid out and in each frame after that.
    private static List<double> EachFrame(DockMotionScene scene, Func<double> read)
    {
        LayOut(scene.Window);
        List<double> values = [read()];
        for (TimeSpan at = TimeSpan.Zero; at < Settled; at += FrameClock.Frame)
        {
            scene.Clock.NextFrame();
            values.Add(read());
        }

        return values;
    }

    // TranslatePoint has the render transform that Dock gives a tab in a drag.
    private static double DrawnWithDrag(DockMotionScene scene, IDockable tool) => scene.DrawnX(scene.TabOf(tool));

    private static Border LineOf(DockMotionScene scene, IDockable dock) =>
        scene
            .PaneOf(dock)
            .GetVisualDescendants()
            .OfType<ToolTabsPanel>()
            .Single()
            .GetVisualChildren()
            .OfType<Border>()
            .Single(border => border.Classes.Contains("toolTabUnderline"));
}
