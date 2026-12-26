using System.Diagnostics;
using System.Globalization;
using System.Text;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// Measures what it costs to ask a page how it paints its clips at a time, which the scene does for each frame it draws, against
/// what drawing the clips in one render costs, on pages with more and more in them: the question is a snapshot of the browser's
/// document, so it grows with the page.
/// Run it on its own: <c>dotnet test -c Release --filter FullyQualifiedName~HtmlPaintOrderCostBenchmark</c>, with BEUTL_HTML_BENCH_OUT
/// set to a file for the table.
/// </summary>
[TestFixture]
[Explicit("A measurement, not a check.")]
[NonParallelizable]
public sealed class HtmlPaintOrderCostBenchmark
{
    [Test]
    public async Task Measure_what_asking_for_the_order_costs_beside_one_render_on_pages_of_different_size()
    {
        CefTestEnvironment.RequireRenderer();
        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        var client = new HtmlWorkerClient(process);
        string scratch = Path.Combine(Path.GetTempPath(), "beutl-html-order-cost-" + Guid.NewGuid().ToString("N"));
        var report = new StringBuilder();
        report.AppendLine(
            CultureInfo.InvariantCulture,
            $"1280x720, 4 clips, {Environment.ProcessorCount} logical processors, {Environment.OSVersion}"
        );
        report.AppendLine(
            "| boxes in the page | asking for the order (ms) | one render of the page and its 4 clips (ms) | grouped: both (ms) | clip by clip: 5 renders (ms) | grouped, against clip by clip |"
        );
        report.AppendLine("|---|---|---|---|---|---|");

        try
        {
            foreach (int boxes in new[] { 0, 1000, 5000, 20000 })
            {
                string folder = Path.Combine(scratch, "boxes-" + boxes.ToString(CultureInfo.InvariantCulture));
                Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), Page(boxes));
                await using HtmlPage page = await client.OpenPageAsync(
                    new HtmlPageOptions
                    {
                        RootDirectory = folder,
                        Width = 1280,
                        Height = 720,
                        ReadyTimeout = TimeSpan.FromSeconds(60),
                        FrameTimeout = TimeSpan.FromSeconds(60),
                    }
                );
                HtmlClipSet everything = HtmlClipSet.Create(true, ["stripes", "glass", "mult", "label"]);

                // A frame asks for the order, and then draws: the two take turns on the page as they do in the scene.
                for (int i = 0; i < 12; i++)
                {
                    await page.QueryPaintOrderAsync(i / 30.0, null, CancellationToken.None);
                    using HtmlPageFrame warm = await page.RenderAsync(
                        i / 30.0,
                        null,
                        everything,
                        CancellationToken.None
                    );
                }

                var ask = new List<double>();
                var draw = new List<double>();
                var alone = new List<double>();
                for (int i = 0; i < 60; i++)
                {
                    double seconds = 0.5 + (i / 30.0);
                    var watch = Stopwatch.StartNew();
                    IReadOnlyDictionary<string, int> order = await page.QueryPaintOrderAsync(
                        seconds,
                        null,
                        CancellationToken.None
                    );
                    ask.Add(watch.Elapsed.TotalMilliseconds);
                    watch.Restart();
                    using HtmlPageFrame frame = await page.RenderAsync(
                        seconds,
                        null,
                        everything,
                        CancellationToken.None
                    );
                    draw.Add(watch.Elapsed.TotalMilliseconds);
                    Assert.That(order, Has.Count.EqualTo(4));

                    // The way before groups: the page and each clip, one render each.
                    watch.Restart();
                    foreach (string clip in new[] { "", "stripes", "glass", "mult", "label" })
                    {
                        using HtmlPageFrame one = await page.RenderAsync(seconds, null, clip, CancellationToken.None);
                    }

                    alone.Add(watch.Elapsed.TotalMilliseconds);
                }

                double asked = Median(ask);
                double drawn = Median(draw);
                double oneByOne = Median(alone);
                report.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"| {boxes} | {asked:0.0} | {drawn:0.0} | {asked + drawn:0.0} | {oneByOne:0.0} | {(asked + drawn) / oneByOne:P0} |"
                );
            }
        }
        finally
        {
            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }
        }

        TestContext.Out.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("BEUTL_HTML_BENCH_OUT") is { Length: > 0 } output)
        {
            await File.AppendAllTextAsync(output, report.ToString() + Environment.NewLine);
        }
    }

    private static double Median(List<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted[sorted.Length / 2];
    }

    // The composition of the other benchmarks, with some small boxes in its first clip.
    private static string Page(int boxes)
    {
        var cells = new StringBuilder();
        for (int i = 0; i < boxes; i++)
        {
            cells.Append("<i></i>");
        }

        return $$"""
            <!doctype html>
            <html>
            <head>
            <meta charset="utf-8">
            <style>
              html, body { margin: 0; background: transparent; }
              #root { position: relative; width: 1280px; height: 720px; }
              .clip { position: absolute; }
              #stripes { left: 0; top: 0; width: 1280px; height: 720px; z-index: 1; background: rgb(0, 120, 200); overflow: hidden; }
              #stripes i { display: inline-block; width: 6px; height: 6px; margin: 1px; background: rgb(255, 255, 255); }
              #glass { left: 80px; top: 120px; width: 480px; height: 360px; z-index: 2; background: rgba(255, 255, 255, 0.15); }
              #mult { left: 700px; top: 60px; width: 420px; height: 300px; z-index: 3; background: rgb(255, 200, 100); mix-blend-mode: multiply; }
              #label { top: 560px; width: 180px; height: 90px; z-index: 4; background: rgb(255, 255, 255); }
            </style>
            </head>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="4" data-width="1280" data-height="720">
              <div id="stripes" class="clip" data-start="0" data-duration="4" data-track-index="0">{{cells}}</div>
              <div id="glass" class="clip" data-start="0" data-duration="4" data-track-index="1"></div>
              <div id="mult" class="clip" data-start="0" data-duration="4" data-track-index="2"></div>
              <div id="label" class="clip" data-start="0" data-duration="4" data-track-index="3"></div>
            </div>
            <script>
              window.__hf = {
                duration: 4,
                seek: function (t) { document.getElementById('label').style.left = (30 + t * 240) + 'px'; }
              };
            </script>
            </body>
            </html>
            """;
    }
}
