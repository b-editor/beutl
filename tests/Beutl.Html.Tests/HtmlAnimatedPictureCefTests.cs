using System.Diagnostics;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// A page that shows a GIF or a WebP that moves is drawn in the time of any other page, whether or not the page was left alone before the
/// frame (#5826): its browser used to wait for the whole frame timeout for the first frame after a pause. What keeps the browser from
/// getting stuck, and what gets it going again where it is stuck anyway, are tested apart, with <c>BEUTL_CEF_STUCK_MS=0</c> turning the
/// second off for the first. Only a page that shows such a picture gets the begin frame, the waits and the restart: every other page is
/// drawn as it always was, except that a request for its frame also waits 25 ms first (#5881).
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
    public sealed record Case(string Picture, string Mode, int PauseMilliseconds, int Frames, bool Backdrop = false)
    {
        public override string ToString() => $"{Picture}, {Mode}, {PauseMilliseconds} ms between frames{(Backdrop ? ", over a backdrop" : "")}";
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

        // Frames in a row stalled only now and then.
        yield return new Case("anim.webp", "still", 0, 30);
        yield return new Case("anim.webp", "seek", 0, 30);
        yield return new Case("anim.webp", "seek", 0, 30, Backdrop: true);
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

    [Test]
    public async Task A_page_that_keeps_asking_for_animation_frames_is_got_going_again_where_its_browser_is_stuck()
    {
        // Its browser has a frame for the page at every begin frame, and is stuck by the first one after a pause that is due for the picture.
        var drawn = new Case("anim.webp", "ticker", 150, 6);
        await using HtmlPage page = await OpenAsync(drawn, stuckAfter: null);
        await DrawFramesAsync(page, drawn);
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

    [TestCase("anim.webp", true)]
    [TestCase("anim.gif", true)]
    [TestCase("still.webp", false)]
    public async Task Only_a_page_that_shows_a_picture_that_moves_is_given_a_begin_frame_after_its_frame(string picture, bool moves)
    {
        var drawn = new Case(picture, "seek", 0, 3);
        await using HtmlPage page = await OpenAsync(drawn, stuckAfter: null, trace: true);
        await AssertBeginFramesAfterFramesAsync(page, drawn.ToString(), drawn.Frames, moves);
    }

    [Test]
    public async Task A_page_that_shows_no_picture_is_given_no_begin_frame_after_its_frame()
    {
        await using HtmlPage page = await OpenAsync("seek-box", variablesJson: null, stuckAfter: null, trace: true);
        await AssertBeginFramesAfterFramesAsync(page, "seek-box", 3, expected: false);
    }

    // The worker leaves a moment after a frame that it took before it sends the begin frame that follows (PageSession.PrepareNextFrameAsync), and
    // the render after it leaves one before it asks for its pixels, and the worker closes a page without waiting for a render that is under
    // way. A page that is closed in one of those waits has no browser to send to when the wait is over: a render that sends all the same fails
    // in the worker, with a null reference where the browser's host was. The waits are held for two seconds (BEUTL_CEF_FRAME_GAP_MS) so that
    // the page is closed in them: in the wait after the first frame, and in the one that the second render makes.
    [TestCase(1)]
    [TestCase(2)]
    public async Task A_page_that_is_closed_while_its_render_waits_leaves_the_render_and_the_worker_as_they_should_be(int render)
    {
        Remember("BEUTL_CEF_FRAME_GAP_MS");
        Environment.SetEnvironmentVariable("BEUTL_CEF_FRAME_GAP_MS", "2000");
        HtmlPage page = await OpenAsync(new Case("anim.webp", "still", 0, 1), stuckAfter: null);
        HtmlWorkerProcess process = _process!;
        int generation = process.Generation;
        Exception? ended = null;
        try
        {
            if (render == 2)
            {
                // Ends after its own wait; the begin frame that it sends is what the second render waits for.
                using HtmlPageFrame first = await page.RenderAsync(0);
            }

            Task<HtmlPageFrame> waiting = page.RenderAsync(0.5);
            // The frame of a page like this one is taken within milliseconds, and the render is in its wait for the rest of the two seconds.
            await Task.Delay(800);
            await page.DisposeAsync();
            try
            {
                using HtmlPageFrame frame = await waiting;
            }
            catch (Exception ex)
            {
                ended = ex;
            }
        }
        finally
        {
            await page.DisposeAsync();
        }

        // A render that is under way when its page is closed ends as that says: the worker drew the frame, and this side cannot read it from
        // the buffer that went with the page; or the worker says that the render was canceled, as a close says to every wait of the page.
        // What it never ends with is a failure of its own.
        bool asAClosedPageSaysIt = ended is null or ObjectDisposedException
                                   || (ended is HtmlRenderException
                                       && (ended.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase)
                                           || ended.Message.Contains("closed", StringComparison.OrdinalIgnoreCase)));
        Assert.That(asAClosedPageSaysIt, Is.True, $"the render ended with {ended}");
        Assert.That(process.IsRunning, Is.True, "the worker ended");
        Assert.That(process.Generation, Is.EqualTo(generation), "the worker was started again");

        // And it draws another page, one that has no wait to be held in.
        await using HtmlPage other = await new HtmlWorkerClient(process).OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = CefTestEnvironment.PageFolder("seek-box"),
            Width = 200,
            Height = 100,
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = s_frameTimeout,
        });
        using HtmlPageFrame drawn = await other.RenderAsync(0.5);
        Assert.That(drawn.PixelWidth, Is.EqualTo(200));
        Assert.That(process.Generation, Is.EqualTo(generation), "the worker was started again to draw it");
    }

    private Task<HtmlPage> OpenAsync(Case drawn, string? stuckAfter, bool trace = false, bool withoutBootstrap = false)
        => OpenAsync("animated-picture", $$"""{"picture":"{{drawn.Picture}}","mode":"{{drawn.Mode}}"}""", stuckAfter, trace, withoutBootstrap);

    private async Task<HtmlPage> OpenAsync(string folder, string? variablesJson, string? stuckAfter, bool trace, bool withoutBootstrap = false)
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
            RootDirectory = CefTestEnvironment.PageFolder(folder),
            Width = 200,
            Height = 100,
            VariablesJson = variablesJson,
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = s_frameTimeout,
        });
    }

    private void Remember(string name)
    {
        _environment.TryAdd(name, Environment.GetEnvironmentVariable(name));
    }

    // The worker says in the warnings of a frame (it is asked to by BEUTL_CEF_TRACE) that it sent the begin frame that follows it.
    private static async Task AssertBeginFramesAfterFramesAsync(HtmlPage page, string what, int frames, bool expected)
    {
        for (int i = 0; i < frames; i++)
        {
            using HtmlPageFrame frame = await page.RenderAsync(i * 0.5);
            bool given = frame.Warnings.Any(x => x.Contains("a begin frame follows the frame", StringComparison.Ordinal));
            Assert.That(given, Is.EqualTo(expected), $"frame {i} of {what}");
        }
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
                using HtmlPageFrame frame = await RenderAsync(page, seconds, drawn);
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
    }
}
