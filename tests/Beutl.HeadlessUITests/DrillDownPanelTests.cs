using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Beutl.Controls;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class DrillDownPanelTests
{
    private const int PanelWidth = 300;

    // A red list and a blue page side by side in a white window, 300 wide.
    private sealed class Scene : IDisposable
    {
        public Scene()
        {
            Panel = new DrillDownPanel { Children = { List, Page } };
            Window = new Window
            {
                Content = Panel,
                Width = PanelWidth,
                Height = 60,
                Background = Brushes.White,
            };
            Window.Show();
            HeadlessTestHelpers.Render(2);
            Clock = new FrameClock(Window);
        }

        public Border List { get; } = new() { Background = Brushes.Red };

        public Border Page { get; } = new() { Background = Brushes.Blue };

        public DrillDownPanel Panel { get; }

        public Window Window { get; }

        public FrameClock Clock { get; }

        // How much of the window the list takes up from the left, with the page in all the rest of it. Between pixels the two
        // meet in one column that shows some of the window too.
        public int ListWidth()
        {
            using WriteableBitmap frame = Window.CaptureRenderedFrame()!;
            int width = 0;
            while (width < frame.PixelSize.Width && Pixel(width) is { R: > 200, G: < 40, B: < 40 })
                width++;
            for (int x = width + 1; x < frame.PixelSize.Width; x++)
                Assert.That(
                    Pixel(x) is { R: < 40, G: < 40, B: > 200 },
                    Is.True,
                    $"The page is not drawn at {x}, with the list {width} wide."
                );
            return width;

            (int R, int G, int B) Pixel(int x) => HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(x, 30));
        }

        public void Dispose()
        {
            Clock.Dispose();
            Window.Close();
        }
    }

    // Renders frames until the push is over: a click lands where things are drawn, and they are drawn on their way until then.
    internal static Task UntilSettled(DrillDownPanel panel)
    {
        return HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return panel.Children.Count(child => child.IsVisible) == 1;
            },
            message: "The push did not end."
        );
    }

    // Both are in view all the way, edge to edge, and no frame jumps.
    [AvaloniaTest]
    public void The_page_pushes_the_list_out_to_the_left_and_the_list_pushes_it_back()
    {
        using var scene = new Scene();
        Assert.That(scene.ListWidth(), Is.EqualTo(PanelWidth));

        foreach (bool open in new[] { true, false })
        {
            scene.Panel.IsPageOpen = open;
            // Drawn before any time has passed: what comes in is still at its edge.
            List<int> widths = [scene.ListWidth()];
            for (TimeSpan at = TimeSpan.Zero; at < DrillDownPanel.Duration; at += FrameClock.Frame)
            {
                scene.Clock.NextFrame();
                widths.Add(scene.ListWidth());
            }

            Assert.Multiple(() =>
            {
                Assert.That(widths, open ? Is.Ordered.Descending : Is.Ordered.Ascending);
                Assert.That(widths[^1], Is.EqualTo(open ? 0 : PanelWidth).Within(1), "The push did not arrive.");
                Assert.That(
                    widths.Distinct().Count(),
                    Is.GreaterThan(12),
                    $"The push has few steps: {string.Join(' ', widths)}"
                );
                Assert.That(
                    widths.Zip(widths.Skip(1), (a, b) => Math.Abs(a - b)).Max(),
                    Is.LessThan(PanelWidth / 6),
                    $"The push jumps: {string.Join(' ', widths)}"
                );
            });

            scene.Clock.Advance(FrameClock.Frame * 3);
            Assert.Multiple(() =>
            {
                Assert.That(scene.List.IsVisible, Is.EqualTo(!open));
                Assert.That(scene.Page.IsVisible, Is.EqualTo(open));
                Assert.That(scene.ListWidth(), Is.EqualTo(open ? 0 : PanelWidth));
            });
        }
    }

    [AvaloniaTest]
    public void Only_what_comes_in_takes_clicks_on_the_way()
    {
        using var scene = new Scene();
        scene.Panel.IsPageOpen = true;
        scene.Clock.Advance(FrameClock.Frame * 4);
        Assert.Multiple(() =>
        {
            Assert.That(scene.List.IsVisible, Is.True);
            Assert.That(scene.List.IsHitTestVisible, Is.False);
            Assert.That(scene.Page.IsHitTestVisible, Is.True);
        });

        scene.Clock.Advance(DrillDownPanel.Duration);
        Assert.That(scene.List.IsHitTestVisible, Is.True, "The list does not take clicks when it comes back.");
    }

    // An arrow key held down in the history opened a version, and the next ones went on changing which one was selected while
    // its details came in.
    [AvaloniaTest]
    public void What_goes_out_takes_no_keys_on_the_way()
    {
        using var scene = new Scene();
        var row = new Button();
        scene.List.Child = row;
        var back = new Button();
        scene.Page.Child = back;
        scene.Clock.NextFrame();

        foreach ((Button leaving, bool open) in new[] { (row, true), (back, false) })
        {
            Assert.That(leaving.Focus(), Is.True);
            scene.Panel.IsPageOpen = open;
            scene.Clock.Advance(FrameClock.Frame * 2);
            Assert.That((scene.List.IsVisible, scene.Page.IsVisible), Is.EqualTo((true, true)));
            Assert.That(scene.Window.FocusManager!.GetFocusedElement(), Is.Null);
            scene.Clock.Advance(DrillDownPanel.Duration + FrameClock.Frame * 3);
        }

        // What comes in keeps the focus that it gets on the way.
        scene.Panel.IsPageOpen = true;
        scene.Clock.Advance(FrameClock.Frame * 2);
        back.Focus();
        scene.Clock.Advance(DrillDownPanel.Duration + FrameClock.Frame * 3);
        Assert.That(back.IsFocused, Is.True);
    }

    [AvaloniaTest]
    public void A_push_turned_back_halfway_goes_on_from_where_it_is()
    {
        using var scene = new Scene();
        scene.Panel.IsPageOpen = true;
        scene.Clock.Advance(FrameClock.Frame * 6);
        int turned = scene.ListWidth();
        Assert.That(turned, Is.InRange(40, PanelWidth - 40));

        scene.Panel.IsPageOpen = false;
        int width = scene.ListWidth();
        for (int i = 0; i < 4; i++)
        {
            scene.Clock.NextFrame();
            int next = scene.ListWidth();
            Assert.That(next, Is.InRange(width, width + PanelWidth / 6), "The push jumped as it turned back.");
            width = next;
        }

        scene.Clock.Advance(DrillDownPanel.Duration + FrameClock.Frame * 3);
        Assert.Multiple(() =>
        {
            Assert.That(scene.ListWidth(), Is.EqualTo(PanelWidth));
            Assert.That(scene.Page.IsVisible, Is.False);
        });
    }

    // As with the version control tab's narrow layout while the wide one shows.
    [AvaloniaTest]
    public void A_page_opened_out_of_view_is_in_place_when_the_panel_shows()
    {
        using var scene = new Scene();
        scene.Panel.IsVisible = false;
        scene.Panel.IsPageOpen = true;
        Assert.That((scene.List.IsVisible, scene.Page.IsVisible), Is.EqualTo((false, true)));

        scene.Panel.IsVisible = true;
        scene.Clock.NextFrame();
        Assert.That(scene.ListWidth(), Is.EqualTo(0));
    }

    [AvaloniaTest]
    public void A_panel_resized_or_taken_out_of_its_window_on_the_way_shows_the_page_whole()
    {
        using (var scene = new Scene())
        {
            scene.Panel.IsPageOpen = true;
            scene.Clock.Advance(FrameClock.Frame * 4);
            scene.Panel.Width = PanelWidth - 40;
            scene.Panel.HorizontalAlignment = HorizontalAlignment.Left;
            scene.Clock.NextFrame();
            Assert.That((scene.List.IsVisible, scene.Page.IsVisible), Is.EqualTo((false, true)), "after a resize");
            using WriteableBitmap frame = scene.Window.CaptureRenderedFrame()!;
            Assert.That(
                HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(1, 30)).R,
                Is.LessThan(40),
                "The page is still on its way."
            );
        }

        using (var scene = new Scene())
        {
            scene.Panel.IsPageOpen = true;
            scene.Clock.Advance(FrameClock.Frame * 4);
            scene.Window.Content = null;
            scene.Clock.NextFrame();
            Assert.That(
                (scene.List.IsVisible, scene.Page.IsVisible),
                Is.EqualTo((false, true)),
                "after it left the window"
            );

            scene.Window.Content = scene.Panel;
            scene.Clock.Advance(FrameClock.Frame * 2);
            Assert.That(scene.ListWidth(), Is.EqualTo(0));
        }
    }

    [AvaloniaTest]
    public void A_panel_starts_with_the_page_it_is_given()
    {
        var list = new Border();
        var page = new Border();
        var panel = new DrillDownPanel { IsPageOpen = true, Children = { list, page } };
        var window = new Window
        {
            Content = panel,
            Width = PanelWidth,
            Height = 60,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That((list.IsVisible, page.IsVisible), Is.EqualTo((false, true)));
        }
        finally
        {
            window.Close();
        }
    }
}
