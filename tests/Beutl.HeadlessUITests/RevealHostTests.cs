using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class RevealHostTests
{
    private const int BannerHeight = 40;

    // A banner whose top half is green and bottom half blue, in a host above or below a red list that takes up the rest of
    // the window.
    private sealed class Scene : IDisposable
    {
        public Scene(Avalonia.Controls.Dock from = Avalonia.Controls.Dock.Top)
        {
            Banner = new StackPanel
            {
                Children =
                {
                    new Border { Height = BannerHeight / 2, Background = Brushes.Lime },
                    new Border { Height = BannerHeight / 2, Background = Brushes.Blue },
                },
            };
            Host = new RevealHost { From = from, Child = Banner };
            DockPanel.SetDock(Host, from);
            Window = new Window
            {
                Content = new DockPanel { Children = { Host, new Border { Background = Brushes.Red } } },
                Width = 60,
                Height = 200,
            };
            Window.Show();
            HeadlessTestHelpers.Render(2);
            Clock = new FrameClock(Window);
        }

        public StackPanel Banner { get; }

        public RevealHost Host { get; }

        public Window Window { get; }

        public FrameClock Clock { get; }

        // How many rows of the green half, the blue half and the list are drawn, which must be all the rows there are.
        public (int Green, int Blue, int Red) Rows()
        {
            using WriteableBitmap frame = Window.CaptureRenderedFrame()!;
            int green = 0, blue = 0, red = 0;
            for (int y = 0; y < frame.PixelSize.Height; y++)
            {
                (int r, int g, int b) = HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(30, y));
                if (g > r && g > b) green++;
                else if (b > r) blue++;
                else if (r > 100) red++;
            }

            Assert.That(green + blue + red, Is.EqualTo(frame.PixelSize.Height), "A row shows neither the banner nor the list.");
            return (green, blue, red);
        }

        public void Dispose()
        {
            Clock.Dispose();
            Window.Close();
        }
    }

    // Renders frames until every host in the scope has opened or closed: a click lands where things are drawn, and what is
    // next to a host moves until then.
    internal static Task UntilSettled(Visual scope)
    {
        return HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return scope.GetVisualDescendants().OfType<RevealHost>().All(host => host.IsOpen
                ? host.Bounds.Height > 0 && host.Bounds.Height >= host.Child!.Bounds.Height
                : !host.Child!.IsVisible);
        }, message: "A banner did not arrive.");
    }

    // The banner's far edge leads from the top, its near edge from the bottom, with the list always right behind it.
    [AvaloniaTest]
    [TestCase(Avalonia.Controls.Dock.Top)]
    [TestCase(Avalonia.Controls.Dock.Bottom)]
    public void The_banner_and_the_list_move_as_one_both_ways(Avalonia.Controls.Dock from)
    {
        using var scene = new Scene(from);
        Assert.That(scene.Rows(), Is.EqualTo((0, 0, 200)));
        Assert.That(scene.Banner.IsVisible, Is.False);

        foreach (bool open in new[] { true, false })
        {
            scene.Host.IsOpen = open;
            List<int> heights = [];
            for (TimeSpan at = TimeSpan.Zero; at < UiMotion.Slow + FrameClock.Frame * 3; at += FrameClock.Frame)
            {
                scene.Clock.NextFrame();
                (int green, int blue, _) = scene.Rows();
                heights.Add(green + blue);
                // It slides: the half that leads is whole before any of the other shows.
                (int leading, int trailing) = from == Avalonia.Controls.Dock.Top ? (blue, green) : (green, blue);
                Assert.That(trailing, Is.EqualTo(0).Or.Matches<int>(_ => leading >= BannerHeight / 2 - 1), $"{leading} and {trailing}");
            }

            Assert.Multiple(() =>
            {
                Assert.That(heights, open ? Is.Ordered.Ascending : Is.Ordered.Descending);
                Assert.That(heights[^1], Is.EqualTo(open ? BannerHeight : 0));
                Assert.That(heights.Distinct().Count(), Is.GreaterThan(6), string.Join(' ', heights));
                Assert.That(scene.Banner.IsVisible, Is.EqualTo(open));
            });
        }
    }

    [AvaloniaTest]
    public void A_banner_closed_on_its_way_in_goes_back_from_where_it_is()
    {
        using var scene = new Scene();
        scene.Host.IsOpen = true;
        scene.Clock.Advance(FrameClock.Frame * 4);
        double height = scene.Host.Bounds.Height;
        Assert.That(height, Is.InRange(4, BannerHeight - 4));

        scene.Host.IsOpen = false;
        scene.Clock.NextFrame();
        scene.Clock.NextFrame();
        Assert.That(scene.Host.Bounds.Height, Is.InRange(1, height));
        scene.Clock.Advance(UiMotion.Slow + FrameClock.Frame * 3);
        Assert.That(scene.Rows(), Is.EqualTo((0, 0, 200)));
    }

    [AvaloniaTest]
    public void A_banner_out_of_view_opens_and_closes_at_once()
    {
        var banner = new Border { Height = BannerHeight };
        var host = new RevealHost { IsOpen = true, Child = banner };
        var window = new Window { Content = new DockPanel { Children = { host, new Border() } }, Width = 60, Height = 200 };
        DockPanel.SetDock(host, Avalonia.Controls.Dock.Top);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(host.Bounds.Height, Is.EqualTo(BannerHeight), "A banner that starts open came in with the window.");

            // Closed as its view goes, as the link prompt is, it is closed when the view comes back.
            object content = window.Content!;
            window.Content = null;
            host.IsOpen = false;
            window.Content = content;
            HeadlessTestHelpers.Render();
            Assert.That((host.Bounds.Height, banner.IsVisible), Is.EqualTo((0, false)));
        }
        finally
        {
            window.Close();
        }
    }
}
