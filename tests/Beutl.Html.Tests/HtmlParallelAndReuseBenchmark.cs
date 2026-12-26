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
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// Measures what a frame costs when the groups of its clips are drawn at once, and when a page that holds still is not drawn again,
/// against the way it was drawn before: one lane, each clip drawing its own frame when it is drawn, a page drawn for every frame. The
/// first runs on a worker that was started with the watch of the document turned off, which is the worker that was before. Each way is
/// run for a stretch of frames by itself, once in every pass and in the order of the passes turned round, so that they see the same
/// load of the machine. Run it on its own: <c>dotnet test -c Release --filter FullyQualifiedName~HtmlParallelAndReuseBenchmark</c>, with
/// BEUTL_HTML_BENCH_OUT set to a file for the tables.
/// </summary>
[TestFixture]
[Explicit("A measurement, not a check.")]
[NonParallelizable]
public sealed class HtmlParallelAndReuseBenchmark
{
    private const int Warmup = 16;
    private const int Frames = 60;
    private const int Passes = 3;

    private enum Pace
    {
        // Frame after frame as fast as the machine does them, which is how an export goes.
        BackToBack,

        // A frame every 33 ms, which is how a preview at 30 frames per second goes.
        Playback,
    }

    private enum Page
    {
        // The label of the composition moves with the time, so that every frame is another picture.
        Moving,

        // Nothing of the page moves.
        Still,

        // The label moves for the first second, and holds after.
        Holds,
    }

    /// <param name="Before">The way it was drawn before: one lane, nothing started together, and no question whether the page changed.</param>
    private sealed record Mode(string Group, string Name, Page Page, int Splits, bool Before, int Lanes, Pace Pace);

    [TestCase(1280, 720)]
    [TestCase(1920, 1080)]
    public void Measure_the_frame_time_of_groups_drawn_at_once_and_of_pages_that_are_not_drawn_again(
        int width,
        int height
    )
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        string scratch = Path.Combine(Path.GetTempPath(), "bpr-" + Guid.NewGuid().ToString("N")[..6]);
        string moving = Prepare("composition-blend", Path.Combine(scratch, "moving"), width, height, seek: null);
        string still = Prepare(
            "composition-blend",
            Path.Combine(scratch, "still"),
            width,
            height,
            seek: "seek: function (t) { }"
        );
        string holds = Prepare(
            "composition-blend",
            Path.Combine(scratch, "holds"),
            width,
            height,
            seek: "seek: function (t) { document.getElementById('label').style.left = (10 + Math.min(t, 1) * 80) + 'px'; }"
        );
        var pages = new Dictionary<Page, string>
        {
            [Page.Moving] = moving,
            [Page.Still] = still,
            [Page.Holds] = holds,
        };

        Mode[] modes =
        [
            new(
                "Groups drawn at once",
                "1 group (nothing between the clips), before",
                Page.Moving,
                0,
                true,
                1,
                Pace.BackToBack
            ),
            new("Groups drawn at once", "1 group, now", Page.Moving, 0, false, 3, Pace.BackToBack),
            new(
                "Groups drawn at once",
                "2 groups (an element between), before",
                Page.Moving,
                1,
                true,
                1,
                Pace.BackToBack
            ),
            new("Groups drawn at once", "2 groups, now, 2 tabs", Page.Moving, 1, false, 2, Pace.BackToBack),
            new(
                "Groups drawn at once",
                "3 groups (an element and an effect), before",
                Page.Moving,
                2,
                true,
                1,
                Pace.BackToBack
            ),
            new("Groups drawn at once", "3 groups, now, 2 tabs", Page.Moving, 2, false, 2, Pace.BackToBack),
            new("Groups drawn at once", "3 groups, now, 3 tabs", Page.Moving, 2, false, 3, Pace.BackToBack),
            new(
                "A page that holds still, one frame after another",
                "a page that moves in every frame, before",
                Page.Moving,
                0,
                true,
                1,
                Pace.BackToBack
            ),
            new(
                "A page that holds still, one frame after another",
                "a page that moves in every frame, now",
                Page.Moving,
                0,
                false,
                1,
                Pace.BackToBack
            ),
            new(
                "A page that holds still, one frame after another",
                "a page that never moves, before",
                Page.Still,
                0,
                true,
                1,
                Pace.BackToBack
            ),
            new(
                "A page that holds still, one frame after another",
                "a page that never moves, now",
                Page.Still,
                0,
                false,
                1,
                Pace.BackToBack
            ),
            new(
                "A page that holds still, one frame after another",
                "a page that never moves, split into four renders by an element, before",
                Page.Still,
                1,
                true,
                1,
                Pace.BackToBack
            ),
            new(
                "A page that holds still, one frame after another",
                "a page that never moves, split into four renders by an element, now, 2 tabs",
                Page.Still,
                1,
                false,
                2,
                Pace.BackToBack
            ),
            new(
                "A page that holds still, one frame after another",
                "moves for a second and holds, before",
                Page.Holds,
                0,
                true,
                1,
                Pace.BackToBack
            ),
            new(
                "A page that holds still, one frame after another",
                "moves for a second and holds, now",
                Page.Holds,
                0,
                false,
                1,
                Pace.BackToBack
            ),
            new(
                "A page that holds still, a frame every 33 ms",
                "a page that moves in every frame, before",
                Page.Moving,
                0,
                true,
                1,
                Pace.Playback
            ),
            new(
                "A page that holds still, a frame every 33 ms",
                "a page that moves in every frame, now",
                Page.Moving,
                0,
                false,
                1,
                Pace.Playback
            ),
            new(
                "A page that holds still, a frame every 33 ms",
                "a page that never moves, before",
                Page.Still,
                0,
                true,
                1,
                Pace.Playback
            ),
            new(
                "A page that holds still, a frame every 33 ms",
                "a page that never moves, now",
                Page.Still,
                0,
                false,
                1,
                Pace.Playback
            ),
        ];

        using HtmlWorkerProcess before = StartWorker(reuse: false, scratch);
        using HtmlWorkerProcess now = StartWorker(reuse: true, scratch);
        var results = modes.ToDictionary(static m => m, static _ => new Result());
        var report = new StringBuilder();
        for (int pass = 0; pass < Passes; pass++)
        {
            // The order of the ways is turned round, a pass after a pass.
            IEnumerable<Mode> ordered = pass % 2 == 0 ? modes : modes.Reverse();
            foreach (Mode mode in ordered)
            {
                Run(mode, mode.Before ? before : now, pages[mode.Page], width, height, scratch, results[mode]);
            }
        }

        report.AppendLine(
            CultureInfo.InvariantCulture,
            $"{width}x{height}, {Frames} frames per way in each of {Passes} passes, {Environment.ProcessorCount} logical processors, {Environment.OSVersion}"
        );
        foreach (IGrouping<string, Mode> group in modes.GroupBy(static m => m.Group))
        {
            report.AppendLine();
            report.AppendLine(CultureInfo.InvariantCulture, $"**{group.Key}**");
            report.AppendLine();
            report.AppendLine(
                "| way of drawing | renders per frame | asked whether the page changed, and said no | tabs of the page | median (ms) | mean (ms) | p90 (ms) |"
            );
            report.AppendLine("|---|---|---|---|---|---|---|");
            foreach (Mode mode in group)
            {
                Result result = results[mode];
                double[] sorted = [.. result.Times.Order()];
                double perFrame = result.Passes * Frames;
                string asked =
                    result.Compared == 0 ? "-" : $"{result.Compared / perFrame:0.0} / {result.AsItWas / perFrame:0.0}";
                report.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"| {mode.Name} | {result.Draws / perFrame:0.0} | {asked} | {result.Tabs / (double)result.Passes:0.0} | {sorted[sorted.Length / 2]:0.0} | {result.Times.Average():0.0} | {sorted[(int)(sorted.Length * 0.9)]:0.0} |"
                );
            }
        }

        // What the held part of the page costs, apart from the part that moves.
        report.AppendLine();
        report.AppendLine("**Moves for a second and holds, the two parts apart**");
        report.AppendLine();
        report.AppendLine(
            "| way of drawing | frames while it moves, median (ms) | frames while it holds, median (ms) |"
        );
        report.AppendLine("|---|---|---|");
        foreach (Mode mode in modes.Where(static m => m.Page == Page.Holds))
        {
            Result result = results[mode];
            // The frames after the warm-up that are before the second and the ones after it, on a page of 30 frames per second.
            double[] whileMoving =
            [
                .. result.Frames.Where(static f => f.Index < 30 - Warmup).Select(static f => f.Ms).Order(),
            ];
            double[] whileHeld =
            [
                .. result.Frames.Where(static f => f.Index >= 30 - Warmup).Select(static f => f.Ms).Order(),
            ];
            report.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {mode.Name} | {whileMoving[whileMoving.Length / 2]:0.0} | {whileHeld[whileHeld.Length / 2]:0.0} |"
            );
        }

        TestContext.Out.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("BEUTL_HTML_BENCH_OUT") is { Length: > 0 } output)
        {
            File.AppendAllText(output, report.ToString() + Environment.NewLine);
        }

        Directory.Delete(scratch, recursive: true);
    }

    private sealed class Result
    {
        public List<double> Times { get; } = [];

        public List<(int Index, double Ms)> Frames { get; } = [];

        public int Draws { get; set; }

        public int Compared { get; set; }

        public int AsItWas { get; set; }

        public int Tabs { get; set; }

        public int Passes { get; set; }
    }

    // Starts a worker with the watch of the document, which tells a page that holds still from one that moves, on or off, and leaves
    // the environment as it was: the worker takes its environment when it starts.
    private static HtmlWorkerProcess StartWorker(bool reuse, string scratch)
    {
        string? was = Environment.GetEnvironmentVariable("BEUTL_HTML_REUSE");
        Environment.SetEnvironmentVariable("BEUTL_HTML_REUSE", reuse ? null : "0");
        try
        {
            var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
            string folder = CefTestEnvironment.CopyPage(
                "composition-static",
                Path.Combine(scratch, "start-" + (reuse ? "now" : "before"))
            );
            // The worker starts with the first page it is asked for.
            new HtmlWorkerClient(process)
                .OpenPageAsync(
                    new HtmlPageOptions
                    {
                        RootDirectory = folder,
                        Width = 64,
                        Height = 64,
                    }
                )
                .GetAwaiter()
                .GetResult()
                .DisposeAsync()
                .AsTask()
                .GetAwaiter()
                .GetResult();
            return process;
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEUTL_HTML_REUSE", was);
        }
    }

    // A copy of the page at the size of the frame, as a composition that is made for a project is; with its own seek where one is given.
    private static string Prepare(string page, string folder, int width, int height, string? seek)
    {
        CefTestEnvironment.CopyPage(page, folder);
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
        if (seek is not null)
        {
            const string Original =
                "seek: function (t) { document.getElementById('label').style.left = (10 + t * 80) + 'px'; }";
            Assert.That(html, Does.Contain(Original));
            html = html.Replace(Original, seek, StringComparison.Ordinal);
        }

        File.WriteAllText(path, html);
        return path;
    }

    private static void Run(
        Mode mode,
        HtmlWorkerProcess worker,
        string file,
        int width,
        int height,
        string scratch,
        Result result
    )
    {
        // The service takes what it is set up with when it is made, which is at the first frame: set here, and put back after.
        var saved = new Dictionary<string, string?>();
        void Set(string name, string? value)
        {
            saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        Set("BEUTL_HTML_PARALLEL", mode.Before ? "0" : null);
        Set("BEUTL_HTML_LANES", mode.Before ? null : mode.Lanes.ToString(CultureInfo.InvariantCulture));
        Set("BEUTL_HTML_REUSE", mode.Before ? "0" : null);
        try
        {
            RenderThread
                .Dispatcher.InvokeAsync(() =>
                {
                    var project = new Project();
                    var application = new BeutlApplication { Projects = { project } };
                    var scene = new Scene(width, height, mode.Name);
                    project.Items.Add(scene);
                    HtmlCompositionImporter.Add(
                        scene,
                        HtmlCompositionImporter.Prepare(file),
                        e => new Uri(Path.Combine(scratch, e.Id.Value.ToString("N") + ".belm")),
                        autoAdjustDuration: true
                    );
                    if (mode.Splits >= 1)
                    {
                        AddRect(scene, scratch);
                    }

                    if (mode.Splits >= 2)
                    {
                        AddEffect(scene, "label");
                    }

                    var configuration = new FontConfig();
                    configuration.FontDirectories.Clear();
                    var cef = new CefHtmlPageProvider(client: new HtmlWorkerClient(worker));
                    var counter = new CountingHtmlPageProvider(
                        cef,
                        supportsClipSets: true,
                        supportsReuse: !mode.Before
                    );
                    var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = counter };
                    using var renderer = new SceneRenderer(
                        scene,
                        new SceneRenderServices(new FontManager(configuration), decoders),
                        RenderIntent.Preview,
                        1f
                    );

                    var times = new List<double>(Frames);
                    int drawsBefore = 0;
                    var clock = Stopwatch.StartNew();
                    for (int frame = -Warmup; frame < Frames; frame++)
                    {
                        // The tabs that a page is drawn in besides the first are opened while the first frames are drawn; they are there, and
                        // the frames are measured with them, when the frames that count begin.
                        if (frame == 0)
                        {
                            Thread.Sleep(800);
                            drawsBefore = counter.DrawCount;
                            result.Compared -= counter.Compared;
                            result.AsItWas -= counter.AsItWas;
                        }

                        // Another time for every frame, so that no frame is the one that is kept for the one before.
                        double seconds = (frame + Warmup) / 30.0;
                        long started = clock.ElapsedTicks;
                        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(seconds)));
                        using Bitmap snapshot = renderer.Snapshot();
                        double ms = (clock.ElapsedTicks - started) * 1000.0 / Stopwatch.Frequency;
                        if (frame >= 0)
                        {
                            times.Add(ms);
                            result.Frames.Add((frame, ms));
                        }

                        if (mode.Pace == Pace.Playback)
                        {
                            double left = 1000.0 / 30 - ms;
                            if (left > 0)
                            {
                                Thread.Sleep((int)left);
                            }
                        }
                    }

                    result.Times.AddRange(times);
                    result.Draws += counter.DrawCount - drawsBefore;
                    result.Compared += counter.Compared;
                    result.AsItWas += counter.AsItWas;
                    result.Tabs += counter.Opened;
                    result.Passes++;
                    renderer.Dispose();
                    // The tabs of the pages go with the way of drawing that opened them.
                    counter.CloseAll();
                    application.Projects.Clear();
                })
                .GetAwaiter()
                .GetResult();
        }
        finally
        {
            foreach ((string name, string? value) in saved)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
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
