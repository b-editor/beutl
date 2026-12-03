using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class RevealStackPanelTests
{
    private const double Spacing = 8;
    private static readonly TimeSpan s_settled = TimeSpan.FromMilliseconds(500);

    // Three rows of 40 in a stack above a footer.
    private sealed class Scene : IDisposable
    {
        public Scene()
        {
            Rows = [.. Enumerable.Range(0, 3).Select(_ => new Border { Height = 40 })];
            Stack = new RevealStackPanel { Spacing = Spacing };
            Stack.Children.AddRange(Rows);
            Footer = new Border { Height = 20 };
            Window = new Window { Content = new StackPanel { Children = { Stack, Footer } }, Width = 100, Height = 400 };
            Window.Show();
            HeadlessTestHelpers.Render(2);
            Clock = new FrameClock(Window);
        }

        public Border[] Rows { get; }

        public RevealStackPanel Stack { get; }

        public Border Footer { get; }

        public Window Window { get; }

        public FrameClock Clock { get; }

        public void Dispose()
        {
            Clock.Dispose();
            Window.Close();
        }
    }

    private static Border[] Borders(Panel panel) => [.. panel.Children.Cast<Border>()];

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void A_row_takes_its_room_and_its_spacing_along_both_ways(int index)
    {
        using var scene = new Scene();
        Border row = scene.Rows[index];
        Assert.That(scene.Stack.Bounds.Height, Is.EqualTo(136));

        foreach (bool shown in new[] { false, true })
        {
            RevealStackPanel.SetIsShown(row, shown);
            Assert.That(row.IsVisible, Is.True, "A row stays until its room has closed.");
            List<double> heights = [scene.Stack.Bounds.Height];
            for (TimeSpan at = TimeSpan.Zero; at < s_settled; at += FrameClock.Frame)
            {
                scene.Clock.NextFrame();
                double room = scene.Stack.Bounds.Height - 88;
                heights.Add(scene.Stack.Bounds.Height);
                Assert.Multiple(() =>
                {
                    Assert.That(scene.Footer.Bounds.Y, Is.EqualTo(scene.Stack.Bounds.Height), "What is below the stack trails behind.");
                    if (index < 2)
                        Assert.That(scene.Rows[index + 1].Bounds.Y, Is.EqualTo((index * 48) + room), "The next row trails behind.");
                    // Its bottom stays at that of its room, and nothing of it shows over the row above.
                    if (row.IsVisible && room < 48)
                    {
                        Assert.That(row.Bounds.Bottom, Is.EqualTo((index * 48) + room - Spacing).Within(0.01));
                        Assert.That(row.Bounds.Y + row.Clip!.Bounds.Y, Is.EqualTo(index * 48).Within(0.01));
                    }
                });
            }

            Assert.Multiple(() =>
            {
                Assert.That(heights, shown ? Is.Ordered.Ascending : Is.Ordered.Descending);
                Assert.That(heights.Distinct().Count(), Is.GreaterThan(6), string.Join(' ', heights));
                Assert.That(heights[^1], Is.EqualTo(shown ? 136 : 88));
                Assert.That(row.IsVisible, Is.EqualTo(shown));
                Assert.That(row.Clip, Is.Null);
            });
        }
    }

    [AvaloniaTest]
    public void One_row_that_takes_the_place_of_another_leaves_the_rest_where_it_is()
    {
        using var scene = new Scene();
        RevealStackPanel.SetIsShown(scene.Rows[0], false);
        scene.Clock.Advance(s_settled);

        RevealStackPanel.SetIsShown(scene.Rows[0], true);
        RevealStackPanel.SetIsShown(scene.Rows[1], false);
        for (TimeSpan at = TimeSpan.Zero; at < s_settled; at += FrameClock.Frame)
        {
            scene.Clock.NextFrame();
            Assert.That(scene.Rows[2].Bounds.Y, Is.EqualTo(48).Within(0.01), $"after {at}");
        }
    }

    [AvaloniaTest]
    public void A_row_turned_back_on_its_way_goes_on_from_where_it_is()
    {
        using var scene = new Scene();
        RevealStackPanel.SetIsShown(scene.Rows[1], false);
        scene.Clock.Advance(FrameClock.Frame * 4);
        double height = scene.Stack.Bounds.Height;
        Assert.That(height, Is.InRange(95, 130));

        RevealStackPanel.SetIsShown(scene.Rows[1], true);
        for (TimeSpan at = TimeSpan.Zero; at < s_settled; at += FrameClock.Frame)
        {
            scene.Clock.NextFrame();
            Assert.That(scene.Stack.Bounds.Height, Is.EqualTo(height).Within(12), "It jumped as it turned back.");
            height = scene.Stack.Bounds.Height;
        }

        Assert.That((height, scene.Rows[1].IsVisible), Is.EqualTo((136d, true)));
    }

    [AvaloniaTest]
    public void What_is_hidden_from_the_start_or_out_of_sight_takes_no_time()
    {
        var row = new Border { Height = 40 };
        RevealStackPanel.SetIsShown(row, false);
        Assert.That(row.IsVisible, Is.False, "It hides before it has a parent too.");
        var stack = new RevealStackPanel { Spacing = Spacing, Children = { new Border { Height = 40 }, row } };
        var window = new Window { Content = new StackPanel { Children = { stack } }, Width = 100, Height = 200 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            Assert.That(stack.Bounds.Height, Is.EqualTo(40));

            stack.IsVisible = false;
            HeadlessTestHelpers.Render();
            RevealStackPanel.SetIsShown(row, true);
            using var clock = new FrameClock(window);
            stack.IsVisible = true;
            clock.NextFrame();
            Assert.That(stack.Bounds.Height, Is.EqualTo(88));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_stack_taken_out_of_its_window_on_the_way_is_at_the_end()
    {
        using var scene = new Scene();
        RevealStackPanel.SetIsShown(scene.Rows[1], false);
        scene.Clock.Advance(FrameClock.Frame * 4);
        scene.Window.Content = null;
        Assert.That(scene.Rows[1].IsVisible, Is.False);
    }

    // As in a list whose items come and go by themselves.
    [AvaloniaTest]
    public void An_item_added_alone_opens_its_room_and_one_removed_alone_closes_it()
    {
        var items = new ObservableCollection<int> { 1, 2, 3 };
        var list = new ItemsControl
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => new RevealStackPanel()),
            ItemTemplate = new FuncDataTemplate<int>((_, _) => new Border { Height = 40, Background = Brushes.Red }),
        };
        var window = new Window { Content = new StackPanel { Children = { list } }, Width = 100, Height = 400 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            using var clock = new FrameClock(window);
            double Last() => list.ContainerFromIndex(items.Count - 1)!.Bounds.Y;
            Assert.That(list.Bounds.Height, Is.EqualTo(120));

            items.Insert(1, 4);
            clock.Advance(FrameClock.Frame * 4);
            Assert.That(list.Bounds.Height, Is.InRange(125, 155));
            Assert.That(Last(), Is.EqualTo(list.Bounds.Height - 40));
            clock.Advance(s_settled);
            Assert.That(list.Bounds.Height, Is.EqualTo(160));

            items.RemoveAt(0);
            clock.Advance(FrameClock.Frame * 4);
            Assert.That(list.Bounds.Height, Is.InRange(125, 155));
            Assert.That(Last(), Is.EqualTo(list.Bounds.Height - 40));
            clock.Advance(s_settled);
            Assert.That(list.Bounds.Height, Is.EqualTo(120));

            // Replaced as a whole, the items are there at once.
            items.Clear();
            for (int i = 0; i < 5; i++) items.Add(i);
            clock.NextFrame();
            Assert.That(list.Bounds.Height, Is.EqualTo(200));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void It_lays_out_like_a_stack_panel_while_nothing_moves()
    {
        Border[] Rows() => [new() { Height = 10, Margin = new Thickness(3, 5) }, new() { Height = 20, IsVisible = false }, new() { Height = 30, Width = 40 }];
        var plain = new StackPanel { Spacing = 6 };
        var reveal = new RevealStackPanel { Spacing = 6 };
        plain.Children.AddRange(Rows());
        reveal.Children.AddRange(Rows());
        foreach (StackPanel panel in new[] { plain, reveal })
        {
            panel.Measure(new Size(100, 100));
            panel.Arrange(new Rect(0, 0, 100, 200));
        }

        Assert.Multiple(() =>
        {
            Assert.That(reveal.DesiredSize, Is.EqualTo(plain.DesiredSize));
            Assert.That(Borders(reveal).Select(row => row.Bounds), Is.EqualTo(Borders(plain).Select(row => row.Bounds)));
        });
    }
}
