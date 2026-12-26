using Avalonia.Headless.NUnit;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

/// <summary>What is saved waits for the browser that draws HTML clips, which may still be downloaded.</summary>
[TestFixture]
public sealed class HtmlOutputPreparationTests
{
    [AvaloniaTest]
    public async Task Saving_the_nearest_frame_prepares_an_HTML_element_starting_on_that_frame()
    {
        TestGpu.RequireAnyDevice();
        string page = Directory.CreateTempSubdirectory("html-save-cut-").FullName;
        File.WriteAllText(Path.Combine(page, "index.html"), "<!doctype html><html><body></body></html>");
        var browser = new RecordingBrowser();
        await TestReset.ResetShellAsync();
        IHtmlPageProvider? previous = TestShell.Decoders.HtmlPages;
        TestShell.Decoders.HtmlPages = browser;
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-save-cut");
            editor.Scene.FrameRate.Value = new Rational(30, 1);
            await TestShell.AddElementAsync(
                editor, () => new HtmlClip { Source = { Value = HtmlSource.Open(page) } }, MediaTime.FromSeconds(0.1), MediaTime.FromSeconds(1));
            editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(0.09);
            HeadlessTestHelpers.Settle();
            browser.Clear();

            using Bitmap frame = await editor.Player.DrawFrameAtScale(2f);

            // Frame 3 is time zero on the page. Only the saved frame draws at twice the scale.
            Assert.That(browser.Events, Does.Contain("prepare asked"));
            Assert.That(browser.Draws.Where(draw => draw.Scale == 2f).Select(draw => draw.Seconds), Is.EqualTo(new[] { 0.0 }));
        }
        finally
        {
            TestShell.Decoders.HtmlPages = previous;
            Directory.Delete(page, recursive: true);
        }
    }

    // A frame that is saved is an output: the page it draws is not left empty for want of the browser, which is downloaded meanwhile.
    [AvaloniaTest]
    public async Task Saving_a_frame_waits_for_the_browser_before_it_draws_the_page_of_an_HTML_clip()
    {
        string page = Directory.CreateTempSubdirectory("html-save-frame-").FullName;
        File.WriteAllText(Path.Combine(page, "index.html"), "<!doctype html><html><body></body></html>");
        var browser = new RecordingBrowser();
        await TestReset.ResetShellAsync();
        IHtmlPageProvider? previous = TestShell.Decoders.HtmlPages;
        TestShell.Decoders.HtmlPages = browser;
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-save-frame");
            await TestShell.AddElementAsync(
                editor, () => new HtmlClip { Source = { Value = HtmlSource.Open(page) } }, MediaTime.Zero, MediaTime.FromSeconds(1));
            // The preview has drawn its frame by now; the saved frame is at twice the scale, which is another page of the browser.
            HeadlessTestHelpers.Settle();
            browser.Clear();

            using Bitmap frame = await editor.Player.DrawFrameAtScale(2f);

            // The preview may draw its own frame meanwhile, which does not ask the browser to get ready; the saved frame does, once, and draws
            // the page when it is.
            string[] events = browser.Events;
            int asked = Array.IndexOf(events, "prepare asked");
            int prepared = Array.IndexOf(events, "prepared");
            string said = $"The browser was asked: {string.Join(", ", events)}";
            using (Assert.EnterMultipleScope())
            {
                Assert.That(asked, Is.GreaterThanOrEqualTo(0), said);
                Assert.That(prepared, Is.GreaterThan(asked), said);
                Assert.That(Array.IndexOf(events, "drawn", prepared + 1), Is.GreaterThan(prepared), "The page is drawn once the browser is ready. " + said);
                Assert.That(events.Count(e => e == "prepare asked"), Is.EqualTo(1), said);
            }
        }
        finally
        {
            TestShell.Decoders.HtmlPages = previous;
            Directory.Delete(page, recursive: true);
        }
    }

    // The wait for a download can last a minute, and the person can seek meanwhile: the frame that is saved is still the one at the playhead
    // when it was asked for, and not the one it has moved to.
    [AvaloniaTest]
    public async Task Saving_a_frame_saves_the_time_it_was_asked_for_when_the_playhead_moves_during_the_wait_for_the_browser()
    {
        string page = Directory.CreateTempSubdirectory("html-save-frame-time-").FullName;
        File.WriteAllText(Path.Combine(page, "index.html"), "<!doctype html><html><body></body></html>");
        var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var browser = new RecordingBrowser { Download = download.Task };
        await TestReset.ResetShellAsync();
        IHtmlPageProvider? previous = TestShell.Decoders.HtmlPages;
        TestShell.Decoders.HtmlPages = browser;
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-save-frame-time");
            await TestShell.AddElementAsync(
                editor, () => new HtmlClip { Source = { Value = HtmlSource.Open(page) } }, MediaTime.Zero, MediaTime.FromSeconds(4));
            editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(1);
            HeadlessTestHelpers.Settle();
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "The playhead is where the frame is asked for.");
            browser.Clear();

            Task<Bitmap> saving = editor.Player.DrawFrameAtScale(2f);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => browser.Events.Contains("prepare asked"), message: "The saved frame did not wait for the browser.");
            // The download is under way, and the person seeks to another time.
            editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(3);
            HeadlessTestHelpers.Settle();
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(3)), "The playhead moved during the wait.");
            download.SetResult();
            using Bitmap frame = await saving;

            // The preview draws the time it moved to at its own scale; the saved frame is at twice that, on a page of its own.
            double[] saved = [.. browser.Draws.Where(draw => draw.Scale == 2f).Select(draw => draw.Seconds)];
            Assert.That(saved, Is.EqualTo(new[] { 1.0 }).Within(1e-6), "The saved frame is drawn at the time it was asked for: " + string.Join(", ", browser.Draws));
        }
        finally
        {
            TestShell.Decoders.HtmlPages = previous;
            Directory.Delete(page, recursive: true);
        }
    }

    // Draws every page as an opaque frame, and says in what order it was asked to get ready and to draw.
    private sealed class RecordingBrowser : IHtmlPageProvider
    {
        private readonly List<string> _events = [];
        private readonly List<(float Scale, double Seconds)> _draws = [];

        /// <summary>When given, getting ready for an output ends when it does, as a download that is still under way does.</summary>
        public Task? Download { get; init; }

        public bool NeedsPreparationForOutput => true;

        /// <summary>The scale and the time of each page drawn.</summary>
        public (float Scale, double Seconds)[] Draws
        {
            get
            {
                lock (_events)
                {
                    return [.. _draws];
                }
            }
        }

        public string[] Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public void Clear()
        {
            lock (_events)
            {
                _events.Clear();
                _draws.Clear();
            }
        }

        public async ValueTask PrepareForOutputAsync(CancellationToken cancellationToken)
        {
            Record("prepare asked");
            await (Download?.WaitAsync(cancellationToken) ?? Task.Delay(100, cancellationToken));
            Record("prepared");
        }

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) => new Page(request, Record);

        private void Record(string name, float scale = 0, double seconds = 0)
        {
            lock (_events)
            {
                _events.Add(name);
                if (name == "drawn")
                {
                    _draws.Add((scale, seconds));
                }
            }
        }

        private sealed class Page(HtmlPageRequest request, Action<string, float, double> record) : IHtmlPage
        {
            public bool HasFrameContract => false;

            public double? Duration => null;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken)
            {
                record("drawn", request.DeviceScaleFactor, seconds);
                var bitmap = new Bitmap(
                    (int)(request.Width * request.DeviceScaleFactor),
                    (int)(request.Height * request.DeviceScaleFactor),
                    BitmapColorType.Bgra8888,
                    BitmapAlphaType.Premul,
                    BitmapColorSpace.Srgb);
                bitmap.GetPixelSpan<uint>().Fill(0xFFFF8800u);
                return bitmap;
            }

            public void Dispose()
            {
            }
        }
    }
}
