using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The line of the cached frames on the ruler, its tip and the menu that deletes them.
[NonParallelizable]
[TestFixture]
public sealed class TimelineCachedFramesTests
{
    private const int Rate = 30;

    [SetUp]
    public Task SetUp() => TestReset.ResetShellAsync();

    [TearDown]
    public Task TearDown() => TestReset.ResetShellAsync();

    // 1 to 3 s are cached, and a right click far above the line finds them too.
    [TestCase(false, new[] { 120, 30 })]
    [TestCase(true, new[] { 30, 15, 60, 30, 120, 30 }, TestName = "The_menu_deletes_only_the_selected_range")]
    [AvaloniaTest]
    public async Task The_menu_deletes_the_cached_frames_at_the_time_of_the_click(bool selects, int[] left)
    {
        using TimelineTestHost host = await CreateHostAsync();
        FrameCacheManager cache = Cache(host);
        await KeepAsync(host, 30, 90);
        await KeepAsync(host, 120, 150);
        if (selects)
            host.Model.FrameSelection.Value = new FrameSelectionRange(MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(2));

        FAMenuFlyout menu = OpenMenu(host, 1.8);
        Control popup = (Control)menu.Popup.Child!;
        Assert.Multiple(() =>
        {
            string[] range = selects ? [Strings.TimeRange_Deselect] : [];
            Assert.That(VisibleItems(menu), Is.EqualTo((string[])
            [
                Strings.RenderAndPlay, .. range, Strings.DeleteCachedFrameRange, Strings.DeleteAllCachedFrames, Strings.MarkerSearch_Title,
            ]));
            Assert.That(popup.TranslatePoint(default, host.Window)!.Value.Y,
                Is.GreaterThanOrEqualTo(host.Ruler.TranslatePoint(new Point(0, host.Ruler.Bounds.Height), host.Window)!.Value.Y),
                "The menu must not hide the line.");
            Assert.That(host.Model.TargetedCache.Value, Is.Not.Null);
        });

        Click(menu, Strings.DeleteCachedFrameRange);

        Assert.Multiple(() =>
        {
            Assert.That(cache.CalculateBlocks().SelectMany(static block => new[] { block.Start, block.Length }), Is.EqualTo(left));
            Assert.That(host.Model.TargetedCache.Value, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task The_menu_has_only_what_there_are_frames_for()
    {
        using TimelineTestHost host = await CreateHostAsync();

        FAMenuFlyout menu = OpenMenu(host, 2);
        Assert.That(VisibleItems(menu), Is.EqualTo(new[] { Strings.RenderAndPlay, Strings.MarkerSearch_Title }));
        menu.Hide();

        await KeepAsync(host, 120, 150);
        menu = OpenMenu(host, 2);
        Assert.That(VisibleItems(menu), Is.EqualTo(new[] { Strings.RenderAndPlay, Strings.DeleteAllCachedFrames, Strings.MarkerSearch_Title }));

        Click(menu, Strings.DeleteAllCachedFrames);
        Assert.That(Cache(host).CalculateBlocks(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_tip_of_the_line_has_the_range_and_the_size_and_a_click_only_moves_the_playhead()
    {
        using TimelineTestHost host = await CreateHostAsync();
        await KeepAsync(host, 30, 105);
        Point line = At(host, 2, host.Ruler.Bounds.Height - 2);

        host.Window.MouseMove(line);
        HeadlessTestHelpers.Settle();
        string range = string.Format(CultureInfo.CurrentCulture, Strings.CachedFrames_Range, "0:01", "0:03:15");
        Assert.That(ToolTip.GetTip(host.Ruler), Is.EqualTo(range + "\n1 MB"));

        HeadlessTestHelpers.Click(host.Ruler, OnRuler(host, 2, host.Ruler.Bounds.Height - 2));
        Assert.That(host.Model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(2)));

        host.Window.MouseMove(At(host, 2, 4));
        HeadlessTestHelpers.Settle();
        Assert.That(ToolTip.GetTip(host.Ruler), Is.Null);
    }

    [AvaloniaTest]
    public async Task A_command_takes_the_selected_range_or_the_frames_at_the_playhead()
    {
        using TimelineTestHost host = await CreateHostAsync();
        bool isAvailable = host.Model.FindCachedFrames() is not null;
        host.Model.Seek(MediaTime.FromSeconds(2));
        // As the command palette does while it is open.
        using (host.Model.CanExecuteChanged.Subscribe(_ => isAvailable = host.Model.FindCachedFrames() is not null))
        {
            await KeepAsync(host, 30, 90);
            Assert.That(isAvailable, Is.True);
        }

        Assert.That(Found(), Is.EqualTo((30, 60)));

        host.Model.FrameSelection.Value = new FrameSelectionRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1.5));
        Assert.That(Found(), Is.EqualTo((30, 15)));

        host.Model.FrameSelection.Value = null;
        host.Model.Seek(MediaTime.FromSeconds(5));
        Assert.That(host.Model.FindCachedFrames(), Is.Null);

        (int, int) Found() => host.Model.FindCachedFrames() is { } range ? (range.StartFrame, range.LengthFrame) : default;
    }

    private static async Task<TimelineTestHost> CreateHostAsync()
    {
        TimelineTestHost host = await TimelineTestHost.CreateAsync("cached-frames", MediaTime.FromSeconds(10), theme: ThemeVariant.Dark);
        Assert.That(host.Model.FrameRate.Value, Is.EqualTo(new Rational(Rate)));
        host.Window.Height = 880;
        HeadlessTestHelpers.Render(5);
        return host;
    }

    private static FrameCacheManager Cache(TimelineTestHost host) => ((EditViewModel)host.Model.EditorContext).FrameCacheManager.Value;

    private static async Task KeepAsync(TimelineTestHost host, int start, int end)
    {
        FrameCacheManager cache = Cache(host);
        for (int frame = start; frame < end; frame++)
        {
            using Ref<Bitmap> picture = Ref<Bitmap>.Create(new Bitmap(16, 9));
            cache.Keep(frame, picture, default, cache.Invalidations);
        }

        cache.UpdateBlocks();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => host.Model.BufferStatus.CacheBlocks.Value.Any(block => block.StartFrame == start && block.LengthFrame == end - start),
            TestLimits.Hang);
    }

    private static Point At(TimelineTestHost host, double seconds, double y)
        => host.Ruler.TranslatePoint(OnRuler(host, seconds, y), host.Window)!.Value;

    private static Point OnRuler(TimelineTestHost host, double seconds, double y)
        => new(MediaTime.FromSeconds(seconds).TimeToPixel(host.Model.Options.Value.Scale), y);

    private static FAMenuFlyout OpenMenu(TimelineTestHost host, double seconds)
    {
        var menu = (FAMenuFlyout)host.Ruler.ContextFlyout!;
        HeadlessTestHelpers.Click(host.Ruler, OnRuler(host, seconds, 4), MouseButton.Right, move: true, ticks: 5);
        Assert.That(menu.IsOpen, Is.True);
        return menu;
    }

    private static string[] VisibleItems(FAMenuFlyout menu)
        => [.. menu.Items.OfType<FAMenuFlyoutItem>().Where(static item => item.IsVisible).Select(static item => item.Text)];

    private static void Click(FAMenuFlyout menu, string text)
    {
        HeadlessTestHelpers.Click(menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text), move: true);
        HeadlessTestHelpers.Settle();
    }
}
