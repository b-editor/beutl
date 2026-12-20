using System.Diagnostics;

namespace Beutl.Html.Tests;

/// <summary>
/// A page that shows a GIF or a WebP that moves is drawn in the time of any other page, whether or not the page was left alone before the
/// frame (#5826): its browser used to wait for the whole frame timeout for the first frame after a pause. What keeps the browser from
/// getting stuck, and what gets it going again where it is stuck anyway, are tested apart, with <c>BEUTL_CEF_STUCK_MS=0</c> turning the
/// second off for the first.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlAnimatedPictureCefTests
{
    // A frame of these pages takes milliseconds (more on a machine that is busy); one that stalls waits for the frame timeout.
    private static readonly TimeSpan s_frameTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan s_slowest = TimeSpan.FromSeconds(4);

    private HtmlWorkerProcess? _process;
    private string? _stuckBefore;

    /// <param name="Picture">The file of the picture that the page shows.</param>
    /// <param name="Mode">What the page does: <c>still</c>, <c>seek</c> (its seek moves a box) or <c>ticker</c> (as seek, with a loop of animation frames that changes nothing).</param>
    /// <param name="PauseMilliseconds">How long the page is left alone before each frame.</param>
    /// <param name="Frames">How many frames are drawn, at times that go on in half seconds and start again after four.</param>
    public sealed record Case(string Picture, string Mode, int PauseMilliseconds, int Frames)
    {
        public override string ToString() => $"{Picture}, {Mode}, {PauseMilliseconds} ms between frames";
    }

    public static IEnumerable<Case> Cases()
    {
        foreach (string picture in new[] { "anim.webp", "anim.gif" })
        {
            foreach (string mode in new[] { "still", "seek" })
            {
                foreach (int pause in new[] { 150, 400 })
                {
                    yield return new Case(picture, mode, pause, 8);
                }
            }
        }

        // Frames in a row stalled only now and then.
        yield return new Case("anim.webp", "still", 0, 30);
        yield return new Case("anim.webp", "seek", 0, 30);
    }

    [TearDown]
    public void TearDown()
    {
        _process?.Dispose();
        _process = null;
        Environment.SetEnvironmentVariable("BEUTL_CEF_STUCK_MS", _stuckBefore);
    }

    [TestCaseSource(nameof(Cases))]
    public async Task A_frame_after_a_pause_is_drawn_in_the_time_of_any_other_with_nothing_to_get_it_going(Case drawn)
    {
        await using HtmlPage page = await OpenAsync(drawn, stuckAfter: "0");
        await DrawFramesAsync(page, drawn);
    }

    [Test]
    public async Task A_page_that_keeps_asking_for_animation_frames_is_got_going_again_where_its_browser_is_stuck()
    {
        // Its browser has a frame for the page at every begin frame, and is stuck by the first one after a pause that is due for the picture.
        var drawn = new Case("anim.webp", "ticker", 150, 6);
        await using HtmlPage page = await OpenAsync(drawn, stuckAfter: null);
        await DrawFramesAsync(page, drawn);
    }

    private async Task<HtmlPage> OpenAsync(Case drawn, string? stuckAfter)
    {
        CefTestEnvironment.RequireRenderer();
        _stuckBefore = Environment.GetEnvironmentVariable("BEUTL_CEF_STUCK_MS");
        // The worker reads it when it starts.
        Environment.SetEnvironmentVariable("BEUTL_CEF_STUCK_MS", stuckAfter);
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        return await new HtmlWorkerClient(_process).OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = CefTestEnvironment.PageFolder("animated-picture"),
            Width = 200,
            Height = 100,
            VariablesJson = $$"""{"picture":"{{drawn.Picture}}","mode":"{{drawn.Mode}}"}""",
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = s_frameTimeout,
        });
    }

    private static async Task DrawFramesAsync(HtmlPage page, Case drawn)
    {
        var milliseconds = new List<long>();
        try
        {
            for (int i = 0; i < drawn.Frames; i++)
            {
                await Task.Delay(drawn.PauseMilliseconds);
                double seconds = i % 8 * 0.5;
                var clock = Stopwatch.StartNew();
                using HtmlPageFrame frame = await page.RenderAsync(seconds);
                clock.Stop();
                milliseconds.Add(clock.ElapsedMilliseconds);

                string what = $"frame {i} at {seconds} s of {drawn}";
                Assert.That(clock.Elapsed, Is.LessThan(s_slowest), $"{what} took {clock.ElapsedMilliseconds} ms");

                // The picture is drawn, in the one of its two colors that it has at that moment.
                (byte b, byte g, byte r, byte a) = FrameAssert.Pixel(frame, 60, 30);
                Assert.That(a, Is.EqualTo(255), $"{what}: the picture is not drawn");
                Assert.That(g, Is.LessThan(40), what);
                Assert.That((r > 215 && b < 40) || (b > 215 && r < 40), Is.True, $"{what}: the picture is B{b} G{g} R{r}");

                // And the page is at the time of the seek, which is what the frame is for.
                int left = drawn.Mode == "still" ? 0 : (int)(seconds * 40);
                FrameAssert.AssertPixel(frame, left + 10, 80, 0, 0, 255, 255);
            }
        }
        finally
        {
            TestContext.Out.WriteLine($"{drawn}: frame times (ms): {string.Join(", ", milliseconds)}");
        }
    }
}
