using System.Diagnostics;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// A page that shows a GIF or a WebP that moves is drawn in the time of any other page, whether or not the page was left alone before the
/// frame (#5826): its browser used to wait for the whole frame timeout for the first frame after a pause. An <c>&lt;img&gt;</c> of such a
/// picture is given still pictures, so the browser animates none of them and nothing is needed to get it going
/// (<c>BEUTL_CEF_STUCK_MS=0</c> turns that off). A picture that the page holds in another way the browser animates itself, and the page is
/// got going again where that leaves a frame unfinished.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlAnimatedPictureCefTests
{
    // A frame of these pages takes milliseconds (more on a machine that is busy); one that stalls waits for the frame timeout.
    private static readonly TimeSpan s_frameTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan s_slowest = TimeSpan.FromSeconds(4);

    // What the tests set for the worker, with what the runner had set before.
    private readonly Dictionary<string, string?> _environment = [];
    private HtmlWorkerProcess? _process;

    /// <param name="Picture">The file of the picture that the page shows.</param>
    /// <param name="Mode">What the page does: <c>still</c>, <c>seek</c> (its seek moves a box), <c>ticker</c> (as seek, with a loop of animation frames that changes nothing) or <c>slow</c> (as ticker, and each of its animation frames takes 300 ms).</param>
    /// <param name="PauseMilliseconds">How long the page is left alone before each frame.</param>
    /// <param name="Frames">How many frames are drawn, at times that go on in half seconds and start again after four.</param>
    /// <param name="Backdrop">Whether the frames are drawn over a picture of what is behind the page, as the clips of a page are that blend with it.</param>
    /// <param name="Embed">How the page holds the picture; see the page.</param>
    public sealed record Case(string Picture, string Mode, int PauseMilliseconds, int Frames, bool Backdrop = false, string Embed = "img")
    {
        public override string ToString()
            => $"{(Embed == "img" ? "" : Embed + ": ")}{Picture}, {Mode}, {PauseMilliseconds} ms between frames{(Backdrop ? ", over a backdrop" : "")}";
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

            // The picture that a render over a backdrop shows is taken away after the frame, which is a change of the page.
            foreach (int pause in new[] { 150, 400 })
            {
                yield return new Case(picture, "seek", pause, 8, Backdrop: true);
            }
        }

        // Frames in a row stalled only now and then, and a page with a loop of animation frames stalled whatever was done between them.
        yield return new Case("anim.webp", "still", 0, 30);
        yield return new Case("anim.webp", "seek", 0, 30);
        yield return new Case("anim.webp", "seek", 0, 30, Backdrop: true);
        yield return new Case("anim.webp", "ticker", 150, 8);
    }

    public static IEnumerable<Case> AnimatedByTheBrowser()
    {
        foreach (string embed in new[] { "background", "picture", "srcset", "svg", "iframe" })
        {
            yield return new Case("anim.webp", "seek", 400, 6, Embed: embed);
            yield return new Case("anim.gif", "ticker", 150, 6, Embed: embed);
        }
    }

    [TearDown]
    public void TearDown()
    {
        _process?.Dispose();
        _process = null;
        foreach ((string name, string? value) in _environment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        _environment.Clear();
    }

    [TestCaseSource(nameof(Cases))]
    public async Task A_frame_after_a_pause_is_drawn_in_the_time_of_any_other_with_nothing_to_get_it_going(Case drawn)
    {
        await using HtmlPage page = await OpenAsync(drawn, stuckAfter: "0");
        await DrawFramesAsync(page, drawn);
    }

    [TestCaseSource(nameof(AnimatedByTheBrowser))]
    public async Task A_picture_that_the_browser_animates_does_not_keep_a_frame_waiting(Case drawn)
    {
        await using HtmlPage page = await OpenAsync(drawn, stuckAfter: null);
        await DrawFramesAsync(page, drawn);
    }

    [Test]
    public async Task A_page_that_keeps_asking_for_animation_frames_is_got_going_again_where_its_browser_is_stuck()
    {
        // Its browser has a frame for the page at every begin frame, and is stuck by the first one after a pause that is due for the picture.
        var drawn = new Case("anim.webp", "ticker", 150, 6, Embed: "background");
        await using HtmlPage page = await OpenAsync(drawn, stuckAfter: null, trace: true);
        List<string> warnings = await DrawFramesAsync(page, drawn);
        Assert.That(warnings, Has.Some.Contain("hidden and shown again"), "no frame was stuck, so nothing was tested");
    }

    [TestCase(false)]
    [TestCase(true, IncludePlatform = "Win")]
    public async Task A_page_that_is_busy_with_a_script_is_not_taken_for_one_that_is_stuck(bool withoutBootstrap)
    {
        // A frame that takes 600 ms is a slow one: the page is running a script of its own, which does not answer the worker's call, and
        // hiding the browser and showing it again would start the frame again. The picture changes every ten seconds, so that nothing but
        // the page's own slowness is to be told from a frame that is stuck.
        var drawn = new Case("slow.gif", "slow", 150, 5);
        await using HtmlPage page = await OpenAsync(drawn, stuckAfter: null, trace: true, withoutBootstrap: withoutBootstrap);
        var restarts = new List<int>();
        for (int i = 0; i < drawn.Frames; i++)
        {
            await Task.Delay(drawn.PauseMilliseconds);
            using HtmlPageFrame frame = await page.RenderAsync(i * 0.5);
            FrameAssert.AssertPixel(frame, i * 20 + 10, 80, 0, 0, 255, 255);
            restarts.Add(frame.Warnings.Count(x => x.Contains("hidden and shown again", StringComparison.Ordinal)));
        }

        TestContext.Out.WriteLine($"{drawn}: restarts in each of the frames: {string.Join(", ", restarts)}");
        Assert.That(restarts, Has.All.EqualTo(0), $"restarts in each of the frames: {string.Join(", ", restarts)}");
    }

    private async Task<HtmlPage> OpenAsync(Case drawn, string? stuckAfter, bool trace = false, bool withoutBootstrap = false)
    {
        // What the runner set is put back by the teardown, whether or not the test is skipped for want of a renderer.
        Remember("BEUTL_CEF_STUCK_MS");
        Remember("BEUTL_CEF_TRACE");
        CefTestEnvironment.RequireRenderer();
        // The worker reads them when it starts.
        Environment.SetEnvironmentVariable("BEUTL_CEF_STUCK_MS", stuckAfter);
        Environment.SetEnvironmentVariable("BEUTL_CEF_TRACE", trace ? "1" : null);
        // A missing host library makes the worker start its own executable for the renderer on Windows.
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory, hostLibrary: withoutBootstrap ? "" : null);
        return await new HtmlWorkerClient(_process).OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = CefTestEnvironment.PageFolder("animated-picture"),
            Width = 200,
            Height = 100,
            VariablesJson = $$"""{"picture":"{{drawn.Picture}}","mode":"{{drawn.Mode}}","embed":"{{drawn.Embed}}"}""",
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = s_frameTimeout,
        });
    }

    private void Remember(string name)
    {
        _environment.TryAdd(name, Environment.GetEnvironmentVariable(name));
    }

    private static async Task<HtmlPageFrame> RenderAsync(HtmlPage page, double seconds, Case drawn)
    {
        if (!drawn.Backdrop)
        {
            return await page.RenderAsync(seconds);
        }

        // Nothing behind the page: what the page draws is what is read, but the render is the one that puts a picture in the page and
        // takes it away.
        byte[] nothing = new byte[page.PixelWidth * page.PixelHeight * 4];
        return await page.RenderOverAsync(seconds, null, HtmlClipSet.PageOnly, nothing, requirePixels: true, CancellationToken.None);
    }

    // Draws the frames, and says what they reported.
    private static async Task<List<string>> DrawFramesAsync(HtmlPage page, Case drawn)
    {
        var milliseconds = new List<long>();
        var warnings = new List<string>();
        try
        {
            for (int i = 0; i < drawn.Frames; i++)
            {
                await Task.Delay(drawn.PauseMilliseconds);
                double seconds = i % 8 * 0.5;
                var clock = Stopwatch.StartNew();
                using HtmlPageFrame frame = await RenderAsync(page, seconds, drawn);
                clock.Stop();
                milliseconds.Add(clock.ElapsedMilliseconds);
                warnings.AddRange(frame.Warnings);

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
                FrameAssert.AssertPixel(frame, 180, 80, 0, 0, 0, 0);
                if (i > 0 && drawn.Mode != "still")
                {
                    int previous = (i - 1) % 8 * 20;
                    FrameAssert.AssertPixel(frame, previous + 10, 80, 0, 0, 0, 0);
                }
            }
        }
        finally
        {
            TestContext.Out.WriteLine($"{drawn}: frame times (ms): {string.Join(", ", milliseconds)}");
        }

        return warnings;
    }
}
