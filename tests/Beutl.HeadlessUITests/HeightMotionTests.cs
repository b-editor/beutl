using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Controls;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// MotionSpring and the controls whose heights follow it. RevealHostTests has those of RevealHost.
[TestFixture]
public sealed class HeightMotionTests
{
    private static readonly TimeSpan s_motion = TimeSpan.FromMilliseconds(500);

    // Controls on top of each other in a window, with one below them that shows where they end.
    private sealed class Scene : IDisposable
    {
        private readonly Border _below = new() { Height = 10 };

        public Scene(params Control[] controls)
        {
            Stack = new StackPanel();
            Stack.Children.AddRange([.. controls, _below]);
            Window = new Window
            {
                Content = Stack,
                Width = 100,
                Height = 400,
            };
            Window.Show();
            HeadlessTestHelpers.Render(2);
            Clock = new FrameClock(Window);
        }

        public StackPanel Stack { get; }

        public Window Window { get; }

        public FrameClock Clock { get; }

        // Where the controls end.
        public double End => _below.Bounds.Y;

        // Where the controls end now and in each frame until everything has arrived.
        public double[] Watch(Action? check = null)
        {
            List<double> ends = [End];
            for (TimeSpan at = TimeSpan.Zero; at < s_motion; at += FrameClock.Frame)
            {
                Clock.NextFrame();
                ends.Add(End);
                check?.Invoke();
            }

            return [.. ends];
        }

        public void Dispose()
        {
            Clock.Dispose();
            Window.Close();
        }
    }

    // Checks that the places lead from one to the other without going back, and that no frame has a large share of the way: a
    // spring takes less than a fifth of it in one, and what jumps takes it all. Heights that make up a place are rounded to
    // pixels one by one, which can bring it back by one.
    internal static void AssertGlides(IReadOnlyList<double> places, double from, double to)
    {
        double[] steps = [.. places.Zip(places.Skip(1), (last, next) => next - last)];
        Assert.Multiple(() =>
        {
            string all = string.Join(' ', places);
            Assert.That(places[0], Is.EqualTo(from).Within(0.5), all);
            Assert.That(places[^1], Is.EqualTo(to).Within(0.5), all);
            Assert.That(
                steps.Select(step => step * Math.Sign(to - from)),
                Is.All.InRange(-1, (Math.Abs(to - from) / 4) + 1),
                all
            );
        });
    }

    // What closes as something next to it opens by as much leaves the rest where it is, whatever the scaling of the screen.
    [TestCase(1)]
    [TestCase(1.25)]
    [TestCase(2)]
    public void Two_heights_that_set_off_together_take_the_same_room_in_every_frame(double scale)
    {
        double height = 37 / scale;
        MotionSpring opening = default,
            closing = default;
        closing.Set(height);
        bool there = false;
        for (TimeSpan at = TimeSpan.Zero; at < s_motion; at += FrameClock.Frame)
        {
            there = opening.Step(height, FrameClock.Frame) & closing.Step(0, FrameClock.Frame);
            Assert.That(
                opening.ToPixels(height, scale) + closing.ToPixels(0, scale),
                Is.EqualTo(height).Within(1e-9),
                $"after {at}"
            );
        }

        Assert.That(there, Is.True);
    }

    // A target that moves closer is passed at speed. Layout takes no height below 0.
    [Test]
    public void A_height_does_not_go_below_0()
    {
        MotionSpring spring = default;
        spring.Set(10, velocity: -1500);
        spring.Step(0, FrameClock.Frame);
        Assert.That(spring.Value, Is.Negative);
        Assert.That(spring.ToPixels(0, 1), Is.Zero);
    }

    [AvaloniaTest]
    public void What_is_below_a_child_that_grows_or_shrinks_glides()
    {
        var child = new Border { Height = 20 };
        using var scene = new Scene(new SmoothHeight { Child = child });
        Assert.That(scene.End, Is.EqualTo(20), "It took its time for the height it starts with.");

        child.Height = 120;
        AssertGlides(scene.Watch(), 20, 120);
        child.Height = 40;
        AssertGlides(scene.Watch(), 120, 40);
    }

    // The pane that the text is in gets another width on every frame as it is dragged.
    [AvaloniaTest]
    public void A_child_laid_out_at_another_width_takes_its_height_at_once()
    {
        var child = new WrapPanel();
        child.Children.AddRange(Enumerable.Range(0, 4).Select(_ => new Border { Width = 40, Height = 20 }));
        using var scene = new Scene(new SmoothHeight { Child = child });
        Assert.That(scene.End, Is.EqualTo(40));

        scene.Window.Width = 200;
        scene.Clock.NextFrame();
        Assert.That(scene.End, Is.EqualTo(20));
    }

    // Typed text shows with its line, which a host that takes its time to grow would cut off.
    [AvaloniaTest]
    public void A_host_that_does_not_grow_takes_more_at_once_and_less_over_a_moment()
    {
        var child = new Border { Height = 20 };
        using var scene = new Scene(new SmoothHeight { Grows = false, Child = child });

        child.Height = 120;
        scene.Clock.NextFrame();
        Assert.That(scene.End, Is.EqualTo(120));
        child.Height = 20;
        AssertGlides(scene.Watch(), 120, 20);
    }

    // Where Markdown that comes a moment after its renderer starts is not a change, and what it grows by later is.
    [AvaloniaTest]
    public void A_first_height_that_comes_late_is_there_at_once_where_the_host_asks_for_it()
    {
        var child = new Border { Height = 0 };
        using var scene = new Scene(new SmoothHeight { TakesFirstAtOnce = true, Child = child });

        child.Height = 20;
        scene.Clock.NextFrame();
        Assert.That(scene.End, Is.EqualTo(20));
        child.Height = 120;
        AssertGlides(scene.Watch(), 20, 120);
    }

    // A reply goes over to another list as its turn ends, which can be in the middle of a line.
    [AvaloniaTest]
    public void A_host_that_gets_another_parent_on_its_way_goes_on_there()
    {
        var child = new Border { Height = 20 };
        var host = new SmoothHeight { Child = child };
        var first = new StackPanel { Children = { host } };
        var second = new StackPanel();
        using var scene = new Scene(first, second);

        child.Height = 120;
        scene.Clock.Advance(FrameClock.Frame * 5);
        double end = scene.End;
        Assert.That(end, Is.InRange(30, 110));

        first.Children.Clear();
        second.Children.Add(host);
        double[] ends = scene.Watch();
        Assert.Multiple(() =>
        {
            Assert.That(ends[1], Is.EqualTo(end).Within(20), "It jumped as it went over.");
            Assert.That(ends, Is.Ordered.Ascending);
            Assert.That(ends[^1], Is.EqualTo(120));
        });
    }

    // The one that comes in covers the other, which is under it until then, and both fill the panel, so a card has its edges
    // all the way.
    [AvaloniaTest]
    public void A_card_takes_the_place_of_another_as_the_panel_goes_to_its_height()
    {
        var box = new Border { Child = new Border { Height = 40 } };
        var card = new Border { Child = new Border { Height = 100 } };
        var panel = new SwapPanel { Children = { box, card } };
        SwapPanel.SetIsCurrent(box, true);
        using var scene = new Scene(panel);
        Assert.That((scene.End, box.IsVisible, card.IsVisible), Is.EqualTo((40, true, false)));

        Swap(box, card);
        List<double> opacities = [];
        AssertGlides(
            scene.Watch(() =>
            {
                opacities.Add(card.Opacity);
                Assert.That(card.Bounds.Height, Is.EqualTo(panel.Bounds.Height), "The card does not fill the panel.");
                Assert.That(
                    (box.IsVisible && box.Opacity == 1) || card.Opacity == 1,
                    Is.True,
                    "What is behind the two shows through."
                );
            }),
            40,
            100
        );
        Assert.That(opacities, Is.Ordered.Ascending);
        Assert.That(opacities.Count(opacity => opacity is > 0 and < 1), Is.GreaterThan(4), "It did not fade in.");
        Assert.That((box.IsVisible, box.IsHitTestVisible, card.IsHitTestVisible), Is.EqualTo((false, false, true)));

        // The box that is to take the card's place goes again as the card comes back.
        Swap(card, box);
        scene.Clock.Advance(FrameClock.Frame * 4);
        double end = scene.End;
        Assert.That(end, Is.InRange(50, 95));
        Swap(box, card);
        opacities.Clear();
        double[] ends = scene.Watch(() =>
        {
            if (box.IsVisible && box.ZIndex > card.ZIndex)
                opacities.Add(box.Opacity);
        });
        Assert.That(ends[1], Is.EqualTo(end).Within(20), "The panel jumped as the card came back.");
        Assert.That(ends[^1], Is.EqualTo(100));
        Assert.That(
            opacities,
            Is.Ordered.Descending.And.Count.GreaterThan(4),
            "The box was gone as the card came back."
        );
        Assert.That(
            (opacities[0] < 1, opacities[0] > 0.1, opacities[^1] < 0.1),
            Is.EqualTo((true, true, true)),
            string.Join(' ', opacities)
        );
        Assert.That((box.IsVisible, card.Opacity, card.IsHitTestVisible), Is.EqualTo((false, 1d, true)));

        static void Swap(Control from, Control to)
        {
            SwapPanel.SetIsCurrent(from, false);
            SwapPanel.SetIsCurrent(to, true);
        }
    }

    // A question that follows an approval comes in over a composer that has only just begun to.
    [AvaloniaTest]
    public void A_third_child_comes_in_over_the_two_that_have_not_finished_taking_each_others_place()
    {
        var first = new Border { Child = new Border { Height = 40 } };
        var second = new Border { Child = new Border { Height = 40 } };
        var third = new Border { Child = new Border { Height = 40 } };
        var panel = new SwapPanel { Children = { second, third, first } };
        SwapPanel.SetIsCurrent(first, true);
        using var scene = new Scene(panel);

        SwapPanel.SetIsCurrent(first, false);
        SwapPanel.SetIsCurrent(second, true);
        scene.Clock.Advance(FrameClock.Frame * 6);
        Assert.That(second.Opacity, Is.InRange(0.1, 0.99));
        SwapPanel.SetIsCurrent(second, false);
        SwapPanel.SetIsCurrent(third, true);
        scene.Watch(() =>
        {
            Assert.That(first.IsVisible || third.Opacity == 1, Is.True, "What is behind them shows through.");
            Assert.That((third.ZIndex > second.ZIndex, second.ZIndex > first.ZIndex), Is.EqualTo((true, true)));
        });
        Assert.That(
            (first.IsVisible, second.IsVisible, third.IsVisible, third.Opacity),
            Is.EqualTo((false, false, true, 1d))
        );
    }

    [AvaloniaTest]
    public void A_child_that_comes_back_before_it_was_there_comes_in_whole()
    {
        Border[] children = [.. Enumerable.Range(0, 3).Select(_ => new Border { Child = new Border { Height = 40 } })];
        var panel = new SwapPanel();
        panel.Children.AddRange(children);
        SwapPanel.SetIsCurrent(children[0], true);
        using var scene = new Scene(panel);

        foreach (int index in new[] { 1, 2, 1 })
        {
            foreach (Border child in children)
                SwapPanel.SetIsCurrent(child, child == children[index]);
            scene.Clock.Advance(FrameClock.Frame * 5);
            Assert.That(children[index].Opacity, Is.InRange(0.05, 0.99));
        }

        scene.Watch(() =>
            Assert.That(
                children[0].IsVisible || children[1].Opacity == 1,
                Is.True,
                "What is behind them shows through."
            )
        );
        Assert.That(
            children.Select(child => (child.IsVisible, child.Opacity)),
            Is.EqualTo(new[] { (false, 1d), (true, 1d), (false, 1d) })
        );
    }

    // A card that asks for one thing after another stays the same control.
    [AvaloniaTest]
    public void A_panel_takes_its_time_for_another_subject_and_goes_along_with_anything_else_at_once()
    {
        var card = new Border { Height = 40 };
        var panel = new SwapPanel { Subject = "first", Children = { card } };
        SwapPanel.SetIsCurrent(card, true);
        using var scene = new Scene(panel);

        card.Height = 60;
        scene.Clock.NextFrame();
        Assert.That(scene.End, Is.EqualTo(60));

        panel.Subject = "second";
        card.Height = 120;
        AssertGlides(scene.Watch(), 60, 120);
    }
}
