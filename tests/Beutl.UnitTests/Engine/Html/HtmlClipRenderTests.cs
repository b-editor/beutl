using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// The clip as the scene draws it, with a browser that is a fake: where its pixels land, what stays transparent, and what
/// the clip does when the page fails.
/// </summary>
[TestFixture]
public sealed class HtmlClipRenderTests
{
    private const int FrameWidth = 64;
    private const int FrameHeight = 48;
    private const double ElementStart = 2;

    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "beutl-html-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "index.html"), "<html></html>");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void The_page_is_drawn_at_the_time_of_the_element()
    {
        var provider = new FakeHtmlPageProvider { Duration = 5 };
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap atStart = RenderFrame(renderer, 0);
            using Bitmap later = RenderFrame(renderer, 0.5);
            using Bitmap last = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                AssertNear(Pixel(atStart, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0), 40, 0));
                AssertNear(Pixel(later, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
                AssertNear(Pixel(last, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(1), 40, 0));
                Assert.That(provider.Renders.Select(r => r.Seconds), Is.EqualTo(new[] { 0.0, 0.5, 1.0 }).Within(1e-9));
            }
        });
    }

    [Test]
    public void What_the_page_leaves_empty_stays_transparent()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer, 0.5);

            using (Assert.EnterMultipleScope())
            {
                // The picture is resampled with a filter that carries a little of an edge to the pixel beside it.
                Assert.That(Pixel(frame, 29, 0).A, Is.EqualTo(255));
                Assert.That(Pixel(frame, 34, 0).A, Is.Zero);
                Assert.That(Pixel(frame, 63, 47).A, Is.Zero);
                Assert.That(Pixel(frame, 56, 24), Is.EqualTo(Color.FromArgb(0, 0, 0, 0)));
            }
        });
    }

    [Test]
    public void The_page_is_laid_out_at_the_scene_size_unless_the_clip_has_a_size_of_its_own()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0).Dispose();
            clip.Width.Value = 32;
            clip.Height.Value = 16;
            RenderFrame(renderer, 0).Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.Opened, Has.Count.EqualTo(2));
                Assert.That((provider.Opened[0].Width, provider.Opened[0].Height), Is.EqualTo((FrameWidth, FrameHeight)));
                Assert.That((provider.Opened[1].Width, provider.Opened[1].Height), Is.EqualTo((32, 16)));
                Assert.That(provider.Opened[0].EntryFile, Is.EqualTo("index.html"));
                Assert.That(provider.Opened[0].Folder, Is.EqualTo(_folder));
            }
        });
    }

    [Test]
    public void A_larger_output_asks_the_page_for_more_pixels_per_pixel_of_the_page()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer, 0.5);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.Opened[0].DeviceScaleFactor, Is.EqualTo(2f));
                Assert.That((provider.Opened[0].Width, provider.Opened[0].Height), Is.EqualTo((FrameWidth, FrameHeight)));
                Assert.That(frame.Width, Is.EqualTo(FrameWidth * 2));
                AssertNear(Pixel(frame, 16, 48), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
                Assert.That(Pixel(frame, 100, 48).A, Is.Zero);
            }
        }, renderScale: 2f);
    }

    [Test]
    public void A_page_that_fails_leaves_the_frame_empty_and_the_next_frame_is_drawn_again()
    {
        int attempts = 0;
        var provider = new FakeHtmlPageProvider
        {
            RenderFailure = (_, _) => ++attempts == 2 ? new HtmlPageException("The renderer stopped.") : null,
        };
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap good = RenderFrame(renderer, 0.5);
            string? beforeFailure = clip.RenderError;
            using Bitmap failed = RenderFrame(renderer, 1);
            string? afterFailure = clip.RenderError;
            using Bitmap recovered = RenderFrame(renderer, 1.5);

            using (Assert.EnterMultipleScope())
            {
                AssertNear(Pixel(good, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
                Assert.That(beforeFailure, Is.Null);
                Assert.That(Pixel(failed, 8, 24).A, Is.Zero, "A frame that could not be drawn is empty.");
                Assert.That(afterFailure, Is.EqualTo("The renderer stopped."));
                AssertNear(Pixel(recovered, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(1.5), 40, 0));
                Assert.That(clip.RenderError, Is.Null, "A clip that draws again no longer reports the failure.");
                Assert.That(provider.Opened, Has.Count.EqualTo(2), "The page was opened again after the failure.");
            }
        });
    }

    [Test]
    public void Without_a_browser_the_clip_draws_nothing_and_says_why()
    {
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider: null, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer, 0.5);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pixel(frame, 8, 24).A, Is.Zero);
                Assert.That(clip.RenderError, Does.Contain("no browser"));
            }
        });
    }

    [Test]
    public void A_page_that_is_not_there_draws_nothing_and_says_why()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip clip = CreateClip();
        File.Delete(Path.Combine(_folder, "index.html"));

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer, 0.5);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pixel(frame, 8, 24).A, Is.Zero);
                Assert.That(clip.RenderError, Does.Contain("not there"));
                Assert.That(provider.Opened, Is.Empty);
            }
        });
    }

    [Test]
    public void Clips_of_one_page_at_one_size_share_the_open_page()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip first = CreateClip();
        HtmlClip second = CreateClip();

        WithRenderer(first, provider, renderer =>
        {
            RenderFrame(renderer, 0.5).Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.Opened, Has.Count.EqualTo(1));
                Assert.That(provider.RenderCount, Is.EqualTo(1), "The second clip is at the same frame, which is kept.");
            }
        }, extra: second);
    }

    [Test]
    public void A_variable_that_changes_is_handed_to_the_page_with_its_frame()
    {
        var provider = new FakeHtmlPageProvider { Duration = 5 };
        HtmlClip clip = CreateClip();
        var size = new HtmlNumberVariable { Name = { Value = "size" }, Value = { Value = 1f } };
        clip.Variables.Add(size);

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0.5).Dispose();
            size.Value.Value = 2f;
            RenderFrame(renderer, 0.5).Dispose();

            Assert.That(provider.Renders.Select(r => r.Variables), Is.EqualTo(new[] { "{\"size\":1}", "{\"size\":2}" }));
        });
    }

    private HtmlClip CreateClip() => new() { Source = { Value = HtmlSource.Open(_folder) } };

    private static void WithRenderer(
        HtmlClip clip, FakeHtmlPageProvider? provider, Action<SceneRenderer> run, float renderScale = 1f, HtmlClip? extra = null)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            // Under an application, as in the editor: the clip takes the element's time range only once the tree is attached.
            var project = new Project();
            var application = new BeutlApplication { Projects = { project } };
            var scene = new Scene(FrameWidth, FrameHeight, "HTML");
            project.Items.Add(scene);
            AddElement(scene, clip, 0);
            if (extra is not null)
            {
                AddElement(scene, extra, 1);
            }

            var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };
            using var renderer = new SceneRenderer(scene, new SceneRenderServices(TestFonts.Manager, decoders), RenderIntent.Preview, renderScale);
            run(renderer);
            application.Projects.Clear();
        });
    }

    private static void AddElement(Scene scene, Drawable content, int zIndex)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(ElementStart) },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = zIndex },
        };
        element.AddObject(content);
        scene.Children.Add(element);
    }

    private static Bitmap RenderFrame(SceneRenderer renderer, double localTime)
    {
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(ElementStart + localTime)));
        using Bitmap frame = renderer.Snapshot();
        return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
    }

    // The scene composes in linear light and converts back, which leaves the colors a step off.
    private static void AssertNear(Color actual, Color expected, int tolerance = 2)
    {
        Assert.That(
            Math.Abs(actual.A - expected.A) <= tolerance && Math.Abs(actual.R - expected.R) <= tolerance
            && Math.Abs(actual.G - expected.G) <= tolerance && Math.Abs(actual.B - expected.B) <= tolerance,
            $"Expected {expected} (within {tolerance}) but was {actual}");
    }

    private static Color Pixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetRow<Bgra8888>(y)[x];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }
}
