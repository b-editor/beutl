using System.Diagnostics;
using System.Globalization;
using System.Text;
using Beutl.Configuration;
using Beutl.Editor.Html;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// Measures what a frame costs when a clip reads what is behind it and Beutl has drawn something there: the clips drawn one by one, in one
/// render, split by an element with nothing that reads, with a clip that Beutl does the blend or the filter of, and with a clip that the
/// page draws over a copy of what is behind it. The modes take turns frame by frame in one process, so that they see the same load of the
/// machine. Run it on its own: <c>dotnet test -c Release --filter FullyQualifiedName~HtmlEffectsAcrossSplitBenchmark</c>, with
/// BEUTL_HTML_BENCH_OUT set to a file for the table.
/// </summary>
[TestFixture]
[Explicit("A measurement, not a check.")]
[NonParallelizable]
public sealed class HtmlEffectsAcrossSplitBenchmark
{
    private sealed record Mode(string Name, string Page, bool SupportsClipSets, Action<Scene, string> Edit);

    [TestCase(1280, 720)]
    [TestCase(1920, 1080)]
    public void Measure_the_frame_time_of_a_clip_that_reads_what_beutl_drew_behind_it(int width, int height)
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        var cef = new CefHtmlPageProvider(client: new HtmlWorkerClient(process));
        string scratch = Path.Combine(Path.GetTempPath(), "beutl-html-effects-bench-" + Guid.NewGuid().ToString("N"));
        string split = CefTestEnvironment.CopyPage("composition-split", Path.Combine(scratch, "split"));
        string lastResort = CefTestEnvironment.CopyPage("composition-lastresort", Path.Combine(scratch, "last-resort"));
        // The pages are authored at 400 by 200; here the page is the size of the frame, as a composition made for the project is.
        Resize(split, width, height);
        Resize(lastResort, width, height);

        Mode[] modes =
        [
            new(
                "clip by clip, nothing between (the page and four clips, one render each)",
                "composition-split",
                false,
                static (_, _) => { }
            ),
            new("grouped, nothing between (1 render)", "composition-split", true, static (_, _) => { }),
            new(
                "element between the stripes and the glass, clips drawn one by one",
                "composition-split",
                false,
                (scene, dir) => AddRect(scene, dir, "stripes")
            ),
            new(
                "element between the stripes and the glass (the glass and the multiply are mapped)",
                "composition-split",
                true,
                (scene, dir) => AddRect(scene, dir, "stripes")
            ),
            new(
                "element between the glass and the multiply (the multiply is mapped)",
                "composition-split",
                true,
                (scene, dir) => AddRect(scene, dir, "glass")
            ),
            new("element between the multiply and the label (nothing reads)", "composition-split", true, (scene, dir) =>
                AddRect(scene, dir, "mult")
            ),
            new(
                "sepia panel, nothing between (the page filters it)",
                "composition-lastresort",
                true,
                static (_, _) => { }
            ),
            new("sepia panel, element between (the last resort)", "composition-lastresort", true, (scene, dir) =>
                AddRect(scene, dir, "stripes")
            ),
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
                    string file = Path.Combine(mode.Page == "composition-split" ? split : lastResort, "index.html");
                    HtmlCompositionImporter.Add(
                        scene,
                        HtmlCompositionImporter.Prepare(file),
                        e => new Uri(Path.Combine(scratch, e.Id.Value.ToString("N") + ".belm")),
                        autoAdjustDuration: true
                    );
                    mode.Edit(scene, scratch);
                    var configuration = new FontConfig();
                    configuration.FontDirectories.Clear();
                    var counter = new CountingHtmlPageProvider(cef, mode.SupportsClipSets);
                    var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = counter };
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
                    const int Frames = 60;
                    for (int frame = -Warmup; frame < Frames; frame++)
                    {
                        // Another frame for every step, so that no frame is the one kept for the one before.
                        double seconds = (frame + Warmup) / 30.0;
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
                        "| way of drawing | renders per frame | of them over a copy of what is behind | median (ms) | mean (ms) | min (ms) | p90 (ms) |"
                    );
                    report.AppendLine("|---|---|---|---|---|---|---|");
                    foreach ((Mode mode, CountingHtmlPageProvider provider, _, List<double> times) in runs)
                    {
                        double[] sorted = [.. times.Order()];
                        report.AppendLine(
                            CultureInfo.InvariantCulture,
                            $"| {mode.Name} | {provider.DrawCount / (double)(Frames + Warmup):0.0} | {provider.DrawsOver.Count / (double)(Frames + Warmup):0.0} | {sorted[sorted.Length / 2]:0.0} | {times.Average():0.0} | {sorted[0]:0.0} | {sorted[(int)(sorted.Length * 0.9)]:0.0} |"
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

    private static void Resize(string folder, int width, int height)
    {
        string path = Path.Combine(folder, "index.html");
        string html = File.ReadAllText(path)
            .Replace(
                "#root { position: relative; width: 400px; height: 200px; }",
                $"#root {{ position: relative; width: {width}px; height: {height}px; }}",
                StringComparison.Ordinal
            )
            .Replace(
                "#stripes { left: 0; top: 0; width: 400px; height: 200px;",
                $"#stripes {{ left: 0; top: 0; width: {width}px; height: {height}px;",
                StringComparison.Ordinal
            )
            .Replace(
                "data-width=\"400\" data-height=\"200\"",
                $"data-width=\"{width}\" data-height=\"{height}\"",
                StringComparison.Ordinal
            );
        File.WriteAllText(path, html);
    }

    // A gray rectangle of Beutl's right above the element named, over the part of the picture where the clips above read.
    private static void AddRect(Scene scene, string directory, string lowerName)
    {
        Element lower = scene.Children.Single(e => e.Name.Value == lowerName);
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
        var shape = new RectShape
        {
            Width = { Value = 200 },
            Height = { Value = 100 },
            AlignmentX = { Value = AlignmentX.Left },
            AlignmentY = { Value = AlignmentY.Top },
            Fill = { Value = new SolidColorBrush(Color.FromRgb(128, 128, 128)) },
        };
        ((TransformGroup)shape.Transform.Value!).Children.Add(
            new TranslateTransform { X = { Value = 0 }, Y = { Value = 0 } }
        );
        rect.AddObject(shape);
        rect.Uri = new Uri(Path.Combine(directory, "rect-" + rect.Id.Value.ToString("N") + ".belm"));
        scene.AddChild(rect, ElementOverlapHandling.Allow, autoAdjustDuration: false);
    }
}
