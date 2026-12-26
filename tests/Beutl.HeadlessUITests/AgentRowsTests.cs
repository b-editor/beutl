using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentRowsTests
{
    // In the last two, a row comes in between others that have a frame left to go, and one that moves has content that changes.
    private static IEnumerable<int> Seeds => [.. Enumerable.Range(1, 40), 374, 808];

    private sealed class Item(double height, int frame)
    {
        public double Height => View.Height;

        // The frame that it came in, and the last one that it did or went over to the other list.
        public int Came { get; } = frame;

        public int Moved { get; set; } = frame;

        public Border View { get; } = new() { Height = height };
    }

    // Two lists of one timeline, as the rows of a turn and those below it are, change at random while their rows still move: rows
    // come, go, take the place of others and go over from one list to the other.
    //
    // All heights follow the same spring, however the rows are put together on the way. What the lists still have to grow or
    // shrink by is therefore what is left of each change after the time since it, and anything else is a jump. What changes in a
    // row that is there, as the rows of a turn do, moves by itself: the list goes along at once.
    [AvaloniaTest]
    public void However_lists_change_their_rows_glide_and_end_up_in_order([ValueSource(nameof(Seeds))] int seed)
    {
        var random = new Random(seed);
        int frame = 0;
        // Space between rows comes and goes at once with the first row of a list.
        double spacing = seed % 2 * 6;
        ObservableCollection<object>[] lists =
        [
            [],
            [],
        ];
        foreach (ObservableCollection<object> list in lists)
        {
            for (int i = 0; i < 4; i++)
                list.Add(NewItem());
        }

        AgentRows[] rows = [.. lists.Select(list => new AgentRows { ItemsSource = list, Spacing = spacing })];
        var stack = new StackPanel();
        stack.Children.AddRange(rows);
        // A row that goes over is found through the timeline.
        var timeline = new AgentTimelineView { Content = stack };
        timeline.DataTemplates.Insert(0, new FuncDataTemplate<Item>((item, _) => item.View));
        var window = new Window
        {
            Content = timeline,
            Width = 200,
            Height = 600,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            using var clock = new FrameClock(window);
            List<(int Frame, double Height)> changes = [];
            for (int update = 0; update < 60; update++)
            {
                for (int change = random.Next(1, 4); change > 0; change--)
                    changes.AddRange(Change().Select(height => (frame, height)));
                for (int frames = random.Next(1, 9); frames > 0; frames--)
                    Draw();
            }

            for (int i = 0; i < 40; i++)
                Draw();
            Assert.Multiple(() =>
            {
                for (int i = 0; i < 2; i++)
                {
                    AgentRow[] children = [.. rows[i].Children.Cast<AgentRow>()];
                    Assert.That(children.Select(row => row.DataContext), Is.EqualTo(lists[i]), $"list {i}");
                    Assert.That(
                        children.Select(row => (row.Opacity, row.IsHitTestVisible)),
                        Is.All.EqualTo((1d, true))
                    );
                    Assert.That(children.Select(row => row.Clip), Is.All.Null);
                    double top = 0;
                    foreach (AgentRow row in children)
                    {
                        Assert.That(row.Bounds.Y, Is.EqualTo(top).Within(0.01), $"list {i}");
                        top += row.Bounds.Height + spacing;
                    }

                    Assert.That(
                        rows[i].Bounds.Height,
                        Is.EqualTo(Math.Max(top - spacing, 0)).Within(0.01),
                        $"list {i}"
                    );
                }
            });

            void Draw()
            {
                clock.NextFrame();
                frame++;
                changes.RemoveAll(change => frame - change.Frame > 25);
                if (spacing > 0)
                    return;

                double height = lists.SelectMany(list => list).Cast<Item>().Sum(item => item.Height);
                // A row that joins others on their way, or goes over while it is on its own, sets off up to two frames sooner or
                // later. Each is rounded to a pixel.
                double tolerance = 1;
                foreach ((int at, double change) in changes)
                {
                    double left = Left(frame - at);
                    height -= change * left;
                    tolerance +=
                        (Math.Abs(change) * Math.Max(left - Left(frame - at + 2), Left(frame - at - 2) - left)) + 1;
                }

                Assert.That(
                    rows.Sum(list => list.Bounds.Height),
                    Is.EqualTo(height).Within(tolerance),
                    $"frame {frame}"
                );
            }
        }
        finally
        {
            window.Close();
        }

        // What is left of a change after the given number of frames. A height sets off in the third, as the first may have come
        // after a slow layout.
        static double Left(int frames)
        {
            double time = Math.Max(frames - 2, 0) * FrameClock.Frame.TotalSeconds * 30;
            return (1 + time) * Math.Exp(-time);
        }

        Item NewItem() => new(random.Next(1, 9) * 8, frame);

        // What a row goes from, which is not what it was given since the last frame.
        double Shown(Item item) => item.Came == frame ? item.Height : item.View.Bounds.Height;

        // Returns the heights that come and go.
        double[] Change()
        {
            int from = random.Next(2);
            ObservableCollection<object> list = lists[from];
            int index = random.Next(list.Count + 1);
            switch (random.Next(5))
            {
                case 0 when index < list.Count:
                    var gone = (Item)list[index];
                    list.RemoveAt(index);
                    return [-Shown(gone)];
                case 1 when index < list.Count:
                    (Item old, Item item) = ((Item)list[index], NewItem());
                    list[index] = item;
                    return [-Shown(old), item.Height];
                case 2 when index < list.Count:
                    var moved = (Item)list[index];
                    moved.Moved = frame;
                    list.RemoveAt(index);
                    ObservableCollection<object> other = lists[1 - from];
                    other.Insert(random.Next(other.Count + 1), moved);
                    return [];
                case 3 when index < list.Count && list[index] is Item changed && frame - changed.Moved > 20:
                    changed.View.Height = random.Next(1, 9) * 8;
                    return [];
                default:
                    Item added = NewItem();
                    list.Insert(index, added);
                    return [added.Height];
            }
        }
    }

    // With motion reduced (#5274), a row that comes in is at its full height at once and still fades in,
    // as UiMotion promises; the rows that were there stay at once, and rows shown at first fade not at all.
    [AvaloniaTest]
    public void ARowsThatComeInFadeInPlaceWhileMotionIsReduced()
    {
        var configuration = new GlobalConfiguration();
        configuration.ViewConfig.ReduceMotion.Value = true;
        ObservableCollection<object> items = [new Item(20, 0), new Item(20, 0)];
        var rows = new AgentRows { ItemsSource = items };
        var stack = new StackPanel();
        stack.Children.Add(rows);
        var timeline = new AgentTimelineView { Content = stack };
        timeline.DataTemplates.Insert(0, new FuncDataTemplate<Item>((item, _) => item.View));
        var window = new Window
        {
            Content = timeline,
            Width = 200,
            Height = 600,
        };
        ControlConfiguration.SetConfiguration(window, configuration);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            using var clock = new FrameClock(window);
            AgentRow[] shown = [.. rows.Children.Cast<AgentRow>()];
            Assert.That(shown.Select(row => row.Opacity), Is.All.EqualTo(1d), "Rows shown at first are there at once.");

            var added = new Item(20, 0);
            items.Add(added);
            clock.Advance(TimeSpan.FromMilliseconds(50));

            AgentRow coming = rows.Children.Cast<AgentRow>().Single(row => Equals(row.DataContext, added));
            Assert.Multiple(() =>
            {
                Assert.That(coming.Opacity, Is.InRange(0.02, 0.98), "The row that came in faded in.");
                Assert.That(rows.Bounds.Height, Is.EqualTo(60).Within(0.01), "The room is its full height at once.");
                Assert.That(shown.Select(row => row.Opacity), Is.All.EqualTo(1d));
            });

            clock.Advance(TimeSpan.FromMilliseconds(250));
            HeadlessTestHelpers.Render(1);
            Assert.Multiple(() =>
            {
                Assert.That(coming.Opacity, Is.EqualTo(1d), "The row finished fading in.");
                Assert.That(coming.IsHitTestVisible, Is.True);
                Assert.That(rows.Bounds.Height, Is.EqualTo(60).Within(0.01));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // A reply whose turn finishes goes over from one list to the other in one update: with motion
    // reduced it keeps its row and its opacity there instead of fading in again (#5274).
    [AvaloniaTest]
    public void AReplyHandedOverWhileMotionIsReducedDoesNotFadeAgain()
    {
        var configuration = new GlobalConfiguration();
        configuration.ViewConfig.ReduceMotion.Value = true;
        var reply = new Item(20, 0);
        ObservableCollection<object>[] lists =
        [
            [reply],
            [],
        ];
        AgentRows[] rows = [.. lists.Select(list => new AgentRows { ItemsSource = list })];
        var stack = new StackPanel();
        stack.Children.AddRange(rows);
        var timeline = new AgentTimelineView { Content = stack };
        timeline.DataTemplates.Insert(0, new FuncDataTemplate<Item>((item, _) => item.View));
        var window = new Window
        {
            Content = timeline,
            Width = 200,
            Height = 600,
        };
        ControlConfiguration.SetConfiguration(window, configuration);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            using var clock = new FrameClock(window);
            Assert.That(rows[0].Children.Cast<AgentRow>().Single().Opacity, Is.EqualTo(1d));

            lists[0].Remove(reply);
            lists[1].Add(reply);
            clock.Advance(TimeSpan.FromMilliseconds(50));

            AgentRow handed = rows[1].Children.Cast<AgentRow>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(ReferenceEquals(handed.DataContext, reply), Is.True);
                Assert.That(handed.Opacity, Is.EqualTo(1d), "The handed-over row did not fade again.");
                Assert.That(handed.IsHitTestVisible, Is.True);
                Assert.That(rows[0].Children, Is.Empty);
                Assert.That(rows[1].Bounds.Height, Is.EqualTo(20).Within(0.01));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // A row still fading in when it goes over to the other list goes on fading there instead of
    // jumping to full opacity (#5274).
    [AvaloniaTest]
    public void ARowStillFadingInGoesOnFadingInTheListItIsHandedTo()
    {
        var configuration = new GlobalConfiguration();
        configuration.ViewConfig.ReduceMotion.Value = true;
        var reply = new Item(20, 0);
        ObservableCollection<object>[] lists =
        [
            [],
            [],
        ];
        AgentRows[] rows = [.. lists.Select(list => new AgentRows { ItemsSource = list })];
        var stack = new StackPanel();
        stack.Children.AddRange(rows);
        var timeline = new AgentTimelineView { Content = stack };
        timeline.DataTemplates.Insert(0, new FuncDataTemplate<Item>((item, _) => item.View));
        var window = new Window
        {
            Content = timeline,
            Width = 200,
            Height = 600,
        };
        ControlConfiguration.SetConfiguration(window, configuration);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            using var clock = new FrameClock(window);

            lists[0].Add(reply);
            clock.Advance(TimeSpan.FromMilliseconds(50));
            AgentRow coming = rows[0].Children.Cast<AgentRow>().Single();
            double before = coming.Opacity;
            Assert.That(before, Is.InRange(0.02, 0.98), "The row was still fading in.");

            lists[0].Remove(reply);
            lists[1].Add(reply);
            clock.NextFrame();

            AgentRow handed = rows[1].Children.Cast<AgentRow>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(handed.Opacity, Is.LessThan(1d), "The handed-over row did not jump to full opacity.");
                Assert.That(
                    handed.Opacity,
                    Is.GreaterThanOrEqualTo(before - 0.01),
                    "Its fade went on from where it was."
                );
            });

            clock.Advance(TimeSpan.FromMilliseconds(250));
            Assert.That(handed.Opacity, Is.EqualTo(1d), "The row finished fading in in its new list.");
        }
        finally
        {
            window.Close();
        }
    }

    // Without a timeline above it there is no list to hand a leaving row to: with motion reduced it
    // is still gone at once, leaving the rows that stay where they are.
    [AvaloniaTest]
    public void ARowRemovedWithoutATimelineGoesAtOnceWhileMotionIsReduced()
    {
        var configuration = new GlobalConfiguration();
        configuration.ViewConfig.ReduceMotion.Value = true;
        var gone = new Item(20, 0);
        var kept = new Item(20, 0);
        ObservableCollection<object> items = [gone, kept];
        var rows = new AgentRows { ItemsSource = items };
        var window = new Window
        {
            Content = rows,
            Width = 200,
            Height = 600,
        };
        window.DataTemplates.Insert(0, new FuncDataTemplate<Item>((item, _) => item.View));
        ControlConfiguration.SetConfiguration(window, configuration);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            using var clock = new FrameClock(window);
            Assert.That(rows.Children, Has.Count.EqualTo(2));

            items.Remove(gone);
            clock.Advance(TimeSpan.FromMilliseconds(50));

            AgentRow left = rows.Children.Cast<AgentRow>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(ReferenceEquals(left.DataContext, kept), Is.True);
                Assert.That(left.Opacity, Is.EqualTo(1d));
            });
        }
        finally
        {
            window.Close();
        }
    }
}
