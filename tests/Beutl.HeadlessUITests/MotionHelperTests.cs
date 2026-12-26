using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The motion helpers of Beutl.Controls (#5276).
[TestFixture]
public sealed class MotionHelperTests
{
    private static readonly TimeSpan s_settled = TimeSpan.FromMilliseconds(500);

    private static Window Show(Control content, double width = 380, double height = 900)
    {
        var window = new Window
        {
            Content = content,
            Width = width,
            Height = height,
        };
        window.Show();
        HeadlessTestHelpers.Render(4);
        return window;
    }

    // Draws the frames of a motion and returns the value in each.
    private static List<double> Watch(FrameClock clock, Func<double> value)
    {
        List<double> values = [];
        for (TimeSpan at = TimeSpan.Zero; at < s_settled; at += FrameClock.Frame)
        {
            clock.NextFrame();
            values.Add(value());
        }

        return values;
    }

    private static void AssertGlides(List<double> values, double from, double to)
    {
        Assert.Multiple(() =>
        {
            Assert.That(values, from < to ? Is.Ordered.Ascending : Is.Ordered.Descending);
            Assert.That(values[0], Is.EqualTo(from).Within(Math.Abs(to - from) / 4), "It jumped as it set off.");
            Assert.That(values[^1], Is.EqualTo(to).Within(0.5));
            Assert.That(values.Distinct().Count(), Is.GreaterThan(6), string.Join(' ', values));
        });
    }

    [AvaloniaTest]
    [TestCase(Avalonia.Controls.Dock.Left)]
    [TestCase(Avalonia.Controls.Dock.Right)]
    public void A_host_from_the_side_opens_its_width_and_what_is_beside_it_gives_way(Avalonia.Controls.Dock from)
    {
        var button = new Border { Width = 60, Height = 30 };
        var host = new RevealHost
        {
            From = from,
            Padding = new Thickness(8, 0, 0, 0),
            Child = button,
        };
        DockPanel.SetDock(host, from);
        var beside = new Border { Height = 30 };
        Window window = Show(new DockPanel { Children = { host, beside } }, 300, 60);
        using var clock = new FrameClock(window);
        Assert.That(beside.Bounds.Width, Is.EqualTo(300));

        host.IsOpen = true;
        AssertGlides(Watch(clock, () =>
            {
                Assert.That(beside.Bounds.Width, Is.EqualTo(300 - host.Bounds.Width));
                // The button's inner edge stays at the host's, so that it comes in from the side.
                if (host.IsMoving)
                    Assert.That(
                        from == Avalonia.Controls.Dock.Right
                            ? button.Bounds.X - 8
                            : host.Bounds.Width - button.Bounds.Right,
                        Is.EqualTo(0).Within(0.01)
                    );
                return host.Bounds.Width;
            }), 0, 68);
        host.IsOpen = false;
        AssertGlides(Watch(clock, () => host.Bounds.Width), 68, 0);
        Assert.That(button.IsVisible, Is.False);
        window.Close();
    }

    [AvaloniaTest]
    public void Children_that_cross_fade_are_never_both_whole()
    {
        var text = new Border { Child = new Border { Height = 40 } };
        var picture = new Border { Child = new Border { Height = 100 } };
        var panel = new SwapPanel { CrossFades = true, Children = { picture, text } };
        SwapPanel.SetIsCurrent(text, true);
        Window window = Show(new StackPanel { Children = { panel } });
        using var clock = new FrameClock(window);

        SwapPanel.SetIsCurrent(picture, true);
        AssertGlides(Watch(clock, () =>
            {
                if (text.IsVisible)
                    Assert.That(text.Opacity + picture.Opacity, Is.EqualTo(1).Within(0.01));
                return panel.Bounds.Height;
            }), 40, 100);
        Assert.That((text.IsVisible, picture.Opacity), Is.EqualTo((false, 1d)));

        // Turned back on its way.
        SwapPanel.SetIsCurrent(picture, false);
        clock.Advance(FrameClock.Frame * 4);
        Assert.That(picture.Opacity, Is.InRange(0.02, 0.98));
        SwapPanel.SetIsCurrent(picture, true);
        clock.Advance(s_settled);
        Assert.That((text.IsVisible, picture.IsVisible, picture.Opacity), Is.EqualTo((false, true, 1d)));
        window.Close();
    }

    // As a cue does that turns into its editor: the new template is measured after the panel has been.
    [AvaloniaTest]
    public void A_subject_that_brings_another_template_takes_its_time_too()
    {
        var content = new ContentControl
        {
            Content = "cue",
            ContentTemplate = new FuncDataTemplate<string>((_, _) => new Border { Height = 30 }),
        };
        SwapPanel.SetIsCurrent(content, true);
        var panel = new SwapPanel { Subject = false, Children = { content } };
        Window window = Show(new StackPanel { Children = { panel } });
        using var clock = new FrameClock(window);

        panel.Subject = true;
        content.ContentTemplate = new FuncDataTemplate<string>((_, _) => new Border { Height = 150 });
        AssertGlides(Watch(clock, () => panel.Bounds.Height), 30, 150);
        window.Close();
    }

    [AvaloniaTest]
    public void A_message_stays_until_its_block_has_hidden_and_then_goes()
    {
        var block = new SafeLiveRegionTextBlock { Message = "It failed." };
        Assert.That(block.Text, Is.EqualTo("It failed."));

        block.Message = null;
        Assert.That(block.Text, Is.EqualTo("It failed."));
        block.IsVisible = false;
        Assert.That(block.Text, Is.Null);

        // The same one again is a change of the text, which is what a screen reader hears.
        block.Message = "It failed.";
        block.IsVisible = true;
        Assert.That(block.Text, Is.EqualTo("It failed."));
    }

    // As one does when a retry fails at once.
    [AvaloniaTest]
    public void A_message_that_comes_back_before_its_block_has_hidden_is_announced_again()
    {
        var block = new SafeLiveRegionTextBlock { Message = "It failed." };
        AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(block);
        List<object?> names = [];
        peer.PropertyChanged += (_, e) => names.Add(e.NewValue);

        block.Message = null;
        Assert.That(names, Is.Empty);
        block.Message = "It failed.";
        Assert.That(names, Is.EqualTo(new object?[] { null, "It failed." }));
    }

    [AvaloniaTest]
    public void An_expander_opens_and_closes_the_room_of_its_content()
    {
        var expander = new Expander
        {
            Header = "Details",
            Content = new Border { Height = 100 },
            Theme = (ControlTheme)Application.Current!.FindResource("RevealExpanderTheme")!,
        };
        var below = new Border { Height = 20 };
        Window window = Show(new StackPanel { Children = { expander, below } });
        using var clock = new FrameClock(window);
        double closed = expander.Bounds.Height;
        Border content = expander
            .GetVisualDescendants()
            .OfType<Border>()
            .Single(border => border.Name == "ExpanderContent");
        Assert.That(content.IsVisible, Is.False);

        expander.IsExpanded = true;
        double open = closed + 133;
        AssertGlides(Watch(clock, () => below.Bounds.Y), closed, open);
        expander.IsExpanded = false;
        AssertGlides(Watch(clock, () => below.Bounds.Y), open, closed);
        Assert.That(content.IsVisible, Is.False);
        window.Close();
    }

    [AvaloniaTest]
    public void A_row_added_to_a_virtualizing_list_is_revealed_under_its_neighbours()
    {
        var items = new ObservableCollection<int>(Enumerable.Range(0, 20));
        var list = new ItemsControl
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<int>((_, _) => new Border { Height = 40 }),
        };
        ItemsMotion.SetRevealsAddedItems(list, true);
        Window window = Show(new ScrollViewer { Content = list }, 200, 200);
        using var clock = new FrameClock(window);

        items.Insert(1, 100);
        clock.Advance(FrameClock.Frame * 4);
        Control row = list.ContainerFromIndex(1)!;
        Assert.That(
            (row.Opacity, row.ZIndex),
            Is.EqualTo((0.5, -1))
                .Using<(double Opacity, int ZIndex)>((a, b) => a.Opacity is > 0.02 and < 0.98 && a.ZIndex == b.ZIndex)
        );
        clock.Advance(s_settled);
        Assert.That((row.Opacity, row.ZIndex), Is.EqualTo((1d, 0)));
        window.Close();
    }
}
