using Beutl.Configuration;
using Beutl.Editor.Html;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// The clips of a composition, each drawn alone by the page, where the page hands its frames over as textures of the GPU: a clip is
/// a texture as the whole page is, and it draws the pixels that it draws from memory.
/// </summary>
/// <remarks>The page <c>composition</c> is the one of <see cref="HtmlCompositionCefTests"/>: 400 by 200 pixels, with the clips a, b, c and logo.</remarks>
[TestFixture]
[NonParallelizable]
public sealed class HtmlClipTextureCefTests
{
    private const int Width = 400;
    private const int Height = 200;

    private readonly List<HtmlWorkerProcess> _processes = [];
    private string _scratch = null!;
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        // The worker shares textures on macOS only; the other systems keep the memory path, which the tests of the clips cover.
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore(
                "This system hands the browser's frames over in memory: the worker shares textures on macOS only."
            );
        }

        TestGpu.RequireAnyDevice();
        _scratch = Path.Combine(Path.GetTempPath(), "beutl-html-clip-texture-" + Guid.NewGuid().ToString("N"));
        _folder = CefTestEnvironment.CopyPage("composition", Path.Combine(_scratch, "page"));
    }

    [TearDown]
    public void TearDown()
    {
        foreach (HtmlWorkerProcess process in _processes)
        {
            process.Dispose();
        }

        _processes.Clear();
        if (_scratch is not null && Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    private RecordingProvider CreateProvider(bool textures)
    {
        var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _processes.Add(process);
        return new RecordingProvider(
            new CefHtmlPageProvider(client: new HtmlWorkerClient(process)) { UseSharedTextures = textures }
        );
    }

    [Test]
    public void A_clip_that_the_page_draws_alone_is_a_texture_as_the_page_is()
    {
        RecordingProvider provider = CreateProvider(textures: true);
        using IHtmlPage page = provider.Open(
            new HtmlPageRequest(_folder, "index.html", Width, Height),
            CancellationToken.None
        );

        using HtmlFrame whole = page.RenderFrame(1.5, null, clipId: null, CancellationToken.None);
        using HtmlFrame a = page.RenderFrame(1.5, null, "a", CancellationToken.None);
        using HtmlFrame background = page.RenderFrame(1.5, null, string.Empty, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whole.IsTexture, Is.True);
            Assert.That(a.IsTexture, Is.True, "A clip drawn alone is handed over as a texture.");
            Assert.That(background.IsTexture, Is.True, "The page without its clips is, too.");
            Assert.That((a.PixelWidth, a.PixelHeight), Is.EqualTo((Width, Height)));
        }
    }

    [Test]
    public void The_clips_of_a_composition_drawn_from_textures_are_the_pixels_of_the_memory_path_and_the_layers_say_which_is_in_front()
    {
        RecordingProvider textured = CreateProvider(textures: true);
        RecordingProvider inMemory = CreateProvider(textures: false);

        double[] times = [0.5, 1.5, 2.5];
        Bitmap[] fromTextures = RenderScene(textured, times, aAboveB: false);
        Bitmap[] fromMemory = RenderScene(inMemory, times, aAboveB: false);
        // What is in front is what the timeline says; a page whose clips were all drawn whole would still draw b over a.
        Bitmap[] swappedFromTextures = RenderScene(textured, [1.5], aAboveB: true);
        Bitmap[] swappedFromMemory = RenderScene(inMemory, [1.5], aAboveB: true);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(textured.Frames, Is.Not.Empty);
                Assert.That(textured.Frames, Has.All.True, "Every frame the renderer drew was a texture.");
                Assert.That(inMemory.Frames, Is.Not.Empty);
                Assert.That(inMemory.Frames, Has.None.True, "The control draws from memory.");
            }

            for (int i = 0; i < times.Length; i++)
            {
                int largest = LargestDifference(fromTextures[i], fromMemory[i]);
                Assert.That(largest, Is.LessThanOrEqualTo(2), $"The frames at {times[i]} s differ by {largest}.");
            }

            Assert.That(LargestDifference(swappedFromTextures[0], swappedFromMemory[0]), Is.LessThanOrEqualTo(2));
            using (Assert.EnterMultipleScope())
            {
                // 1.5 s, b in front of a where they meet, drawn from textures.
                AssertColor(fromTextures[1], 25, 25, 255, 0, 0);
                AssertColor(fromTextures[1], 75, 75, 0, 255, 0);
                AssertColor(fromTextures[1], 125, 125, 0, 255, 0);
                // And with a in front of b.
                AssertColor(swappedFromTextures[0], 75, 75, 255, 0, 0);
                AssertColor(swappedFromTextures[0], 125, 125, 0, 255, 0);
                // 0.5 s: only a, the logo and the page; the clip c has not started.
                AssertColor(fromTextures[0], 25, 25, 255, 0, 0);
                AssertEmpty(fromTextures[0], 350, 25);
            }
        }
        finally
        {
            foreach (
                Bitmap bitmap in fromTextures.Concat(fromMemory).Concat(swappedFromTextures).Concat(swappedFromMemory)
            )
            {
                bitmap.Dispose();
            }
        }
    }

    private Bitmap[] RenderScene(IHtmlPageProvider provider, double[] times, bool aAboveB)
    {
        var frames = new Bitmap[times.Length];
        RenderThread
            .Dispatcher.InvokeAsync(() =>
            {
                // Under an application, as in the editor: an object takes the element's time range once the tree is attached.
                var project = new Project();
                _ = new BeutlApplication { Projects = { project } };
                var scene = new Scene(Width, Height, "Composition");
                project.Items.Add(scene);
                HtmlCompositionImporter.Add(
                    scene,
                    HtmlCompositionImporter.Prepare(Path.Combine(_folder, "index.html")),
                    e => new Uri(Path.Combine(_scratch, e.Id.Value.ToString("N") + ".belm")),
                    autoAdjustDuration: true
                );
                if (aAboveB)
                {
                    scene.Children.Single(e => e.Name.Value == "a").ZIndex.Value = 6;
                }

                var fonts = new FontConfig();
                fonts.FontDirectories.Clear();
                var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };
                using var renderer = new SceneRenderer(
                    scene,
                    new SceneRenderServices(new FontManager(fonts), decoders),
                    RenderIntent.Preview,
                    1f
                );
                for (int i = 0; i < times.Length; i++)
                {
                    renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(times[i])));
                    using Bitmap snapshot = renderer.Snapshot();
                    frames[i] = snapshot.Convert(
                        BitmapColorType.Bgra8888,
                        BitmapAlphaType.Premul,
                        BitmapColorSpace.Srgb
                    );
                }
            })
            .GetAwaiter()
            .GetResult();
        return frames;
    }

    private static int LargestDifference(Bitmap a, Bitmap b)
    {
        Assert.That((a.Width, a.Height), Is.EqualTo((b.Width, b.Height)));
        int largest = 0;
        for (int y = 0; y < a.Height; y++)
        {
            ReadOnlySpan<byte> rowA = a.GetRow(y);
            ReadOnlySpan<byte> rowB = b.GetRow(y);
            for (int i = 0; i < rowA.Length; i++)
            {
                largest = Math.Max(largest, Math.Abs(rowA[i] - rowB[i]));
            }
        }

        return largest;
    }

    private static Color Pixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetRow<Bgra8888>(y)[x];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }

    // The scene composes in linear light and converts back, which leaves the colors a step off; the frames here are premultiplied.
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

    /// <summary>Hands pages over as the provider gives them, and notes whether each frame was a texture.</summary>
    private sealed class RecordingProvider(IHtmlPageProvider inner) : IHtmlPageProvider
    {
        private readonly List<bool> _frames = [];

        public IReadOnlyList<bool> Frames
        {
            get
            {
                lock (_frames)
                {
                    return [.. _frames];
                }
            }
        }

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) =>
            new Page(this, inner.Open(request, cancellationToken));

        private sealed class Page(RecordingProvider owner, IHtmlPage page) : IHtmlPage
        {
            public bool HasFrameContract => page.HasFrameContract;

            public double? Duration => page.Duration;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
                page.Render(seconds, variablesJson, cancellationToken);

            public Bitmap Render(
                double seconds,
                string? variablesJson,
                string? clipId,
                CancellationToken cancellationToken
            ) => page.Render(seconds, variablesJson, clipId, cancellationToken);

            public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
                Note(page.RenderFrame(seconds, variablesJson, cancellationToken));

            public HtmlFrame RenderFrame(
                double seconds,
                string? variablesJson,
                string? clipId,
                CancellationToken cancellationToken
            ) => Note(page.RenderFrame(seconds, variablesJson, clipId, cancellationToken));

            public void Dispose() => page.Dispose();

            private HtmlFrame Note(HtmlFrame frame)
            {
                lock (owner._frames)
                {
                    owner._frames.Add(frame.IsTexture);
                }

                return frame;
            }
        }
    }
}
