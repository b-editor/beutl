using System.Globalization;
using System.Text;

namespace Beutl.Html.Tests;

/// <summary>
/// Measures what a frame costs: seeking and settling, the begin frame and the paint, and the copy out of the worker.
/// Run it on its own: <c>dotnet test --filter FullyQualifiedName~HtmlFrameCostBenchmark</c>, with BEUTL_HTML_BENCH_OUT set to a file for the table.
/// </summary>
[TestFixture]
[Explicit("A measurement, not a check.")]
public class HtmlFrameCostBenchmark
{
    [Test]
    public async Task Measure_the_cost_of_a_frame_at_720p_and_1080p()
    {
        CefTestEnvironment.RequireRenderer();
        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        var client = new HtmlWorkerClient(process);
        var report = new StringBuilder();
        report.AppendLine(
            $"CEF {CefPin.Version}, {Environment.OSVersion}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} logical processors"
        );
        report.AppendLine(
            "| size | scale | frames | seek+settle (ms) | begin frame + paint (ms) | worker total (ms) | copy to host (ms) | host total (ms) | frames per second |"
        );
        report.AppendLine("|---|---|---|---|---|---|---|---|---|");

        foreach ((int width, int height, float scale) in new[] { (1280, 720, 1f), (1920, 1080, 1f), (960, 540, 2f) })
        {
            await using HtmlPage page = await client.OpenPageAsync(
                new HtmlPageOptions
                {
                    RootDirectory = CefTestEnvironment.PageFolder("perf-scene"),
                    Width = width,
                    Height = height,
                    DeviceScaleFactor = scale,
                    ReadyTimeout = TimeSpan.FromSeconds(30),
                    FrameTimeout = TimeSpan.FromSeconds(30),
                }
            );

            for (int i = 0; i < 20; i++)
            {
                using HtmlPageFrame warm = await page.RenderAsync(i / 60.0);
            }

            const int Frames = 300;
            var seek = new List<double>();
            var paint = new List<double>();
            var worker = new List<double>();
            var copy = new List<double>();
            var total = new List<double>();
            for (int i = 0; i < Frames; i++)
            {
                using HtmlPageFrame frame = await page.RenderAsync(0.5 + i / 60.0);
                seek.Add(frame.Timings.Seek);
                paint.Add(frame.Timings.Paint);
                worker.Add(frame.Timings.Worker);
                copy.Add(frame.Timings.Transfer);
                total.Add(frame.Timings.Total);
            }

            string Cell(List<double> values)
            {
                double[] sorted = [.. values.Order()];
                double mean = values.Average();
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{mean:0.00} (median {sorted[sorted.Length / 2]:0.00}, p95 {sorted[(int)(sorted.Length * 0.95)]:0.00})"
                );
            }

            report.AppendLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"| {width}x{height} | {scale:0.#} | {Frames} | {Cell(seek)} | {Cell(paint)} | {Cell(worker)} | {Cell(copy)} | {Cell(total)} | {1000.0 / total.Average():0.0} |"
                )
            );
        }

        TestContext.Out.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("BEUTL_HTML_BENCH_OUT") is { Length: > 0 } output)
        {
            await File.WriteAllTextAsync(output, report.ToString());
        }
    }
}
