using Beutl.Configuration;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// An image of a composition that Beutl draws is where the page puts it: the browser says where, and the element that Beutl draws it
/// with is given the same place, size, opacity and turn.
/// </summary>
/// <remarks>
/// The page <c>media-layout</c> is 400 by 200 pixels with four images: <c>pic</c> (a red picture of 40 by 20 pixels shown 100 pixels
/// wide, half transparent), <c>turned</c> (blue, turned and scaled by CSS), <c>filtered</c> (blurred by CSS) and <c>fade</c> (whose
/// opacity the page moves while it plays).
/// </remarks>
[TestFixture]
[NonParallelizable]
public sealed class HtmlMediaLayoutCefTests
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
        _scratch = Path.Combine(Path.GetTempPath(), "beutl-html-media-layout-" + Guid.NewGuid().ToString("N"));
        _folder = CefTestEnvironment.CopyPage("media-layout", Path.Combine(_scratch, "page"));
        WritePicture(Path.Combine(_folder, "red.png"), 255, 0, 0);
        WritePicture(Path.Combine(_folder, "blue.png"), 0, 0, 255);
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
    public void The_browser_says_where_it_puts_an_image_and_what_it_does_to_it()
    {
        using IHtmlPage page = _provider.Open(
            new HtmlPageRequest(_folder, "index.html", Width, Height),
            CancellationToken.None
        );

        IReadOnlyList<HtmlClipMeasure> measured = page.MeasureClips(
            1,
            null,
            ["pic", "turned", "filtered", "nothing"],
            CancellationToken.None
        )!;
        HtmlClipMeasure pic = measured[0],
            turned = measured[1],
            filtered = measured[2],
            nothing = measured[3];
        IReadOnlyList<HtmlClipMeasure> early = page.MeasureClips(0.3, null, ["fade"], CancellationToken.None)!;
        IReadOnlyList<HtmlClipMeasure> late = page.MeasureClips(2.7, null, ["fade"], CancellationToken.None)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pic.Found && pic.Visible, Is.True);
            Assert.That(pic.Tag, Is.EqualTo("img"));
            Assert.That(pic.Box, Is.EqualTo(new[] { 60d, 30, 100, 50 }).Within(0.01));
            Assert.That(
                pic.Matrix,
                Is.EqualTo(new[] { 1d, 0, 0, 1, 60, 30 }).Within(0.01),
                "no transform: the box is where it is"
            );
            Assert.That(pic.Content, Is.EqualTo(new[] { 0d, 0, 100, 50 }).Within(0.01));
            Assert.That(pic.ObjectFit, Is.EqualTo("fill"));
            Assert.That(pic.Opacity, Is.EqualTo(0.5).Within(0.001));
            Assert.That((pic.NaturalWidth, pic.NaturalHeight), Is.EqualTo((40d, 20d)));
            Assert.That(pic.Unsupported, Is.Empty);

            // turned: rotate(20deg) scale(1.25) about the center of an 80 by 40 box at (250, 90).
            double cos = Math.Cos(20 * Math.PI / 180) * 1.25,
                sin = Math.Sin(20 * Math.PI / 180) * 1.25;
            Assert.That(turned.Matrix[0], Is.EqualTo(cos).Within(0.001));
            Assert.That(turned.Matrix[1], Is.EqualTo(sin).Within(0.001));
            Assert.That(turned.Matrix[2], Is.EqualTo(-sin).Within(0.001));
            Assert.That(turned.Matrix[3], Is.EqualTo(cos).Within(0.001));
            Assert.That(
                turned.Box,
                Is.EqualTo(new[] { 250d, 90, 80, 40 }).Within(0.01),
                "the box is read without the transform"
            );
            Assert.That(turned.Unsupported, Is.Empty);

            Assert.That(filtered.Unsupported, Has.Some.Contain("filter"));
            Assert.That(nothing.Found, Is.False);
            Assert.That(early[0].Opacity, Is.EqualTo(0.1).Within(0.001));
            Assert.That(late[0].Opacity, Is.EqualTo(0.9).Within(0.001));
        }
    }

    [Test]
    public void An_image_inside_something_that_clips_with_rounded_corners_is_said_to_be_cut_by_it()
    {
        string folder = CefTestEnvironment.CopyPage("media-layout-clip", Path.Combine(_scratch, "clip-page"));
        WritePicture(Path.Combine(folder, "red.png"), 255, 0, 0);
        using IHtmlPage page = _provider.Open(
            new HtmlPageRequest(folder, "index.html", Width, Height),
            CancellationToken.None
        );

        IReadOnlyList<HtmlClipMeasure> measured = page.MeasureClips(
            1,
            null,
            ["rounded", "square", "scrolling"],
            CancellationToken.None
        )!;
        HtmlClipMeasure rounded = measured[0],
            square = measured[1],
            scrolling = measured[2];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rounded.Found && rounded.Visible, Is.True);
            Assert.That(
                rounded.Unsupported,
                Has.Some.Contain("rounded clip"),
                "a circle cuts the corners of the picture inside it"
            );
            Assert.That(
                scrolling.Unsupported,
                Has.Some.Contain("rounded clip"),
                "overflow other than hidden clips as well"
            );
            // The same holder without a radius clips nothing of an image that fits in it.
            Assert.That(square.Found && square.Visible, Is.True);
            Assert.That(square.Unsupported, Is.Empty);
        }
    }

    [Test]
    public void An_image_that_Beutl_draws_is_where_the_page_draws_it()
    {
        string file = Path.Combine(_folder, "index.html");
        var services = new HtmlCompositionServices(Pages: _provider, MediaSize: (_, _) => (40, 20));
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(file, services);
        using IHtmlPage reference = _provider.Open(
            new HtmlPageRequest(_folder, "index.html", Width, Height),
            CancellationToken.None
        );
        using Bitmap whole = reference
            .Render(1, null, clipId: null, CancellationToken.None)
            .Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);

        Render(
            scene =>
                HtmlCompositionImporter.Add(
                    scene,
                    import,
                    e => new Uri(Path.Combine(_scratch, e.Id.Value.ToString("N") + ".belm")),
                    autoAdjustDuration: true
                ),
            (scene, renderer) =>
            {
                Element Named(string name) => scene.Children.Single(e => e.Name.Value == name);
                using Bitmap drawn = RenderAt(renderer, 1);
                SaveIfRequested(whole, "media-layout-page");
                SaveIfRequested(drawn, "media-layout-scene");

                using (Assert.EnterMultipleScope())
                {
                    // What Beutl draws: the positioned, sized, half transparent image, and the one that is turned.
                    Assert.That(Named("pic").Objects.OfType<SourceImage>(), Is.Not.Empty);
                    Assert.That(Named("turned").Objects.OfType<SourceImage>(), Is.Not.Empty);
                    // What the page keeps: a blur and a fade are not something an image of Beutl's does in this way.
                    Assert.That(Named("filtered").Objects.OfType<SourceImage>(), Is.Empty);
                    Assert.That(Named("fade").Objects.OfType<SourceImage>(), Is.Empty);
                    Assert.That(import.Plan.Notes, Has.Some.Contain("filtered").And.Some.Contain("fade"));

                    // The same pixels as the page's own, inside and just outside the box of each image.
                    foreach (
                        (int x, int y) in new[]
                        {
                            (62, 32),
                            (100, 55),
                            (158, 78),
                            (65, 75),
                            (155, 35),
                            (57, 28),
                            (163, 28),
                            (57, 82),
                            (163, 82),
                            (110, 25),
                            (110, 85),
                            (290, 110),
                            (270, 100),
                            (310, 120),
                            (285, 95),
                            (200, 20),
                            (350, 180),
                            (30, 160),
                            (170, 160),
                        }
                    )
                    {
                        AssertSame(whole, drawn, x, y);
                    }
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
                var scene = new Scene(Width, Height, "MediaLayout");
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

    private static void WritePicture(string path, byte red, byte green, byte blue)
    {
        using var bitmap = new Bitmap(
            40,
            20,
            BitmapColorType.Bgra8888,
            BitmapAlphaType.Unpremul,
            BitmapColorSpace.Srgb
        );
        Span<Bgra8888> row;
        for (int y = 0; y < 20; y++)
        {
            row = bitmap.GetRow<Bgra8888>(y);
            for (int x = 0; x < 40; x++)
            {
                row[x] = new Bgra8888(red, green, blue, 255);
            }
        }

        bitmap.Save(path, EncodedImageFormat.Png);
    }

    private static void SaveIfRequested(Bitmap bitmap, string name)
    {
        if (Environment.GetEnvironmentVariable("BEUTL_CAPTURE_DIR") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            bitmap.Save(Path.Combine(directory, name + ".png"), EncodedImageFormat.Png);
        }
    }

    // Two pixels that are the same to the eye: the scene composes in linear light and converts back, which leaves a step off.
    private static void AssertSame(Bitmap expected, Bitmap actual, int x, int y, int tolerance = 6)
    {
        var e = expected.GetRow<Bgra8888>(y)[x];
        var a = actual.GetRow<Bgra8888>(y)[x];
        Assert.That(
            Math.Abs(e.A - a.A) <= tolerance
                && (
                    e.A == 0
                    || (
                        Math.Abs(e.R - a.R) <= tolerance
                        && Math.Abs(e.G - a.G) <= tolerance
                        && Math.Abs(e.B - a.B) <= tolerance
                    )
                ),
            $"At ({x}, {y}) the page draws ({e.R}, {e.G}, {e.B}, {e.A}) and the scene ({a.R}, {a.G}, {a.B}, {a.A})"
        );
    }
}
