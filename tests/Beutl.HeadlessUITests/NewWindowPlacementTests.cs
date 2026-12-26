using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// A main window opens beside the one it is opened from (#5305). The headless platform has one 1920x1280 screen at the origin, so
// what other screens do is tested on the arithmetic.
[TestFixture, NonParallelizable]
public sealed class NewWindowPlacementTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private static IEnumerable<TestCaseData> Places()
    {
        var screen = new PixelRect(0, 0, 1920, 1040);
        yield return Place("inside", new PixelRect(100, 80, 900, 600), screen, 1, new PixelRect(140, 120, 900, 600));
        yield return Place(
            "up to the right edge",
            new PixelRect(980, 80, 900, 600),
            screen,
            1,
            new PixelRect(1020, 120, 900, 600)
        );
        yield return Place(
            "over the right edge",
            new PixelRect(981, 80, 900, 600),
            screen,
            1,
            new PixelRect(0, 0, 900, 600)
        );
        yield return Place(
            "up to the bottom",
            new PixelRect(100, 400, 900, 600),
            screen,
            1,
            new PixelRect(140, 440, 900, 600)
        );
        yield return Place(
            "over the bottom",
            new PixelRect(100, 401, 900, 600),
            screen,
            1,
            new PixelRect(0, 0, 900, 600)
        );
        yield return Place(
            "half off to the left",
            new PixelRect(-400, 80, 900, 600),
            screen,
            1,
            new PixelRect(0, 0, 900, 600)
        );
        yield return Place("as large as the area", screen, screen, 1, screen);
        yield return Place("larger than the area", new PixelRect(-10, -10, 1940, 1060), screen, 1, screen);
        var underTheTaskbar = new PixelRect(60, 40, 1860, 1000);
        yield return Place(
            "over the edge beside a taskbar",
            new PixelRect(1000, 80, 900, 600),
            underTheTaskbar,
            1,
            new PixelRect(60, 40, 900, 600)
        );
        // The second screen, at a scaling of its own: a title bar has more pixels there.
        var right = new PixelRect(1920, 0, 2560, 1400);
        yield return Place(
            "on a screen at 150%",
            new PixelRect(2000, 100, 1200, 900),
            right,
            1.5,
            new PixelRect(2060, 160, 1200, 900)
        );
        yield return Place(
            "over the edge of a screen at 150%",
            new PixelRect(3300, 100, 1200, 900),
            right,
            1.5,
            new PixelRect(1920, 0, 1200, 900)
        );
        var left = new PixelRect(-3840, -200, 3840, 2080);
        yield return Place(
            "on a screen at 200% to the left",
            new PixelRect(-3000, 0, 1600, 1200),
            left,
            2,
            new PixelRect(-2920, 80, 1600, 1200)
        );
        yield return Place(
            "over the edge of a screen at 200% to the left",
            new PixelRect(-1600, 0, 1600, 1200),
            left,
            2,
            new PixelRect(-3840, -200, 1600, 1200)
        );

        static TestCaseData Place(string name, PixelRect opener, PixelRect area, double scaling, PixelRect expected) =>
            new TestCaseData(opener, area, scaling, expected).SetName($"The_place_beside_a_window({name})");
    }

    [TestCaseSource(nameof(Places))]
    public void The_place_beside_a_window(PixelRect opener, PixelRect workingArea, double scaling, PixelRect expected)
    {
        PixelRect place = WindowPlacement.GetRectBeside(opener, workingArea, scaling);

        Assert.That(place, Is.EqualTo(expected));
        Assert.That(workingArea.Contains(place), Is.True);
    }

    // Where another window is, the next place is used, so that two windows opened from the same one do not cover each other.
    private static IEnumerable<TestCaseData> PlacesTaken()
    {
        var screen = new PixelRect(0, 0, 1920, 1040);
        var opener = new PixelRect(100, 80, 900, 600);
        yield return Place("free", opener, [], screen, 1, new PixelRect(140, 120, 900, 600));
        yield return Place(
            "another window a pixel off",
            opener,
            [new(141, 120)],
            screen,
            1,
            new PixelRect(140, 120, 900, 600)
        );
        yield return Place("taken", opener, [new(140, 120)], screen, 1, new PixelRect(180, 160, 900, 600));
        yield return Place(
            "taken twice",
            opener,
            [new(180, 160), new(140, 120)],
            screen,
            1,
            new PixelRect(220, 200, 900, 600)
        );
        yield return Place(
            "taken with no room after it",
            new PixelRect(980, 80, 900, 600),
            [new(1020, 120)],
            screen,
            1,
            new PixelRect(0, 0, 900, 600)
        );
        yield return Place(
            "taken at the top left",
            new PixelRect(981, 80, 900, 600),
            [new(0, 0)],
            screen,
            1,
            new PixelRect(40, 40, 900, 600)
        );
        yield return Place("as large as the area", screen, [new(0, 0)], screen, 1, screen);
        var right = new PixelRect(1920, 0, 2560, 1400);
        yield return Place(
            "taken on a screen at 150%",
            new PixelRect(2000, 100, 1200, 900),
            [new(2060, 160)],
            right,
            1.5,
            new PixelRect(2120, 220, 1200, 900)
        );

        static TestCaseData Place(
            string name,
            PixelRect opener,
            PixelPoint[] taken,
            PixelRect area,
            double scaling,
            PixelRect expected
        ) =>
            new TestCaseData(opener, taken, area, scaling, expected).SetName(
                $"The_place_beside_a_window_goes_on_where_another_is({name})"
            );
    }

    [TestCaseSource(nameof(PlacesTaken))]
    public void The_place_beside_a_window_goes_on_where_another_is(
        PixelRect opener,
        PixelPoint[] taken,
        PixelRect workingArea,
        double scaling,
        PixelRect expected
    )
    {
        PixelRect place = WindowPlacement.GetRectBeside(opener, workingArea, scaling, taken);

        Assert.That(place, Is.EqualTo(expected));
        Assert.That(workingArea.Contains(place), Is.True);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_window_opens_beside_its_opener_or_the_one_used_last(bool withViews)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews);
        Window first = windows.WindowOf(windows[0]),
            second = windows.WindowOf(windows[1]);
        Place(first, 100, 80, 900, 600);
        Place(second, 300, 200, 700, 500);
        windows.Use(windows[1]);
        // As the window that closed last left it.
        TestShell.Configuration.ViewConfig.IsWindowMaximized.Value = true;

        Window beside = windows.WindowOf(windows.Open());
        Assert.That(beside.WindowState, Is.EqualTo(WindowState.Normal));
        Assert.That(BoundsOf(beside), Is.EqualTo((340, 240, 700d, 500d)), "Beside the one used last.");
        Assert.That(
            await OpenFromAsync(windows, first, BoundsOf),
            Is.EqualTo((140, 120, 900d, 600d)),
            "Beside the one it is opened from."
        );

        Place(first, 1200, 80, 900, 600);
        Assert.That(
            await OpenFromAsync(windows, first, BoundsOf),
            Is.EqualTo((0, 0, 900d, 600d)),
            "There is no room beside it."
        );
    }

    // The bounds are in pixels of the desktop, and the size of a window is not.
    [AvaloniaTest]
    public async Task A_window_is_as_large_as_its_opener_on_a_scaled_screen()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        Window opener = windows.WindowOf(windows[0]);
        Place(opener, 100, 80, 800, 600);
        opener.SetRenderScaling(1.5);

        Assert.That(BoundsOf(windows.WindowOf(windows.Open())), Is.EqualTo((160, 140, 800d, 600d)));
    }

    [AvaloniaTest]
    [TestCase(WindowState.Maximized)]
    [TestCase(WindowState.FullScreen)]
    public async Task A_window_opens_maximized_from_one_that_fills_the_screen(WindowState state)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        Window opener = windows.WindowOf(windows[0]);
        Place(opener, 100, 80, 900, 600);
        opener.WindowState = state;
        HeadlessTestHelpers.Settle();

        Window window = windows.WindowOf(windows.Open());

        Assert.That(window.WindowState, Is.EqualTo(WindowState.Maximized));
        // Where it goes back to lies on the screen that it is to be maximized on.
        Assert.That(window.Position, Is.EqualTo(new PixelPoint(240, 160)));
    }

    // It has no bounds to open beside, so the new one opens as the last one closed.
    [AvaloniaTest]
    public async Task A_window_opens_with_the_saved_bounds_from_a_minimized_one()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        ViewConfig config = TestShell.Configuration.ViewConfig;
        (config.WindowPosition.Value, config.WindowSize.Value) = ((50, 60), (800, 500));
        windows.WindowOf(windows[0]).WindowState = WindowState.Minimized;

        Window window = windows.WindowOf(windows.Open());

        Assert.That(window.WindowState, Is.EqualTo(WindowState.Normal));
        Assert.That(BoundsOf(window), Is.EqualTo((50, 60, 800d, 500d)));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task The_bounds_of_the_window_that_closes_last_are_kept(bool oldestLast)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        Place(windows.WindowOf(windows[0]), 100, 80, 900, 600);
        Place(windows.WindowOf(windows[1]), 300, 200, 700, 500);
        (MainViewModel first, MainViewModel last) = oldestLast ? (windows[1], windows[0]) : (windows[0], windows[1]);

        await windows.CloseAsync(first);
        await windows.CloseAsync(last);

        ViewConfig config = TestShell.Configuration.ViewConfig;
        Assert.That(config.WindowPosition.Value, Is.EqualTo(oldestLast ? (100, 80) : (300, 200)));
        Assert.That(config.WindowSize.Value, Is.EqualTo(oldestLast ? (900, 600) : (700, 500)));
    }

    private static void Place(Window window, int x, int y, double width, double height)
    {
        window.Position = new PixelPoint(x, y);
        (window.Width, window.Height) = (width, height);
        HeadlessTestHelpers.Settle();
        Assert.That(BoundsOf(window), Is.EqualTo((x, y, width, height)));
    }

    private static (int X, int Y, double Width, double Height) BoundsOf(Window window) =>
        (window.Position.X, window.Position.Y, window.ClientSize.Width, window.ClientSize.Height);

    // ShownMainWindows opens from the window used last only, and closes only what it has opened.
    private static async Task<T> OpenFromAsync<T>(ShownMainWindows windows, Window opener, Func<Window, T> read)
    {
        Assert.That(windows.Windows.TryOpen(opener, out MainViewModel? opened), Is.True);
        HeadlessTestHelpers.Settle();
        Window window = windows.Windows.Find(opened!)!;
        T result = read(window);
        window.Close();
        await HeadlessTestHelpers.WaitUntilAsync(() => !window.IsVisible, s_timeout);
        await opened!.WaitForDisposalAsync().WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
        return result;
    }
}
