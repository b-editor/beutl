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

        MoveTo(scene, "PART_CenterSelector");
        List<(Rect Place, double Opacity)> appearing = EachFrame(scene);
        Assert.Multiple(() =>
        {
            Assert.That(appearing.Select(frame => frame.Opacity), Is.Ordered.Ascending);
            Assert.That(appearing.Select(frame => frame.Opacity).Distinct().Count(), Is.GreaterThan(3));
            Assert.That(appearing[^1].Opacity, Is.EqualTo(1));
            Assert.That(appearing.Select(frame => frame.Place).Distinct(), Is.EqualTo(new[] { new Rect(pane.Size) }), "It appears in place.");
        });

        MoveTo(scene, "PART_RightSelector");
        List<(Rect Place, double Opacity)> gliding = EachFrame(scene);
        var half = new Rect(pane.Width / 2, 0, pane.Width / 2, pane.Height);
        Assert.Multiple(() =>
        {
            Assert.That(gliding.Select(frame => frame.Opacity), Is.All.EqualTo(1));
            Assert.That(gliding.Select(frame => frame.Place.X), Is.Ordered.Ascending);
            Assert.That(gliding.Select(frame => frame.Place.Right), Is.All.EqualTo(pane.Width));
            Assert.That(gliding.Select(frame => frame.Place.X).Distinct().Count(), reduceMotion ? Is.EqualTo(1) : Is.GreaterThan(6));
            Assert.That(gliding[^1].Place, Is.EqualTo(half));
        });
    }

    // The marks of the zones are a few pixels apart.
    [AvaloniaTest]
    public void The_highlight_stays_as_the_pointer_crosses_the_gap_to_the_next_zone_and_goes_when_it_rests_there()
    {
        using var scene = new DockMotionScene();
        Drag(scene, scene.Left.VisibleDockables![1], scene.Center);
        Point center = MoveTo(scene, "PART_CenterSelector");
        scene.Clock.Advance(Settled);
        Point right = CenterOf(scene, "PART_RightSelector");
        Point gap = center + ((right - center) / 2);

        scene.Window.MouseMove(gap, RawInputModifiers.LeftMouseButton);
        List<(Rect Place, double Opacity)> crossing = EachFrame(scene, FrameClock.Frame * 2);
        MoveTo(scene, "PART_RightSelector");
        crossing.AddRange(EachFrame(scene));
        Assert.That(crossing.Select(frame => frame.Opacity), Is.All.EqualTo(1));

        scene.Window.MouseMove(gap, RawInputModifiers.LeftMouseButton);
        List<(Rect Place, double Opacity)> resting = EachFrame(scene);
        Assert.Multiple(() =>
        {
            Assert.That(resting.Select(frame => frame.Opacity), Is.Ordered.Descending);
            Assert.That(resting.Select(frame => frame.Opacity).Distinct().Count(), Is.GreaterThan(3));
            Assert.That(resting[^1].Opacity, Is.Zero);
        });
    }

    [AvaloniaTest]
    public void The_highlight_fades_out_where_the_tab_is_dropped_and_leaves_nothing_behind()
    {
        using var scene = new DockMotionScene();
        IDockable tool = scene.Left.VisibleDockables![1];
        Drag(scene, tool, scene.Center);
        Point zone = MoveTo(scene, "PART_RightSelector");
        scene.Clock.Advance(Settled);
        OverlayLayer layer = OverlayLayer.GetOverlayLayer(scene.Window)!;
        int before = layer.Children.Count;

        scene.Window.MouseUp(zone, MouseButton.Left);
        List<double> opacities = [];
        for (TimeSpan at = TimeSpan.Zero; at < Settled; at += FrameClock.Frame)
        {
            scene.Clock.NextFrame();
            if (layer.Children.Count > before) opacities.Add(layer.Children[^1].Opacity);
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
        scene.Window.MouseMove(HeadlessTestHelpers.Center(scene.PaneOf(target), scene.Window), RawInputModifiers.LeftMouseButton);
        scene.Clock.NextFrame();
    }

    private static Point MoveTo(DockMotionScene scene, string selector)
    {
        Point at = CenterOf(scene, selector);
        scene.Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
        return at;
    }

    private static Point CenterOf(DockMotionScene scene, string selector)
        => HeadlessTestHelpers.Center(
            Target(scene).GetVisualDescendants().OfType<Control>().Single(control => control.Name == selector), scene.Window);

    private static List<(Rect Place, double Opacity)> EachFrame(DockMotionScene scene, TimeSpan? time = null)
    {
        DropHighlight highlight = Target(scene).GetVisualDescendants().OfType<DropHighlight>().Single();
        List<(Rect, double)> frames = [];
        for (TimeSpan at = TimeSpan.Zero; at < (time ?? Settled); at += FrameClock.Frame)
        {
            scene.Clock.NextFrame();
            frames.Add((highlight.Child!.Bounds, highlight.Opacity));
        }

        return frames;
    }

    private static DockTarget Target(DockMotionScene scene)
        => scene.Window.GetVisualDescendants().OfType<DockTarget>().Single(target => target.IsEffectivelyVisible);
}
