using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Graphics;
using Beutl.Html;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Rendering;

/// <summary>What a render tells an agent about an HTML clip: that the host has a browser for it, and why a page was not drawn.</summary>
public sealed class HtmlClipStillTests
{
    [Test]
    public void The_headless_host_registers_the_browser_that_draws_html_clips()
    {
        var decoders = new DecoderRegistry(new());

        DecoderRegistration.EnsureRegistered(decoders);
        IHtmlPageProvider? first = decoders.HtmlPages;
        DecoderRegistration.EnsureRegistered(decoders);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.TypeOf<CefHtmlPageProvider>());
            Assert.That(decoders.HtmlPages, Is.SameAs(first), "Registering twice keeps the browser that is there.");
        });
    }

    [Test]
    public async Task A_page_that_could_not_be_drawn_is_a_warning_of_the_render_and_the_frame_is_empty()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser(failure: new HtmlPageException("The renderer stopped.")) };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip);

        RenderStillResponse response = await new StillRenderer(decoders).RenderAsync(
            scene, MediaTime.Zero, Path.Combine(dir, "still.png"), 1, CancellationToken.None, TestFonts.Manager);

        Assert.Multiple(() =>
        {
            Assert.That(response.Warnings, Has.Some.Contain($"HTML clip {clip.Id.Value} could not draw its page: The renderer stopped."));
            Assert.That(clip.RenderError, Is.EqualTo("The renderer stopped."));
            Assert.That(response.VisibilityAnalysis!.VisiblePixels, Is.Zero);
        });
    }

    // A clip reports why it failed when it is drawn and says nothing when it is not, so what it reported last is not this render's.
    [TestCase(false, TestName = "A_disabled_clip_does_not_report_the_failure_of_an_earlier_still")]
    [TestCase(true, TestName = "A_clip_outside_the_rendered_time_does_not_report_the_failure_of_an_earlier_still")]
    public async Task A_clip_the_render_does_not_draw_does_not_report_the_failure_of_an_earlier_render(bool outsideItsElement)
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser(failure: new HtmlPageException("The renderer stopped.")) };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip, elementSeconds: 0.5);
        var renderer = new StillRenderer(decoders);

        RenderStillResponse drawn = await renderer.RenderAsync(
            scene, MediaTime.Zero, Path.Combine(dir, "first.png"), 1, CancellationToken.None, TestFonts.Manager);
        MediaTime later = MediaTime.Zero;
        if (outsideItsElement)
        {
            later = MediaTime.FromSeconds(0.75);
        }
        else
        {
            clip.IsEnabled.Value = false;
        }

        RenderStillResponse skipped = await renderer.RenderAsync(
            scene, later, Path.Combine(dir, "second.png"), 1, CancellationToken.None, TestFonts.Manager);

        Assert.Multiple(() =>
        {
            Assert.That(drawn.Warnings, Has.Some.Contain("could not draw its page: The renderer stopped."));
            Assert.That(skipped.Warnings.Where(w => w.StartsWith("HTML clip")), Is.Empty);
            Assert.That(clip.RenderError, Is.Null);
        });
    }

    [Test]
    public async Task A_frame_of_a_storyboard_reports_only_the_clips_it_drew()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser(failure: new HtmlPageException("The renderer stopped.")) };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip, elementSeconds: 0.5);
        var renderer = new StillRenderer(decoders);

        using RenderedFrameAnalysis inside = await renderer.RenderFrameAnalysisAsync(
            scene, MediaTime.Zero, 1f, CancellationToken.None, TestFonts.Manager);
        using RenderedFrameAnalysis outside = await renderer.RenderFrameAnalysisAsync(
            scene, MediaTime.FromSeconds(0.75), 1f, CancellationToken.None, TestFonts.Manager);

        Assert.Multiple(() =>
        {
            Assert.That(inside.Warnings, Has.Some.Contain("could not draw its page: The renderer stopped."));
            Assert.That(outside.Warnings.Where(w => w.StartsWith("HTML clip")), Is.Empty);
        });
    }

    [Test]
    public async Task An_export_reports_the_page_it_could_not_draw_once_and_not_a_clip_it_did_not_draw()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser(failure: new HtmlPageException("The renderer stopped.")) };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip);
        scene.Duration.Value = MediaTime.FromSeconds(0.1);
        // Reads every frame, as an encoder does, and writes a file for the export to publish.
        var encoder = new DelegateEncoder(".html-warnings", async (controller, frames, _, token) =>
        {
            for (long frame = 0; frame < frames.FrameCount; frame++)
            {
                using Bitmap? bitmap = await frames.ReadNextFrame();
            }

            await File.WriteAllTextAsync(controller.OutputFile, "encoded", token);
        }, audioEnabled: false);
        var exporter = new VideoExporter(new EncoderRegistration(encoder), decoders);

        ExportVideoResponse drawn = await exporter.ExportAsync(
            scene, Path.Combine(dir, "first.html-warnings"), new Rational(30, 1), 44100, 1, CancellationToken.None, TestFonts.Manager);
        clip.IsEnabled.Value = false;
        ExportVideoResponse skipped = await exporter.ExportAsync(
            scene, Path.Combine(dir, "second.html-warnings"), new Rational(30, 1), 44100, 1, CancellationToken.None, TestFonts.Manager);

        Assert.Multiple(() =>
        {
            Assert.That(drawn.Frames, Is.EqualTo(3));
            Assert.That(drawn.Warnings.Count(w => w.Contains("could not draw its page: The renderer stopped.")), Is.EqualTo(1));
            Assert.That(skipped.Warnings.Where(w => w.StartsWith("HTML clip")), Is.Empty);
        });
    }

    [Test]
    public async Task A_page_that_is_drawn_is_in_the_still_without_a_warning()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser() };
        Scene scene = CreateScene(dir, CreateClip(dir));
        string output = Path.Combine(dir, "still.png");

        RenderStillResponse response = await new StillRenderer(decoders).RenderAsync(
            scene, MediaTime.Zero, output, 1, CancellationToken.None, TestFonts.Manager);

        using SKBitmap decoded = SKBitmap.Decode(output);
        SKColor center = decoded.GetPixel(80, 45);
        Assert.Multiple(() =>
        {
            Assert.That(response.Warnings.Where(w => w.StartsWith("HTML clip")), Is.Empty);
            Assert.That((center.Red, center.Green, center.Blue, center.Alpha), Is.EqualTo(((byte)255, (byte)0, (byte)0, (byte)255)));
        });
    }

    [Test]
    public async Task A_host_without_a_browser_says_so_in_the_render()
    {
        string dir = TestWorkspace.CreateDirectory();
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip);

        RenderStillResponse response = await new StillRenderer(new DecoderRegistry(new())).RenderAsync(
            scene, MediaTime.Zero, Path.Combine(dir, "still.png"), 1, CancellationToken.None, TestFonts.Manager);

        Assert.That(response.Warnings, Has.Some.Contain("no browser"));
    }

    [Test]
    public async Task A_render_that_waited_for_the_download_of_CEF_says_so_once()
    {
        string dir = TestWorkspace.CreateDirectory();
        var policy = new SummarizingPolicy("CEF was downloaded (298 MB) and installed in 41 s.");
        var decoders = new DecoderRegistry(new()) { HtmlPages = new CefHtmlPageProvider(policy) };
        var scene = new Scene(160, 90, "empty")
        {
            Duration = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
        };
        var renderer = new StillRenderer(decoders);

        RenderStillResponse first = await renderer.RenderAsync(
            scene, MediaTime.Zero, Path.Combine(dir, "first.png"), 1, CancellationToken.None, TestFonts.Manager);
        RenderStillResponse second = await renderer.RenderAsync(
            scene, MediaTime.Zero, Path.Combine(dir, "second.png"), 1, CancellationToken.None, TestFonts.Manager);

        Assert.Multiple(() =>
        {
            Assert.That(first.Warnings, Has.Some.EqualTo("CEF was downloaded (298 MB) and installed in 41 s."));
            Assert.That(second.Warnings, Has.None.Contain("CEF was downloaded"));
        });
    }

    private sealed class SummarizingPolicy(string summary) : ICefInstallPolicy
    {
        private string? _summary = summary;

        public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
        {
            failure = "not used";
            return false;
        }

        public string? TakeInstallSummary() => Interlocked.Exchange(ref _summary, null);
    }

    private static HtmlClip CreateClip(string dir)
    {
        string page = Path.Combine(dir, "page");
        Directory.CreateDirectory(page);
        File.WriteAllText(Path.Combine(page, "index.html"), "<html></html>");
        return new HtmlClip { Source = { Value = HtmlSource.Open(page) } };
    }

    private static Scene CreateScene(string dir, HtmlClip clip, double elementSeconds = 1)
    {
        var scene = new Scene(160, 90, "still")
        {
            Duration = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
        };
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(elementSeconds) },
            Uri = new Uri(Path.Combine(dir, "element.belm")),
        };
        element.AddObject(clip);
        scene.Children.Add(element);
        return scene;
    }

    // A browser that draws every page as a red frame, or fails.
    private sealed class FakeBrowser(HtmlPageException? failure = null) : IHtmlPageProvider
    {
        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) => new Page(request, failure);

        private sealed class Page(HtmlPageRequest request, HtmlPageException? failure) : IHtmlPage
        {
            public bool HasFrameContract => true;

            public double? Duration => 1;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken)
            {
                if (failure is not null)
                {
                    throw failure;
                }

                int width = (int)(request.Width * request.DeviceScaleFactor);
                int height = (int)(request.Height * request.DeviceScaleFactor);
                var bitmap = new Bitmap(width, height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
                bitmap.GetPixelSpan<uint>().Fill(0xFFFF0000u);
                return bitmap;
            }

            public void Dispose()
            {
            }
        }
    }
}
