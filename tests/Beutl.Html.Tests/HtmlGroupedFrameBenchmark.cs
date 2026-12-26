using System.Diagnostics;
using System.Globalization;
using System.Text;
using Beutl.Configuration;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// Measures what a frame of a composition costs when its clips are drawn one by one, as before groups, in one render, and split by
/// Beutl's own elements and changes. The modes take turns frame by frame in one process, so that they see the same load of the machine.
/// Run it on its own: <c>dotnet test -c Release --filter FullyQualifiedName~HtmlGroupedFrameBenchmark</c>, with BEUTL_HTML_BENCH_OUT set
/// to a file for the table.
/// </summary>
[TestFixture]
[Explicit("A measurement, not a check.")]
[NonParallelizable]
public sealed class HtmlGroupedFrameBenchmark
{
    private sealed record Mode(string Name, bool SupportsClipSets, Action<Scene, string> Edit, bool OrderOnce = false);

    [TestCase(1280, 720)]
    [TestCase(1920, 1080)]
    public void Measure_the_frame_time_of_a_composition_in_each_way_it_can_be_drawn(int width, int height)
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        var cef = new CefHtmlPageProvider(client: new HtmlWorkerClient(process));
        string scratch = Path.Combine(Path.GetTempPath(), "beutl-html-bench-" + Guid.NewGuid().ToString("N"));
        string folder = CefTestEnvironment.CopyPage("composition-blend", Path.Combine(scratch, "page"));
        string file = Path.Combine(folder, "index.html");

        Mode[] modes =
        [
            new("clip by clip (the page and four clips, one render each)", false, static (_, _) => { }),
            new("grouped (nothing between the clips)", true, static (_, _) => { }),
            new(
                "grouped, the order of the page asked once, as before it was asked at each time",
                true,
                static (_, _) => { },
                OrderOnce: true
            ),
            new("split by a Beutl element (2 groups)", true, static (scene, dir) => AddRect(scene, dir)),
            new("split by an effect on one clip (2 groups)", true, static (scene, _) => AddEffect(scene, "label")),
            new("split by an element and an effect (3 groups)", true, static (scene, dir) =>
            {
                AddRect(scene, dir);
                AddEffect(scene, "label");
            }),
        ];

        var report = new StringBuilder();
        RenderThread
            .Dispatcher.InvokeAsync(() =>
            {
                var project = new Project();
                _ = new BeutlApplication { Projects = { project } };
                var runs =
                    new List<(
                        Mode Mode,
                        CountingHtmlPageProvider Provider,
                        SceneRenderer Renderer,
                        List<double> Times
                    )>();
                var disposables = new List<IDisposable>();
                foreach (Mode mode in modes)
                {
                    var scene = new Scene(width, height, mode.Name);
                    project.Items.Add(scene);
                    HtmlCompositionImporter.Add(
                        scene,
                        HtmlCompositionImporter.Prepare(file),
                        e => new Uri(Path.Combine(scratch, e.Id.Value.ToString("N") + ".belm")),
                        autoAdjustDuration: true
                    );
                    mode.Edit(scene, scratch);
                    var configuration = new FontConfig();
                    configuration.FontDirectories.Clear();
                    // What the browser is asked is counted at the browser, under the way that asks the order once.
                    var counter = new CountingHtmlPageProvider(cef, mode.SupportsClipSets);
                    IHtmlPageProvider pages = mode.OrderOnce ? new OrderOnceProvider(counter) : counter;
                    var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = pages };
                    var renderer = new SceneRenderer(
                        scene,
                        new SceneRenderServices(new FontManager(configuration), decoders),
                        RenderIntent.Preview,
                        1f
                    );
                    disposables.Add(renderer);
                    runs.Add((mode, counter, renderer, []));
                }

                try
                {
                    const int Warmup = 12;
                    const int Frames = 90;
                    for (int frame = -Warmup; frame < Frames; frame++)
                    {
                        // Another frame for every step, so that no frame is the one kept for the one before: on a whole frame of 30 per second.
                        double seconds = (frame + Warmup) / 30.0;
                        // The mode that goes first is not the same one every frame.
                        for (int i = 0; i < runs.Count; i++)
                        {
                            var run = runs[(i + frame + Warmup) % runs.Count];
                            var watch = Stopwatch.StartNew();
                            run.Renderer.Render(
                                run.Renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(seconds))
                            );
                            using Bitmap snapshot = run.Renderer.Snapshot();
                            if (frame >= 0)
                            {
                                run.Times.Add(watch.Elapsed.TotalMilliseconds);
                            }
                        }
                    }

                    report.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"{width}x{height}, {Frames} frames per mode, {Environment.ProcessorCount} logical processors, {Environment.OSVersion}"
                    );
                    report.AppendLine(
                        "| way of drawing | renders per frame | order asked of the browser per frame | median (ms) | mean (ms) | min (ms) | p90 (ms) |"
                    );
                    report.AppendLine("|---|---|---|---|---|---|---|");
                    foreach ((Mode mode, CountingHtmlPageProvider provider, _, List<double> times) in runs)
                    {
                        double[] sorted = [.. times.Order()];
                        report.AppendLine(
                            CultureInfo.InvariantCulture,
                            $"| {mode.Name} | {provider.DrawCount / (double)(Frames + Warmup):0.0} | {provider.Orders.Count / (double)(Frames + Warmup):0.00} | {sorted[sorted.Length / 2]:0.0} | {times.Average():0.0} | {sorted[0]:0.0} | {sorted[(int)(sorted.Length * 0.9)]:0.0} |"
                        );
                    }
                }
                finally
                {
                    foreach (IDisposable disposable in disposables)
                    {
                        disposable.Dispose();
                    }
                }
            })
            .GetAwaiter()
            .GetResult();

        TestContext.Out.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("BEUTL_HTML_BENCH_OUT") is { Length: > 0 } output)
        {
            File.AppendAllText(output, report.ToString() + Environment.NewLine);
        }

        Directory.Delete(scratch, recursive: true);
    }

    // The browser asked for the order of its clips once, and saying the same at every time after, as the cache of the engine did before it
    // kept the order for each time: the cost of that is what the way of asking at each time is measured against.
    private sealed class OrderOnceProvider(IHtmlPageProvider inner) : IHtmlPageProvider
    {
        public bool SupportsClipSets => inner.SupportsClipSets;

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) =>
            new Page(inner.Open(request, cancellationToken));

        private sealed class Page(IHtmlPage page) : IHtmlPage
        {
            private IReadOnlyDictionary<string, int>? _order;
            private bool _asked;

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

            public Bitmap Render(
                double seconds,
                string? variablesJson,
                HtmlClipSet clips,
                CancellationToken cancellationToken
            ) => page.Render(seconds, variablesJson, clips, cancellationToken);

            public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
                page.RenderFrame(seconds, variablesJson, cancellationToken);

            public HtmlFrame RenderFrame(
                double seconds,
                string? variablesJson,
                string? clipId,
                CancellationToken cancellationToken
            ) => page.RenderFrame(seconds, variablesJson, clipId, cancellationToken);

            public HtmlFrame RenderFrame(
                double seconds,
                string? variablesJson,
                HtmlClipSet clips,
                CancellationToken cancellationToken
            ) => page.RenderFrame(seconds, variablesJson, clips, cancellationToken);

            public IReadOnlyDictionary<string, int>? GetPaintOrder(
                double seconds,
                string? variablesJson,
                CancellationToken cancellationToken
            )
            {
                if (!_asked)
                {
                    _order = page.GetPaintOrder(seconds, variablesJson, cancellationToken);
                    _asked = true;
                }

                return _order;
            }

            public void Dispose() => page.Dispose();
        }
    }

    private static void AddRect(Scene scene, string directory)
    {
        Element lower = scene.Children.Single(e => e.Name.Value == "stripes");
        int zIndex = lower.ZIndex.Value + 1;
        foreach (Element element in scene.Children.Where(e => e.ZIndex.Value >= zIndex).ToArray())
        {
            element.ZIndex.Value++;
        }

        var rect = new Element
        {
            Name = { Value = "rect" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = zIndex },
        };
        rect.AddObject(
            new RectShape
            {
                Width = { Value = 200 },
                Height = { Value = 100 },
                AlignmentX = { Value = AlignmentX.Left },
                AlignmentY = { Value = AlignmentY.Top },
                Fill = { Value = new SolidColorBrush(Color.FromRgb(128, 128, 128)) },
            }
        );
        rect.Uri = new Uri(Path.Combine(directory, "rect-" + rect.Id.Value.ToString("N") + ".belm"));
        scene.AddChild(rect, ElementOverlapHandling.Allow, autoAdjustDuration: false);
    }

    private static void AddEffect(Scene scene, string clipName)
    {
        Element element = scene.Children.Single(e => e.Name.Value == clipName);
        var clip = (HtmlClip)element.Objects.Single(o => o is HtmlClip);
        ((FilterEffectGroup)clip.FilterEffect.Value!).Children.Add(new Brightness { Amount = { Value = 60 } });
    }
}
