using System.Diagnostics;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// The browser animates no picture by its own clock (#5826, #5982): an <c>&lt;img&gt;</c> of a GIF or a WebP that moves is given the picture of
/// the time of the frame, and a picture that the page holds in another way shows its first one. Each frame of such a page is drawn in the time
/// of any other, whether or not the page was left alone before it.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlAnimatedPictureCefTests
{
    // A frame of these pages takes milliseconds (more on a machine that is busy); one that stalls waits for the frame timeout.
    private static readonly TimeSpan s_frameTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan s_slowest = TimeSpan.FromSeconds(4);

    private HtmlWorkerProcess? _process;

    /// <param name="Holder">How the page holds the picture; see the page. <c>data</c> is a CSS background of a data: URL.</param>
    /// <param name="Picture">The file of the picture that the page shows.</param>
    /// <param name="Mode">What the page does: <c>seek</c> (its seek moves a box) or <c>ticker</c> (as seek, with a loop of animation frames that changes nothing).</param>
    /// <param name="PauseMilliseconds">How long the page is left alone before each frame.</param>
    /// <param name="Frames">How many frames are drawn, at times that go on in half seconds and start again after four.</param>
    public sealed record Case(string Holder, string Picture, string Mode, int PauseMilliseconds, int Frames)
    {
        public override string ToString() => $"{Holder}: {Picture}, {Mode}, {PauseMilliseconds} ms between frames";
    }

    public static IEnumerable<Case> Cases()
    {
        foreach (string holder in new[] { "img", "background", "picture", "srcset", "svg", "iframe", "data" })
        {
            // After a pause, and in a row in a page that keeps asking for animation frames.
            yield return new Case(holder, "anim.gif", "seek", 150, 6);
            yield return new Case(holder, holder == "data" ? "anim.gif" : "anim.webp", "ticker", 0, 30);
        }
    }

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
    }

    [TearDown]
    public void TearDown() => _process?.Dispose();

    [TestCaseSource(nameof(Cases))]
    public async Task A_frame_is_drawn_in_the_time_of_any_other_with_the_picture_of_its_time_or_the_first(Case drawn)
    {
        string folder = CefTestEnvironment.PageFolder("animated-picture");
        string embed = drawn.Holder == "data" ? "background" : drawn.Holder;
        string picture =
            drawn.Holder == "data"
                ? "data:image/gif;base64,"
                    + Convert.ToBase64String(File.ReadAllBytes(Path.Combine(folder, drawn.Picture)))
                : drawn.Picture;
        await using HtmlPage page = await new HtmlWorkerClient(_process!).OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = folder,
                Width = 200,
                Height = 100,
                VariablesJson = $$"""{"picture":"{{picture}}","mode":"{{drawn.Mode}}","embed":"{{embed}}"}""",
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = s_frameTimeout,
            }
        );

        var milliseconds = new List<long>();
        try
        {
            int left = 0;
            for (int i = 0; i < drawn.Frames; i++)
            {
                await Task.Delay(drawn.PauseMilliseconds);
                // Times at which the first and the second picture of the file are due in turn.
                double seconds = (i % 8 * 0.5) + (i % 2 == 0 ? 0.025 : 0.075);
                var clock = Stopwatch.StartNew();
                using HtmlPageFrame frame = await page.RenderAsync(seconds);
                clock.Stop();
                milliseconds.Add(clock.ElapsedMilliseconds);

                string what = $"frame {i} at {seconds} s of {drawn}: {string.Join("; ", frame.Warnings)}";
                Assert.That(clock.Elapsed, Is.LessThan(s_slowest), $"{what} took {clock.ElapsedMilliseconds} ms");

                // The first picture is red and the second blue. Only an <img> follows the time.
                (byte b, byte g, byte r, byte a) = FrameAssert.Pixel(frame, 60, 30);
                Assert.That(a, Is.EqualTo(255), $"{what}: the picture is not drawn");
                Assert.That(g, Is.LessThan(40), what);
                if (drawn.Holder == "img" && i % 2 == 1)
                {
                    Assert.That(b > 215 && r < 40, Is.True, $"{what}: the picture is B{b} G{g} R{r} instead of blue");
                }
                else
                {
                    Assert.That(r > 215 && b < 40, Is.True, $"{what}: the picture is B{b} G{g} R{r} instead of red");
                }

                // And the page is at the time of the seek, which is what the frame is for.
                int previous = left;
                left = (int)(seconds * 40);
                FrameAssert.AssertPixel(frame, left + 10, 80, 0, 0, 255, 255);
                FrameAssert.AssertPixel(frame, 180, 80, 0, 0, 0, 0);
                if (i > 0)
                {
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
