using System.Diagnostics;
using System.Globalization;
using System.Text;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// Measures what a frame of an HTML clip costs as the renderer sees it, at 1080p and 4K, with the frames in memory and with the frames
/// as textures of the GPU: the page asked for the frame (it draws, and the frame reaches the engine), and the renderer drawing a frame
/// that it already has (what is left to Skia: getting the pixels to the GPU and drawing them). Run it on its own with
/// <c>BEUTL_HTML_BENCH_OUT</c> set to a file for the table.
/// </summary>
/// <remarks>
/// The two ways run in turn in one process, a frame of each in alternation and the one that goes first changing on every round, so that
/// whatever else the machine is doing falls on both; the last column is the difference of each pair. Where the system gives no
/// textures the second way is the first again, and the table says so.
/// </remarks>
[TestFixture]
[NonParallelizable]
[Explicit("A measurement, not a check.")]
public sealed class HtmlHostFrameBenchmark
{
    private const int Frames = 150;

    [TestCase(1920, 1080)]
    [TestCase(3840, 2160)]
    public void Measure_what_a_frame_costs_at_this_size(int width, int height)
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        using var memoryProcess = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        using var textureProcess = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        var memory = new Arm(
            "memory",
            new CefHtmlPageProvider(client: new HtmlWorkerClient(memoryProcess)) { UseSharedTextures = false }
        );
        var texture = new Arm(
            "texture",
            new CefHtmlPageProvider(client: new HtmlWorkerClient(textureProcess)) { UseSharedTextures = true }
        );
        Arm[] arms = [memory, texture];
        var report = new StringBuilder();

        RenderThread
            .Dispatcher.InvokeAsync(() =>
            {
                foreach (Arm arm in arms)
                {
                    arm.Start(width, height);
                }

                double fps = memory.Fps;
                double Time(int i) => 1 + (i / fps);

                // Both ways warm up: the page loads, the first frames are slow, Skia compiles what it draws with.
                for (int i = 0; i < 12; i++)
                {
                    foreach (Arm arm in arms)
                    {
                        arm.Cold(Time(100 + i));
                        arm.Fetch(Time(200 + i));
                    }
                }

                for (int i = 0; i < Frames; i++)
                {
                    foreach (Arm arm in i % 2 == 0 ? arms : [.. arms.Reverse()])
                    {
                        arm.Fetched.Add(arm.Fetch(Time(300 + i)));
                    }
                }

                // The renderer on frames it has not seen: the page is asked, and the frame is drawn.
                for (int i = 0; i < Frames; i++)
                {
                    foreach (Arm arm in i % 2 == 0 ? arms : [.. arms.Reverse()])
                    {
                        arm.ColdTimes.Add(arm.Cold(Time(i)));
                    }
                }

                // The last few frames again, in turn, which the frame service still keeps (it holds a few seconds' worth at 1080p, a
                // handful at 4K; going through all of them in order would push each out before it came round): only the drawing is left.
                for (int i = 0; i < Frames; i++)
                {
                    foreach (Arm arm in i % 2 == 0 ? arms : [.. arms.Reverse()])
                    {
                        arm.WarmTimes.Add(arm.Cold(Time(Frames - 1 - (i % 3))));
                    }
                }

                foreach (Arm arm in arms)
                {
                    arm.Stop();
                }
            })
            .GetAwaiter()
            .GetResult();

        bool hasTextures = texture.Counting.Textures > 0;
        foreach (Arm arm in arms)
        {
            report.AppendLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"| {width}x{height} | {arm.Name} ({arm.Counting.Textures} of {arm.Counting.Frames} frames are textures) | {Cell(arm.Fetched)} | {Cell(arm.ColdTimes)} | {Cell(arm.WarmTimes)} |"
                )
            );
        }

        report.AppendLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"| {width}x{height} | texture minus memory{(hasTextures ? "" : " (no textures on this system)")} | {Cell(Difference(texture.Fetched, memory.Fetched))} | {Cell(Difference(texture.ColdTimes, memory.ColdTimes))} | {Cell(Difference(texture.WarmTimes, memory.WarmTimes))} |"
            )
        );

        TestContext.Out.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("BEUTL_HTML_BENCH_OUT") is { Length: > 0 } output)
        {
            File.AppendAllText(output, report.ToString());
        }
    }

    [TestCase(1920, 1080)]
    [TestCase(3840, 2160)]
    public async Task Measure_export_throughput_at_this_size(int width, int height)
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        const int exportFrames = 150;
        var rate = new Rational(30);

        async Task<(double TotalMs, double PerFrameMs, double Fps)> RunExportAsync(int lanes, bool prefetch)
        {
            string? savedParallel = Environment.GetEnvironmentVariable("BEUTL_HTML_PARALLEL");
            string? savedLanes = Environment.GetEnvironmentVariable("BEUTL_HTML_LANES");
            Environment.SetEnvironmentVariable("BEUTL_HTML_PARALLEL", prefetch ? null : "0");
            Environment.SetEnvironmentVariable(
                "BEUTL_HTML_LANES",
                prefetch ? lanes.ToString(CultureInfo.InvariantCulture) : null
            );
            try
            {
                using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
                var cef = new CefHtmlPageProvider(client: new HtmlWorkerClient(process)) { UseSharedTextures = true };

                var project = new Project();
                _ = new BeutlApplication { Projects = { project } };
                var scene = new Scene(width, height, "ExportBench")
                {
                    Duration = { Value = MediaTime.FromFrames(exportFrames, rate) },
                };
                project.Items.Add(scene);
                var clip = new HtmlClip
                {
                    Source = { Value = HtmlSource.Open(CefTestEnvironment.PageFolder("perf-scene")) },
                };
                var element = new Element
                {
                    Start = { Value = MediaTime.Zero },
                    Length = { Value = MediaTime.FromFrames(exportFrames, rate) },
                };
                element.AddObject(clip);
                scene.Children.Add(element);

                var fonts = new FontConfig();
                fonts.FontDirectories.Clear();
                var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = cef };

                using ExportMediaProviders providers = ExportMediaProviders.Create(
                    scene,
                    new FontManager(fonts),
                    videoEnabled: true,
                    audioEnabled: false,
                    renderScale: 1f,
                    rate,
                    44100,
                    AudioChannelLayout.Stereo,
                    decoders,
                    onFrameRendered: null,
                    sdrOutputColorSpace: null
                );

                // Warm up frame 0 (worker startup + first tab open) before timing steady-state export.
                using (Bitmap? first = await providers.FrameProvider.ReadNextFrame())
                {
                    Assert.That(first, Is.Not.Null);
                }

                var watch = Stopwatch.StartNew();
                for (long i = 1; i < providers.FrameProvider.FrameCount; i++)
                {
                    using Bitmap? frame = await providers.FrameProvider.ReadNextFrame();
                    Assert.That(frame, Is.Not.Null);
                }

                watch.Stop();
                int measured = (int)providers.FrameProvider.FrameCount - 1;
                double totalMs = watch.Elapsed.TotalMilliseconds;
                return (totalMs, totalMs / measured, measured * 1000.0 / totalMs);
            }
            finally
            {
                Environment.SetEnvironmentVariable("BEUTL_HTML_PARALLEL", savedParallel);
                Environment.SetEnvironmentVariable("BEUTL_HTML_LANES", savedLanes);
            }
        }

        (double total1, double ms1, double fps1) = await RunExportAsync(lanes: 1, prefetch: false);
        (double total2, double ms2, double fps2) = await RunExportAsync(lanes: 2, prefetch: true);
        (double total3, double ms3, double fps3) = await RunExportAsync(lanes: 3, prefetch: true);
        (double total4, double ms4, double fps4) = await RunExportAsync(lanes: 4, prefetch: true);

        TestContext.Out.WriteLine(
            $"| {width}x{height} | 1 lane (no lookahead) | {total1:0.0} ms | {ms1:0.00} ms/frame | {fps1:0.0} fps |"
        );
        TestContext.Out.WriteLine(
            $"| {width}x{height} | 2 lanes (lookahead)   | {total2:0.0} ms | {ms2:0.00} ms/frame | {fps2:0.0} fps | ({fps2 / fps1:0.00}x) |"
        );
        TestContext.Out.WriteLine(
            $"| {width}x{height} | 3 lanes (lookahead)   | {total3:0.0} ms | {ms3:0.00} ms/frame | {fps3:0.0} fps | ({fps3 / fps1:0.00}x) |"
        );
        TestContext.Out.WriteLine(
            $"| {width}x{height} | 4 lanes (lookahead)   | {total4:0.0} ms | {ms4:0.00} ms/frame | {fps4:0.0} fps | ({fps4 / fps1:0.00}x) |"
        );
    }

    private static List<double> Difference(List<double> a, List<double> b) => [.. a.Zip(b, (x, y) => x - y)];

    private static string Cell(List<double> values)
    {
        double[] sorted = [.. values.Order()];
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{values.Average():0.00} (median {sorted[sorted.Length / 2]:0.00}, p95 {sorted[(int)(sorted.Length * 0.95)]:0.00})"
        );
    }

    /// <summary>One way of getting the frames: a provider with its own worker, a page of its own, and a renderer of a scene that shows the page.</summary>
    private sealed class Arm(string name, CefHtmlPageProvider provider)
    {
        private SceneRenderer? _renderer;
        private IHtmlPage? _page;
        private HtmlPageRequest? _request;

        public string Name { get; } = name;

        public CountingProvider Counting { get; } = new(provider);

        public double Fps { get; private set; }

        public List<double> Fetched { get; } = [];

        public List<double> ColdTimes { get; } = [];

        public List<double> WarmTimes { get; } = [];

        public void Start(int width, int height)
        {
            var project = new Project();
            _ = new BeutlApplication { Projects = { project } };
            var scene = new Scene(width, height, "HTML");
            project.Items.Add(scene);
            var clip = new HtmlClip
            {
                Source = { Value = HtmlSource.Open(CefTestEnvironment.PageFolder("perf-scene")) },
            };
            var element = new Element
            {
                Start = { Value = MediaTime.Zero },
                Length = { Value = MediaTime.FromSeconds(10) },
            };
            element.AddObject(clip);
            scene.Children.Add(element);
            var fonts = new FontConfig();
            fonts.FontDirectories.Clear();
            var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = Counting };
            _renderer = new SceneRenderer(
                scene,
                new SceneRenderServices(new FontManager(fonts), decoders),
                RenderIntent.Preview,
                1f
            );
            Fps = scene.GetFrameRate().ToDouble();

            // The page alone: what it takes to have a frame in the engine, as the frame service asks for it. (The frames of the scene's
            // own clip come from a page of the frame service, which this one is no part of.)
            _request = new HtmlPageRequest(CefTestEnvironment.PageFolder("perf-scene"), "index.html", width, height);
            _page = Counting.Open(_request, CancellationToken.None);
        }

        /// <summary>Asks the page for a frame, and gives the time it took in milliseconds.</summary>
        public double Fetch(double seconds)
        {
            var watch = Stopwatch.StartNew();
            using HtmlFrame frame = _page!.RenderFrame(seconds, "{}", CancellationToken.None);
            return watch.Elapsed.TotalMilliseconds;
        }

        /// <summary>Renders the scene at <paramref name="seconds"/> and reads the picture back, and gives the time in milliseconds.</summary>
        public double Cold(double seconds)
        {
            var watch = Stopwatch.StartNew();
            _renderer!.Render(_renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(seconds)));
            using Bitmap snapshot = _renderer.Snapshot();
            return watch.Elapsed.TotalMilliseconds;
        }

        public void Stop()
        {
            _page?.Dispose();
            _renderer?.Dispose();
        }
    }

    /// <summary>Hands pages over as the provider gives them, and counts the frames that were textures.</summary>
    private sealed class CountingProvider(IHtmlPageProvider inner) : IHtmlPageProvider
    {
        private int _frames;
        private int _textures;

        public int Frames => Volatile.Read(ref _frames);

        public int Textures => Volatile.Read(ref _textures);

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) =>
            new Page(this, inner.Open(request, cancellationToken));

        private sealed class Page(CountingProvider owner, IHtmlPage page) : IHtmlPage
        {
            public bool HasFrameContract => page.HasFrameContract;

            public double? Duration => page.Duration;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
                page.Render(seconds, variablesJson, cancellationToken);

            public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken)
            {
                HtmlFrame frame = page.RenderFrame(seconds, variablesJson, cancellationToken);
                Interlocked.Increment(ref owner._frames);
                if (frame.IsTexture)
                {
                    Interlocked.Increment(ref owner._textures);
                }

                return frame;
            }

            public void Dispose() => page.Dispose();
        }
    }
}
