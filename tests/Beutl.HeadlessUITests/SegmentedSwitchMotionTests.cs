using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The fill behind the choice that is taken in a segmented switch, and the line under a tab inside a tool tab (SlidingFillPanel).
[TestFixture]
public sealed class SegmentedSwitchMotionTests
{
    [AvaloniaTest]
    public void The_fill_slides_to_the_choice_that_is_taken_and_takes_its_width()
    {
        using var scene = new Scene(selected: 0);
        Rect first = scene.PlaceOf(0);
        Rect last = scene.PlaceOf(2);
        Assert.That(scene.Fill, Is.EqualTo(first));

        scene.Switch.SelectedIndex = 2;
        Rect[] places = scene.Watch();
        Assert.Multiple(() =>
        {
            string all = string.Join('\n', places);
            Assert.That(last.Width, Is.Not.EqualTo(first.Width).Within(5));
            Assert.That(places.Select(place => place.Left), Is.Ordered.Ascending, all);
            Assert.That(places.Select(place => place.Right), Is.Ordered.Ascending, all);
            Assert.That(places[1].Left, Is.LessThan((first.Left + last.Left) / 2), "It jumped off.");
            Assert.That(places.Distinct().Count(), Is.GreaterThan(6), all);
            Assert.That(places[^1], Is.EqualTo(last));
        });
    }

    [AvaloniaTest]
    public void Another_choice_on_the_way_takes_the_fill_from_where_it_is()
    {
        using var scene = new Scene(selected: 0);
        Rect first = scene.PlaceOf(0);
        double way = scene.PlaceOf(2).Left - first.Left;
        scene.Switch.SelectedIndex = 2;
        // The slide can begin with the first frame or with the one after it.
        for (int frame = 0; frame < 30 && scene.Fill.Left - first.Left < way * 0.2; frame++)
            scene.Clock.NextFrame();
        Assert.That(scene.Fill.Left - first.Left, Is.InRange(way * 0.2, way * 0.8));

        scene.Switch.SelectedIndex = 0;
        Rect[] places = scene.Watch();
        Assert.Multiple(() =>
        {
            double[] steps = [.. places.Zip(places.Skip(1), (last, next) => Math.Abs(next.Left - last.Left))];
            Assert.That(steps, Is.All.LessThan(way * 0.3), string.Join('\n', places));
            Assert.That(places[^1], Is.EqualTo(first));
        });
    }

    [AvaloniaTest]
    public void The_first_choice_has_the_fill_at_once_and_no_choice_has_none()
    {
        using var scene = new Scene(selected: -1);
        Assert.That(scene.Fill.Width, Is.Zero);

        scene.Switch.SelectedIndex = 1;
        scene.Clock.NextFrame();
        Assert.That(scene.Fill, Is.EqualTo(scene.PlaceOf(1)));

        scene.Switch.SelectedIndex = -1;
        scene.Clock.NextFrame();
        Assert.That(scene.Fill.Width, Is.Zero);
    }

    [AvaloniaTest]
    public void With_reduced_motion_the_fill_is_at_the_next_choice_at_once()
    {
        using var scene = new Scene(selected: 0, reduceMotion: true);

        scene.Switch.SelectedIndex = 2;
        scene.Clock.NextFrame();
        Assert.That(scene.Fill, Is.EqualTo(scene.PlaceOf(2)));
    }

    // The switch itself stays as wide as it is.
    [AvaloniaTest]
    public void The_fill_stays_with_its_choice_as_the_choices_share_out_their_width_anew()
    {
        using var scene = new Scene(selected: 1);
        Rect before = scene.PlaceOf(1);

        ((TabStripItem)scene.Switch.Items[0]!).Content = "Nothing at all";
        scene.Clock.NextFrame();
        Assert.Multiple(() =>
        {
            Assert.That(scene.PlaceOf(1).Left, Is.GreaterThan(before.Left + 5));
            Assert.That(scene.Fill, Is.EqualTo(scene.PlaceOf(1)));
        });
    }

    [AvaloniaTest]
    public void The_line_under_a_tab_is_as_wide_as_its_name_and_slides_to_the_next([Values] bool isCompact)
    {
        var tabs = new TabStrip { Classes = { "toolTabNavigation" }, Height = 32, HorizontalAlignment = HorizontalAlignment.Left };
        tabs.Classes.Set("compact", isCompact);
        foreach (string name in (string[])["Elements", "Audio", "Transitions"])
            tabs.Items.Add(new TabStripItem { Content = name });
        tabs.SelectedIndex = 0;
        var window = new Window { Content = tabs, Width = 400, Height = 100 };
        window.Show();
        HeadlessTestHelpers.Render(2);
        using var clock = new FrameClock(window);
        Border line = tabs.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "SelectionLine");
        try
        {
            Assert.That(Line(), Is.EqualTo(NameOf(0)));

            tabs.SelectedIndex = 2;
            List<(double Left, double Right)> places = [];
            for (TimeSpan at = TimeSpan.Zero; at < TimeSpan.FromMilliseconds(500); at += FrameClock.Frame)
            {
                clock.NextFrame();
                places.Add(Line());
            }

            Assert.Multiple(() =>
            {
                Assert.That(places.Select(place => place.Left), Is.Ordered.Ascending);
                Assert.That(places.Distinct().Count(), Is.GreaterThan(6), string.Join('\n', places));
                Assert.That(places[^1], Is.EqualTo(NameOf(2)));
            });
        }
        finally
        {
            window.Close();
        }

        (double Left, double Right) Line() => Edges(line);

        (double Left, double Right) NameOf(int tab)
            => Edges(tabs.ContainerFromIndex(tab)!.GetVisualDescendants().OfType<TextBlock>().Single());

        (double Left, double Right) Edges(Control part)
        {
            double left = part.TranslatePoint(default, tabs)!.Value.X;
            return (Math.Round(left, 2), Math.Round(left + part.Bounds.Width, 2));
        }
    }

    private sealed class Scene : IDisposable
    {
        private readonly Window _window;
        private readonly Border _fill;

        public Scene(int selected, bool reduceMotion = false)
        {
            Switch = new OptionalTabStrip
            {
                [!StyledElement.ThemeProperty] = new DynamicResourceExtension("SegmentedTabStrip"),
                ItemsPanel = new FuncTemplate<Panel?>(() => new SegmentsPanel()),
                Height = 32,
            };
            foreach (string name in (string[])["None", "Solid", "Gradient with a name"])
                Switch.Items.Add(new TabStripItem { Content = name });
            Switch.SelectedIndex = selected;

            var configuration = new GlobalConfiguration();
            configuration.ViewConfig.ReduceMotion.Value = reduceMotion;
            _window = new Window { Content = Switch, Width = 400, Height = 100 };
            ControlConfiguration.SetConfiguration(_window, configuration);
            _window.Show();
            HeadlessTestHelpers.Render(2);
            Clock = new FrameClock(_window);
            _fill = Switch.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "SelectionFill");
        }

        public TabStrip Switch { get; }

        public FrameClock Clock { get; }

        // Where the fill is drawn.
        public Rect Fill => InSwitch(_fill);

        // Where the fill belongs for a choice.
        public Rect PlaceOf(int choice) => InSwitch(Switch.ContainerFromIndex(choice)!).Deflate(2);

        // Where the fill is now and in each frame until it has arrived.
        public Rect[] Watch()
        {
            List<Rect> places = [Fill];
            for (TimeSpan at = TimeSpan.Zero; at < TimeSpan.FromMilliseconds(500); at += FrameClock.Frame)
            {
                Clock.NextFrame();
                places.Add(Fill);
            }

            return [.. places];
        }

        public void Dispose()
        {
            Clock.Dispose();
            _window.Close();
        }

        private Rect InSwitch(Control part) => new(part.TranslatePoint(default, Switch)!.Value, part.Bounds.Size);
    }
}
