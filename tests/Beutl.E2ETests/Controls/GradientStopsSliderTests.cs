using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Testing.Headless;

namespace Beutl.E2ETests.Controls;

[TestFixture]
public class GradientStopsSliderTests
{
    // The middle of a stop at offset.
    private static Point PointAt(ItemsControl items, double offset)
        => new(10 + (offset * (items.Bounds.Width - 20)), items.Bounds.Height / 2);

    [AvaloniaTest]
    public void Clicking_between_two_stops_adds_a_stop_colored_between_them()
    {
        var stops = new GradientStops
        {
            new GradientStop(Colors.Black, 0.5),
            new GradientStop(Colors.White, 1.0),
        };
        var slider = new GradientStopsSlider { Stops = stops };
        var added = new List<GradientStop>();
        slider.Added += (_, e) =>
        {
            added.Add(e.Object);
            stops.Insert(e.Index, e.Object);
        };
        using var host = new ControlHost(slider, 420, 120);
        Window window = host.Window;
        ItemsControl items = slider.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "ItemsControl");
        Point click = items.TranslatePoint(PointAt(items, 0.75), window)!.Value;

        window.MouseDown(click, MouseButton.Left);
        window.MouseUp(click, MouseButton.Left);
        HeadlessTestHelpers.Settle();

        GradientStop stop = added.Single();
        Assert.That(stop.Offset, Is.EqualTo(0.75).Within(1e-6));
        // Halfway between black and white in linear light.
        Assert.That(stop.Color, Is.EqualTo(Color.FromRgb(188, 188, 188)));
        Thumb thumb = slider.GetVisualDescendants().OfType<Thumb>().Single(t => t.DataContext == stop);
        Point middle = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
        Assert.That(Point.Distance(middle, click), Is.LessThan(0.01));
    }

    // The ends of the bar are round, and a stop there has the same space around it.
    [AvaloniaTest]
    public void The_first_and_the_last_stop_fit_into_the_round_ends_of_the_bar()
    {
        var slider = new GradientStopsSlider { Stops = [new GradientStop(Colors.Black, 0), new GradientStop(Colors.White, 1)] };
        using var host = new ControlHost(slider, 420, 120);

        Rectangle bar = slider.GetVisualDescendants().OfType<Rectangle>().Single(r => r.Name == "BackgroundElement");
        Rect[] stops =
        [
            .. slider.GetVisualDescendants().OfType<Thumb>()
                .Select(t => new Rect(t.TranslatePoint(default, bar)!.Value, t.Bounds.Size))
                .OrderBy(r => r.X)
        ];

        Assert.Multiple(() =>
        {
            Assert.That(bar.RadiusX, Is.EqualTo(bar.Bounds.Height / 2));
            Assert.That(stops[0], Is.EqualTo(new Rect(2, 2, 20, 20)));
            Assert.That(stops[1], Is.EqualTo(new Rect(bar.Bounds.Width - 22, 2, 20, 20)));
        });
    }

    [AvaloniaTest]
    public void Clicking_the_bar_adds_a_stop_of_the_color_the_bar_shows_there()
    {
        var stops = new GradientStops
        {
            new GradientStop(Colors.Black, 0.5),
            new GradientStop(Colors.White, 1.0),
        };
        var slider = new GradientStopsSlider
        {
            Stops = stops,
            BackgroundStops =
            [
                new GradientStop(Colors.Black, 0.5),
                new GradientStop(Color.FromRgb(99, 99, 99), 0.75),
                new GradientStop(Colors.White, 1.0),
            ],
        };
        var added = new List<GradientStop>();
        slider.Added += (_, e) =>
        {
            added.Add(e.Object);
            stops.Insert(e.Index, e.Object);
        };
        using var host = new ControlHost(slider, 420, 120);
        Window window = host.Window;
        ItemsControl items = slider.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "ItemsControl");
        Point click = items.TranslatePoint(PointAt(items, 0.75), window)!.Value;

        window.MouseDown(click, MouseButton.Left);
        window.MouseUp(click, MouseButton.Left);
        HeadlessTestHelpers.Settle();

        Assert.That(added.Single().Color, Is.EqualTo(Color.FromRgb(99, 99, 99)));
        Assert.That(stops.IndexOf(added.Single()), Is.EqualTo(1));
    }

    // An element that cannot be edited refuses the stop. Neither a click past the last stop nor one between two stops
    // moves the selection then.
    [AvaloniaTest]
    [TestCase(0.4)]
    [TestCase(0.9)]
    public void A_stop_the_host_refuses_leaves_the_selection_where_it_was(double offset)
    {
        var stops = new GradientStops
        {
            new GradientStop(Colors.Black, 0.2),
            new GradientStop(Colors.White, 0.6),
        };
        var slider = new GradientStopsSlider { Stops = stops, SelectedStop = stops[0] };
        int refused = 0;
        slider.Added += (_, _) => refused++;
        using var host = new ControlHost(slider, 420, 120);
        Window window = host.Window;
        ItemsControl items = slider.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "ItemsControl");
        Point click = items.TranslatePoint(PointAt(items, offset), window)!.Value;

        window.MouseDown(click, MouseButton.Left);
        window.MouseUp(click, MouseButton.Left);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(refused, Is.EqualTo(1));
            Assert.That(stops, Has.Count.EqualTo(2));
            Assert.That(slider.SelectedStop, Is.SameAs(stops[0]));
        });
    }

    // A click there lands on the stops' thumbs, so the color is resolved directly.
    [AvaloniaTest]
    public void A_stop_added_where_two_stops_overlap_takes_the_earlier_stops_color()
    {
        var stops = new GradientStops
        {
            new GradientStop(Colors.Red, 0.5),
            new GradientStop(Colors.Blue, 0.5),
        };
        MethodInfo resolve = typeof(GradientStopsSlider).GetMethod(
            "ResolveInsertedStop", BindingFlags.NonPublic | BindingFlags.Static)!;

        var (color, index) = ((Color, int))resolve.Invoke(null, [stops, 0.5])!;

        Assert.Multiple(() =>
        {
            Assert.That(color, Is.EqualTo(Colors.Red));
            Assert.That(index, Is.EqualTo(1));
        });
    }
}
