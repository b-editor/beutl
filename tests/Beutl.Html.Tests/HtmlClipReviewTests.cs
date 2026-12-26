using System.Diagnostics;
using System.Globalization;
using System.Text;
using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using SkiaSharp;

namespace Beutl.Html.Tests;

/// <summary>
/// Pictures and measurements for review: frames of a page composed with a background, and what a frame costs from the page
/// to the finished scene. Neither is a check; the pictures are written only when BEUTL_HTML_CAPTURE_DIR is set.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class HtmlClipReviewTests
{
    private HtmlWorkerProcess _process = null!;
    private TimingProvider _provider = null!;
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _provider = new TimingProvider(new CefHtmlPageProvider(client: new HtmlWorkerClient(_process)));
        _decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = _provider };
    }

    [TearDown]
    public void TearDown() => _process?.Dispose();

    [Test]
    public void Frames_of_pages_composed_with_a_background_are_written_for_review()
    {
        if (Environment.GetEnvironmentVariable("BEUTL_HTML_CAPTURE_DIR") is not { Length: > 0 } directory)
        {
            Assert.Ignore("Set BEUTL_HTML_CAPTURE_DIR to write the pictures.");
            return;
        }

        Directory.CreateDirectory(directory);
        Compose(
            "perf-scene",
            1280,
            720,
            [(0.0, "scene-0s"), (3.0, "scene-3s"), (6.0, "scene-6s")],
            directory,
            background: Color.FromRgb(24, 32, 64)
        );
        Compose(
            "seek-box",
            400,
            200,
            [(0.0, "seek-0s"), (0.5, "seek-0.5s"), (1.0, "seek-1s")],
            directory,
            background: Color.FromRgb(40, 40, 40)
        );
        Compose("alpha", 400, 200, [(0.0, "alpha")], directory, background: Color.FromRgb(240, 240, 240));
    }

    [Test]
    [Explicit("A measurement, not a check.")]
    public void Measure_the_cost_of_a_frame_of_a_clip_in_a_scene()
    {
        var report = new StringBuilder();
        report.AppendLine(
            $"CEF {CefPin.Version}, {Environment.OSVersion}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} logical processors"
        );
        report.AppendLine(
            "| scene | frames | the page (ms, median) | the whole frame (ms, median) | the whole frame (ms, mean) | slowest (ms) | frames per second |"
        );
        report.AppendLine("|---|---|---|---|---|---|---|");
        foreach ((int width, int height) in new[] { (1280, 720), (1920, 1080) })
        {
            const int frames = 120;
            var whole = new List<double>(frames);
            var page = new List<double>(frames);
            Render(CreateClip("perf-scene"), width, height, scene =>
            {
                using var renderer = new SceneRenderer(
                    scene,
                    new SceneRenderServices(FontManager(), _decoders),
                    RenderIntent.Preview
                );
                for (int i = 0; i < frames + 10; i++)
                {
                    _provider.Timings.Clear();
                    var watch = Stopwatch.StartNew();
                    renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(i / 30.0)));
                    using Bitmap snapshot = renderer.Snapshot();
                    watch.Stop();
                    if (i >= 10)
                    {
                        whole.Add(watch.Elapsed.TotalMilliseconds);
                        page.Add(_provider.Timings.Sum());
                    }
                }
            });

            whole.Sort();
            page.Sort();
            report.AppendLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"| {width}x{height} | {frames} | {page[frames / 2]:0.00} | {whole[frames / 2]:0.00} | {whole.Average():0.00} | {whole[^1]:0.00} | {1000.0 / whole.Average():0.0} |"
                )
            );
        }

        TestContext.Progress.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("BEUTL_HTML_BENCH_OUT") is { Length: > 0 } output)
        {
            File.WriteAllText(output, report.ToString());
        }
    }

    private void Compose(
        string page,
        int width,
        int height,
        (double Seconds, string Name)[] frames,
        string directory,
        Color background
    )
    {
        Render(
            CreateClip(page),
            width,
            height,
            scene =>
            {
                using var renderer = new SceneRenderer(
                    scene,
                    new SceneRenderServices(FontManager(), _decoders),
                    RenderIntent.Preview
                );
                foreach ((double seconds, string name) in frames)
                {
                    renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(seconds)));
                    using Bitmap snapshot = renderer.Snapshot();
                    using Bitmap converted = snapshot.Convert(
                        BitmapColorType.Bgra8888,
                        BitmapAlphaType.Unpremul,
                        BitmapColorSpace.Srgb
                    );
                    converted.Save(Path.Combine(directory, name + ".png"), EncodedImageFormat.Png);
                }
            },
            background
        );
    }

    private HtmlClip CreateClip(string page) =>
        new() { Source = { Value = HtmlSource.Open(CefTestEnvironment.PageFolder(page)) } };

    private static FontManager FontManager()
    {
        var configuration = new FontConfig();
        configuration.FontDirectories.Clear();
        return new FontManager(configuration);
    }

    private static void Render(HtmlClip clip, int width, int height, Action<Scene> run, Color? background = null)
    {
        RenderThread
            .Dispatcher.InvokeAsync(() =>
            {
                var project = new Project();
                _ = new BeutlApplication { Projects = { project } };
                var scene = new Scene(width, height, "HTML");
                project.Items.Add(scene);
                if (background is { } color)
                {
                    var backdrop = new Element
                    {
                        Length = { Value = MediaTime.FromSeconds(10) },
                        ZIndex = { Value = 0 },
                    };
                    backdrop.AddObject(
                        new RectShape
                        {
                            Width = { Value = width },
                            Height = { Value = height },
                            Fill = { Value = new SolidColorBrush(color) },
                        }
                    );
                    scene.Children.Add(backdrop);
                }

                var element = new Element { Length = { Value = MediaTime.FromSeconds(10) }, ZIndex = { Value = 1 } };
                element.AddObject(clip);
                scene.Children.Add(element);
                run(scene);
            })
            .GetAwaiter()
            .GetResult();
    }

    // The provider the scene draws with, and the time its pages take to draw, so that a frame can be split.
    private sealed class TimingProvider(IHtmlPageProvider inner) : IHtmlPageProvider
    {
        public List<double> Timings { get; } = [];

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) =>
            new Page(inner.Open(request, cancellationToken), Timings);

        private sealed class Page(IHtmlPage page, List<double> timings) : IHtmlPage
        {
            public bool HasFrameContract => page.HasFrameContract;

            public double? Duration => page.Duration;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken)
            {
                var watch = Stopwatch.StartNew();
                Bitmap bitmap = page.Render(seconds, variablesJson, cancellationToken);
                timings.Add(watch.Elapsed.TotalMilliseconds);
                return bitmap;
            }

            public void Dispose() => page.Dispose();
        }
    }
}
