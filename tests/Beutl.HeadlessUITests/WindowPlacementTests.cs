using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Testing.Headless;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// The headless platform has one 1920x1280 screen at the origin, and it is the primary one.
[TestFixture, NonParallelizable]
public class WindowPlacementTests
{
    [AvaloniaTest]
    public void A_window_that_no_screen_shows_is_centered_on_the_primary_screen()
    {
        // Saved on a display that has since been unplugged.
        var window = new Window
        {
            Width = 800,
            Height = 600,
            Position = new PixelPoint(5000, -3000),
        };
        try
        {
            window.Show();
            Assert.That(window.Screens.ScreenFromWindow(window), Is.Null, "precondition: no screen shows the window");

            WindowPlacement.FitToWorkingArea(window);

            Assert.That(window.Position, Is.EqualTo(new PixelPoint(560, 340)));
            Assert.That((window.Width, window.Height), Is.EqualTo((800d, 600d)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_window_that_no_screen_shows_is_measured_at_the_scaling_of_the_screen_it_moves_to()
    {
        // Saved on a 200% display that has since been unplugged; the primary screen is at 100%.
        var window = new Window
        {
            Width = 800,
            Height = 600,
            Position = new PixelPoint(5000, -3000),
        };
        try
        {
            window.Show();
            window.SetRenderScaling(2);
            // As the platforms do, the window takes a screen's scaling once it is moved onto it.
            window.PositionChanged += (_, _) =>
            {
                if (window.Screens.ScreenFromWindow(window) is { } screen)
                    window.SetRenderScaling(screen.Scaling);
            };

            WindowPlacement.FitToWorkingArea(window);

            Assert.That(
                window.DesktopScaling,
                Is.EqualTo(1),
                "precondition: the window took the primary screen's scaling"
            );
            Assert.That(window.Position, Is.EqualTo(new PixelPoint(560, 340)));
            Assert.That((window.Width, window.Height), Is.EqualTo((800d, 600d)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task An_editor_window_saved_on_an_unplugged_display_opens_on_the_primary_screen(bool mac)
    {
        OpenedWindow window = await OpenEditorWindowAsync(mac, (5000, -3000), (800, 600));

        Assert.That(window.Position, Is.EqualTo(new PixelPoint(560, 340)));
        Assert.That((window.Width, window.Height), Is.EqualTo((800d, 600d)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task An_editor_window_saved_with_no_width_opens_as_on_a_first_launch(bool mac)
    {
        // A broken save left these bounds; restored, they make a window that no one can see.
        OpenedWindow broken = await OpenEditorWindowAsync(mac, (1430, 33), (0, 66));
        OpenedWindow firstLaunch = await OpenEditorWindowAsync(mac, null, null);

        Assert.That(firstLaunch.ClientSize.Width, Is.GreaterThan(0), "precondition: a first launch shows a window");
        Assert.That((broken.Position, broken.ClientSize), Is.EqualTo((firstLaunch.Position, firstLaunch.ClientSize)));
    }

    private readonly record struct OpenedWindow(PixelPoint Position, double Width, double Height, Size ClientSize);

    private static async Task<OpenedWindow> OpenEditorWindowAsync(
        bool mac,
        (int X, int Y)? savedPosition,
        (int Width, int Height)? savedSize
    )
    {
        ViewConfig config = TestShell.Configuration.ViewConfig;
        var previous = (
            WindowPosition: config.WindowPosition.Value,
            WindowSize: config.WindowSize.Value,
            IsWindowMaximized: config.IsWindowMaximized.Value
        );
        config.WindowPosition.Value = savedPosition;
        config.WindowSize.Value = savedSize;
        config.IsWindowMaximized.Value = false;
        Window window = mac ? new MacWindow() : HeadlessAppWindow.Create(() => new MainWindow());
        window.DataContext = TestShell.MainViewModel;
        window.Content = null;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            return new OpenedWindow(window.Position, window.Width, window.Height, window.ClientSize);
        }
        finally
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();
            config.WindowPosition.Value = previous.WindowPosition;
            config.WindowSize.Value = previous.WindowSize;
            config.IsWindowMaximized.Value = previous.IsWindowMaximized;
        }
    }

    [AvaloniaTest]
    public void A_window_larger_than_a_scaled_screen_is_shrunk_to_its_pixels()
    {
        // 1200x800 device-independent units are 2400x1600 pixels at 200%, more than the screen holds.
        var window = new Window
        {
            Width = 1200,
            Height = 800,
            Position = new PixelPoint(100, 100),
        };
        try
        {
            window.Show();
            window.SetRenderScaling(2);

            WindowPlacement.FitToWorkingArea(window);

            Assert.That(window.Position, Is.EqualTo(new PixelPoint(0, 0)));
            Assert.That((window.Width, window.Height), Is.EqualTo((960d, 640d)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_window_inside_the_working_area_stays_where_it_is()
    {
        var window = new Window
        {
            Width = 800,
            Height = 600,
            Position = new PixelPoint(100, 50),
        };
        try
        {
            window.Show();
            window.SetRenderScaling(1.5);

            WindowPlacement.FitToWorkingArea(window);

            Assert.That(window.Position, Is.EqualTo(new PixelPoint(100, 50)));
            Assert.That((window.Width, window.Height), Is.EqualTo((800d, 600d)));
        }
        finally
        {
            window.Close();
        }
    }
}
