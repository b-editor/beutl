using Beutl.Configuration;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// A composition on a flat timeline, with a real browser: each clip is drawn alone by the page, at its own time, and the layers of
/// the timeline decide which is in front.
/// </summary>
/// <remarks>
/// The page <c>composition</c> is 400 by 200 pixels: a blue bar under everything that is not a clip; <c>a</c> (red, 0 to 2 s),
/// <c>b</c> (green, 1 to 3 s, over <c>a</c>), <c>c</c> (white, 2 to 3 s) and <c>logo</c> (yellow, the whole length).
/// </remarks>
[TestFixture]
[NonParallelizable]
public sealed class HtmlCompositionCefTests
{
    private const int Width = 400;
    private const int Height = 200;

    private HtmlWorkerProcess _process = null!;
    private CefHtmlPageProvider _provider = null!;
    private DecoderRegistry _decoders = null!;
    private string _scratch = null!;
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _provider = new CefHtmlPageProvider(client: new HtmlWorkerClient(_process));
        _decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = _provider };
        _scratch = Path.Combine(Path.GetTempPath(), "beutl-html-composition-" + Guid.NewGuid().ToString("N"));
        _folder = CefTestEnvironment.CopyPage("composition", Path.Combine(_scratch, "page"));
    }

    [TearDown]
    public void TearDown()
    {
        _process?.Dispose();
        if (_scratch is not null && Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    [Test]
    public void The_page_draws_one_clip_and_leaves_the_others_out()
    {
        using IHtmlPage page = _provider.Open(
            new HtmlPageRequest(_folder, "index.html", Width, Height),
            CancellationToken.None
        );

        using Bitmap whole = page.Render(1.5, null, clipId: null, CancellationToken.None);
        using Bitmap a = page.Render(1.5, null, "a", CancellationToken.None);
        using Bitmap b = page.Render(1.5, null, "b", CancellationToken.None);
        using Bitmap background = page.Render(1.5, null, string.Empty, CancellationToken.None);
        using Bitmap unknown = page.Render(1.5, null, "nothing-here", CancellationToken.None);
        using Bitmap againWhole = page.Render(1.5, null, clipId: null, CancellationToken.None);
        SaveIfRequested(whole, "page-whole");
        SaveIfRequested(a, "page-clip-a");
        SaveIfRequested(b, "page-clip-b");
        SaveIfRequested(background, "page-without-clips");

        using (Assert.EnterMultipleScope())
        {
            // The whole page, as it is: b is above a, and the rest is there.
            AssertColor(whole, 25, 25, 255, 0, 0);
            AssertColor(whole, 75, 75, 0, 255, 0);
            AssertColor(whole, 125, 125, 0, 255, 0);
            AssertColor(whole, 225, 25, 255, 255, 0);
            AssertColor(whole, 200, 175, 0, 0, 255);
            AssertEmpty(whole, 350, 25);

            // a alone: nothing of b, the logo or the bar.
            AssertColor(a, 25, 25, 255, 0, 0);
            AssertColor(a, 75, 75, 255, 0, 0);
            AssertEmpty(a, 125, 125);
            AssertEmpty(a, 225, 25);
            AssertEmpty(a, 200, 175);

            AssertEmpty(b, 25, 25);
            AssertColor(b, 75, 75, 0, 255, 0);
            AssertColor(b, 125, 125, 0, 255, 0);
            AssertEmpty(b, 225, 25);

            // The page without its clips: what is left of it.
            AssertColor(background, 200, 175, 0, 0, 255);
            AssertEmpty(background, 25, 25);
            AssertEmpty(background, 125, 125);
            AssertEmpty(background, 225, 25);

            // A clip that is not there leaves nothing of the page to draw.
            AssertEmpty(unknown, 200, 175);
            AssertEmpty(unknown, 25, 25);

            // The style that hid the clips is taken away for a frame of the whole page.
            AssertColor(againWhole, 25, 25, 255, 0, 0);
            AssertColor(againWhole, 225, 25, 255, 255, 0);
        }
    }

    [Test]
    public void A_clip_is_there_in_its_window_and_only_in_it_because_the_page_says_so()
    {
        using IHtmlPage page = _provider.Open(
            new HtmlPageRequest(_folder, "index.html", Width, Height),
            CancellationToken.None
        );

        using Bitmap cAtTwoAndAHalf = page.Render(2.5, null, "c", CancellationToken.None);
        using Bitmap cAtOne = page.Render(1, null, "c", CancellationToken.None);
        using Bitmap aAtTwoAndAHalf = page.Render(2.5, null, "a", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            AssertColor(cAtTwoAndAHalf, 350, 25, 255, 255, 255);
            AssertEmpty(cAtTwoAndAHalf, 125, 125);
            AssertEmpty(cAtOne, 350, 25);
            AssertEmpty(aAtTwoAndAHalf, 25, 25);
        }
    }

    [Test]
    public void The_clips_of_a_composition_are_drawn_each_at_its_own_time_and_the_layers_say_which_is_in_front()
    {
        string file = Path.Combine(_folder, "index.html");
        Render(
            scene =>
                HtmlCompositionImporter.Add(
                    scene,
                    HtmlCompositionImporter.Prepare(file),
                    e => new Uri(Path.Combine(_scratch, e.Id.Value.ToString("N") + ".belm")),
                    autoAdjustDuration: true
                ),
            (scene, renderer) =>
            {
                Element Named(string name) => scene.Children.Single(e => e.Name.Value == name);

                using Bitmap start = RenderAt(renderer, 0.5);
                using Bitmap together = RenderAt(renderer, 1.5);
                using Bitmap late = RenderAt(renderer, 2.5);

                // The layers follow the paint order of the page: a under b under c under the logo, over the page itself.
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(Named("index").ZIndex.Value, Is.Zero);
                    Assert.That(Named("a").ZIndex.Value, Is.EqualTo(2));
                    Assert.That(Named("b").ZIndex.Value, Is.EqualTo(3));
                    Assert.That(Named("c").ZIndex.Value, Is.EqualTo(4));
                    Assert.That(Named("logo").ZIndex.Value, Is.EqualTo(5));

                    // 0.5 s: a, the logo and the page.
                    AssertColor(start, 25, 25, 255, 0, 0);
                    AssertEmpty(start, 125, 125);
                    AssertColor(start, 225, 25, 255, 255, 0);
                    AssertColor(start, 200, 175, 0, 0, 255);
                    AssertEmpty(start, 350, 25);

                    // 1.5 s: b is in front of a, where they meet.
                    AssertColor(together, 25, 25, 255, 0, 0);
                    AssertColor(together, 75, 75, 0, 255, 0);
                    AssertColor(together, 125, 125, 0, 255, 0);

                    // 2.5 s: a has ended and c has started.
                    AssertEmpty(late, 25, 25);
                    AssertColor(late, 125, 125, 0, 255, 0);
                    AssertColor(late, 350, 25, 255, 255, 255);
                    AssertColor(late, 200, 175, 0, 0, 255);
                }

                SaveIfRequested(start, "scene-0.5s");
                SaveIfRequested(together, "scene-1.5s");
                SaveIfRequested(late, "scene-2.5s");

                // What is in front is what the timeline says: a above b now, and the picture follows.
                Named("a").ZIndex.Value = 6;
                using Bitmap swapped = RenderAt(renderer, 1.5);
                SaveIfRequested(swapped, "scene-1.5s-a-above-b");
                using (Assert.EnterMultipleScope())
                {
                    AssertColor(swapped, 75, 75, 255, 0, 0);
                    AssertColor(swapped, 125, 125, 0, 255, 0);
                }
            }
        );
    }

    private void Render(Action<Scene> populate, Action<Scene, SceneRenderer> run)
    {
        RenderThread
            .Dispatcher.InvokeAsync(() =>
            {
                // Under an application, as in the editor: an object takes the element's time range once the tree is attached.
                var project = new Project();
                _ = new BeutlApplication { Projects = { project } };
                var scene = new Scene(Width, Height, "Composition");
                project.Items.Add(scene);
                populate(scene);
                var configuration = new FontConfig();
                configuration.FontDirectories.Clear();
                using var renderer = new SceneRenderer(
                    scene,
                    new SceneRenderServices(new FontManager(configuration), _decoders),
                    RenderIntent.Preview,
                    1f
                );
                run(scene, renderer);
            })
            .GetAwaiter()
            .GetResult();
    }

    private static Bitmap RenderAt(SceneRenderer renderer, double seconds)
    {
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(seconds)));
        using Bitmap frame = renderer.Snapshot();
        return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
    }

    // The frames, as pictures, when a folder is named for them.
    private static void SaveIfRequested(Bitmap bitmap, string name)
    {
        if (Environment.GetEnvironmentVariable("BEUTL_CAPTURE_DIR") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            bitmap.Save(Path.Combine(directory, name + ".png"), EncodedImageFormat.Png);
        }
    }

    private static Color Pixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetRow<Bgra8888>(y)[x];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }

    // The scene composes in linear light and converts back, which leaves the colors a step off.
    private static void AssertColor(Bitmap bitmap, int x, int y, byte r, byte g, byte b, int tolerance = 4)
    {
        Color actual = Pixel(bitmap, x, y);
        Assert.That(
            actual.A >= 250
                && Math.Abs(actual.R - r) <= tolerance
                && Math.Abs(actual.G - g) <= tolerance
                && Math.Abs(actual.B - b) <= tolerance,
            $"At ({x}, {y}) expected ({r}, {g}, {b}) but was {actual}"
        );
    }

    private static void AssertEmpty(Bitmap bitmap, int x, int y)
    {
        Color actual = Pixel(bitmap, x, y);
        Assert.That(actual.A, Is.Zero, $"At ({x}, {y}) expected nothing but was {actual}");
    }
}
