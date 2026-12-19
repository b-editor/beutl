using System.Diagnostics;
using System.Globalization;
using System.Text;
using Beutl.Configuration;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Graphics;

namespace Beutl.Html.Tests;

/// <summary>
/// Measures what a frame of an HTML clip costs as the renderer sees it, at 1080p and 4K: the page asked for the frame (the page
/// draws, and the pixels reach the engine), and the renderer drawing a frame that it already has (Skia gets the pixels to the GPU
/// and draws them). Run it on its own with <c>BEUTL_HTML_BENCH_OUT</c> set to a file for the table.
/// </summary>
/// <remarks>
/// <c>BEUTL_HTML_SHARED_TEXTURE=0</c> keeps every frame on the CPU path; <c>1</c> (the default) takes shared textures where the
/// operating system gives them.
/// </remarks>
[TestFixture]
[NonParallelizable]
[Explicit("A measurement, not a check.")]
public sealed class HtmlHostFrameBenchmark
{
    [TestCase(1920, 1080)]
    [TestCase(3840, 2160)]
    public void Measure_what_a_frame_costs_at_this_size(int width, int height)
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        var provider = new CefHtmlPageProvider(client: new HtmlWorkerClient(process));
        var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };
        var report = new StringBuilder();

        var fetch = new List<double>();
        var cold = new List<double>();
        var warm = new List<double>();
        const int Frames = 60;
        RenderThread.Dispatcher.InvokeAsync(() =>
        {
            var project = new Project();
            _ = new BeutlApplication { Projects = { project } };
            var scene = new Scene(width, height, "HTML");
            project.Items.Add(scene);
            var clip = new HtmlClip { Source = { Value = HtmlSource.Open(CefTestEnvironment.PageFolder("perf-scene")) } };
            var element = new Element { Start = { Value = MediaTime.Zero }, Length = { Value = MediaTime.FromSeconds(10) } };
            element.AddObject(clip);
            scene.Children.Add(element);
            var fonts = new FontConfig();
            fonts.FontDirectories.Clear();
            using var renderer = new SceneRenderer(
                scene, new SceneRenderServices(new FontManager(fonts), decoders), RenderIntent.Preview, 1f);

            // One frame of the scene at a time: the frame service keeps a page's frames by the frame they fall on, so a step
            // shorter than a frame would ask for the same frame twice.
            double fps = scene.GetFrameRate().ToDouble();
            double Time(int i) => 1 + i / fps;
            for (int i = 0; i < 12; i++)
            {
                renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(Time(100 + i))));
                using Bitmap warmup = renderer.Snapshot();
            }

            // The page alone: what it takes to have a frame in the engine, as the frame service asks for it.
            using (IHtmlPage page = provider.Open(new HtmlPageRequest(CefTestEnvironment.PageFolder("perf-scene"), "index.html", width, height), CancellationToken.None))
            {
                for (int i = 0; i < 8; i++)
                {
                    page.Render(Time(200 + i), "{}", CancellationToken.None).Dispose();
                }

                for (int i = 0; i < Frames; i++)
                {
                    var watch = Stopwatch.StartNew();
                    using Bitmap frame = page.Render(Time(300 + i), "{}", CancellationToken.None);
                    fetch.Add(watch.Elapsed.TotalMilliseconds);
                }
            }

            // The renderer on frames it has not seen: the page is asked, and the frame is drawn.
            for (int i = 0; i < Frames; i++)
            {
                var watch = Stopwatch.StartNew();
                renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(Time(i))));
                using Bitmap frame = renderer.Snapshot();
                cold.Add(watch.Elapsed.TotalMilliseconds);
                if (i == Frames - 1)
                {
                    int opaque = 0;
                    ReadOnlySpan<byte> pixels = frame.GetPixelSpan();
                    for (int p = 3; p < pixels.Length; p += 4)
                    {
                        if (pixels[p] != 0)
                        {
                            opaque++;
                        }
                    }

                    TestContext.Out.WriteLine($"drawn pixels in the last cold frame: {opaque} of {pixels.Length / 4}; clip error: {clip.RenderError ?? "none"}");
                    Assert.That(opaque, Is.GreaterThan(1000), "The clip draws something.");
                }
            }

            // The last few frames again, in turn, which the frame service still keeps (it holds a few seconds' worth at 1080p, a
            // handful at 4K; going through all of them in order would push each out before it came round): only the drawing is left.
            for (int i = 0; i < Frames; i++)
            {
                var watch = Stopwatch.StartNew();
                renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(Time(Frames - 1 - i % 3))));
                using Bitmap frame = renderer.Snapshot();
                warm.Add(watch.Elapsed.TotalMilliseconds);
            }
        }).GetAwaiter().GetResult();

        string Cell(List<double> values)
        {
            double[] sorted = [.. values.Order()];
            return string.Create(CultureInfo.InvariantCulture, $"{values.Average():0.00} (median {sorted[sorted.Length / 2]:0.00}, p95 {sorted[(int)(sorted.Length * 0.95)]:0.00})");
        }

        report.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {width}x{height} | {Environment.GetEnvironmentVariable("BEUTL_HTML_SHARED_TEXTURE") ?? "default"} | {Frames} | {Cell(fetch)} | {Cell(cold)} | {Cell(warm)} | {Cell(cold.Zip(warm, (c, w) => c - w).ToList())} |"));
        TestContext.Out.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("BEUTL_HTML_BENCH_OUT") is { Length: > 0 } output)
        {
            File.AppendAllText(output, report.ToString());
        }
    }
}
