using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Beutl.Media.Html;
using SkiaSharp;

namespace Beutl.Html.Tests;

/// <summary>
/// An animated GIF, WebP or APNG in an <c>&lt;img&gt;</c> shows the picture of the time of the frame, counted from the start of the clip that
/// holds the image and not by the browser's clock (#5982), a start that follows another clip or counts inside a nested composition included
/// (#6016). The page says what its pictures hold; a frame is read back as the letters of the colors that its pictures show, from left to
/// right.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlPictureTimeCefTests
{
    private static readonly (char Letter, byte B, byte G, byte R)[] s_colors =
    [
        ('R', 0, 0, 255),
        ('G', 0, 255, 0),
        ('B', 255, 0, 0),
        ('Y', 0, 255, 255),
        ('M', 255, 0, 255),
        ('C', 255, 255, 0),
        ('W', 255, 255, 255),
        ('A', 128, 128, 128),
    ];

    private HtmlWorkerProcess? _process;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
    }

    [TearDown]
    public void TearDown() => _process?.Dispose();

    [Test]
    public async Task Each_picture_is_the_one_of_its_time_whatever_was_drawn_before()
    {
        await using HtmlPage page = await OpenAsync(variablesJson: null);

        // The pictures: a GIF, the same GIF in a clip that starts at 1 s, a WebP in a clip that starts at 0.5 s, an APNG that is itself a
        // clip that starts at 0.2 s, a data: GIF, a still PNG, a GIF whose pictures ask for no time, the GIF in a clip that follows another
        // (1.1 s) and the GIF in a clip of a nested composition (1.5 s). The times go on and go back, onto the edges of pictures and past
        // the last round of a file.
        foreach (
            (double time, string shown) in new[]
            {
                (0.05, "RRRGWARRR"),
                (1.25, "YGGBWARGR"),
                (0.15, "GRRGCAGRR"),
                (0.85, "RRRBWABRR"),
                (3.0, "MMBGWARMM"),
                (0.0, "RRRGWARRR"),
                (0.45, "YRRBWAGRR"),
                (2.0, "MGBGWABGY"),
                (1.65, "MYBGWAGYG"),
                (0.35, "BRRBCARRR"),
                (100.0, "MMBRWAGMM"),
            }
        )
        {
            using HtmlPageFrame frame = await page.RenderAsync(time);
            Assert.That(
                Shown(frame, shown.Length),
                Is.EqualTo(shown),
                $"at {time} s: {string.Join("; ", frame.Warnings)}"
            );
        }
    }

    [Test]
    public async Task A_picture_whose_src_the_page_changes_is_the_new_file_at_its_time()
    {
        await using HtmlPage page = await OpenAsync("""{"mode":"change"}""");

        // The first picture is clip.gif before 1 s, other.gif before 2 s and then a still one, and the seek sets its src every time.
        foreach (
            (double time, string shown) in new[]
            {
                (0.15, "G"),
                (1.15, "W"),
                (2.2, "A"),
                (0.45, "Y"),
                (1.05, "C"),
                (0.05, "R"),
            }
        )
        {
            using HtmlPageFrame frame = await page.RenderAsync(time);
            Assert.That(
                Shown(frame, shown.Length),
                Is.EqualTo(shown),
                $"at {time} s: {string.Join("; ", frame.Warnings)}"
            );
        }
    }

    [Test]
    public async Task A_src_that_the_page_sets_while_the_old_file_is_read_is_not_written_over()
    {
        await using HtmlPage page = await OpenAsync("""{"mode":"late"}""");
        // The first seek leaves a timer that gives the first picture other.gif, which runs while clip.gif is still being read.
        using (await page.RenderAsync(0.05)) { }

        using HtmlPageFrame frame = await page.RenderAsync(0.15);
        Assert.That(Shown(frame, 1), Is.EqualTo("W"), string.Join("; ", frame.Warnings));
    }

    [Test]
    public async Task A_large_still_picture_is_not_read_to_its_end()
    {
        // Noise, so that the file is large, and a page that counts the bytes of it that are read through fetch: the worker reads a file that
        // way to find out whether it moves, and the browser loads what the <img> shows by itself.
        string folder = Path.Combine(Path.GetTempPath(), "bhp-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "index.html"), CountingPage);
            string file = Path.Combine(folder, "large.png");
            using (var bitmap = new SKBitmap(1920, 1080, SKColorType.Rgba8888, SKAlphaType.Opaque))
            {
                var noise = new byte[bitmap.ByteCount];
                new Random(1).NextBytes(noise);
                Marshal.Copy(noise, 0, bitmap.GetPixels(), noise.Length);
                using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                using FileStream stream = File.Create(file);
                data.SaveTo(stream);
            }

            await using HtmlPage page = await OpenAsync(variablesJson: null, folder);
            using (await page.RenderAsync(0.05)) { }

            // A seek reports what was read before it.
            using HtmlPageFrame frame = await page.RenderAsync(0.15);
            string report = frame.Warnings.Single(x => x.Contains("read: ", StringComparison.Ordinal));
            long read = long.Parse(
                report[(report.IndexOf("read: ", StringComparison.Ordinal) + "read: ".Length)..],
                CultureInfo.InvariantCulture
            );
            Assert.That(read, Is.GreaterThan(0).And.LessThan(new FileInfo(file).Length / 4), report);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private const string CountingPage = """
        <!doctype html>
        <meta charset="utf-8">
        <img src="large.png" width="20" height="20">
        <script>
          var read = 0;
          var ask = window.fetch;
          window.fetch = function (url) {
            return ask.apply(this, arguments).then(function (response) {
              if (!/large\.png$/.test(String(url))) return response;
              var counted = response.body.pipeThrough(new TransformStream({
                transform: function (chunk, controller) { read += chunk.byteLength; controller.enqueue(chunk); }
              }));
              return new Response(counted, { headers: response.headers });
            });
          };
          window.__hf = { duration: 10, seek: function () { console.error('read: ' + read); } };
        </script>
        """;

    // The colors of the pictures from left to right, each 20 pixels wide; "?" for one that is none of them and "." where nothing is drawn.
    private static string Shown(HtmlPageFrame frame, int count)
    {
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            (byte b, byte g, byte r, byte a) = FrameAssert.Pixel(frame, (i * 20) + 10, 10);
            char letter = a != 255 ? '.' : '?';
            foreach ((char name, byte cb, byte cg, byte cr) in s_colors)
            {
                if (a == 255 && Math.Abs(b - cb) <= 2 && Math.Abs(g - cg) <= 2 && Math.Abs(r - cr) <= 2)
                {
                    letter = name;
                }
            }

            text.Append(letter);
        }

        return text.ToString();
    }

    private Task<HtmlPage> OpenAsync(string? variablesJson, string? folder = null) =>
        new HtmlWorkerClient(_process!).OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = folder ?? CefTestEnvironment.PageFolder("picture-time"),
                Width = 200,
                Height = 100,
                VariablesJson = variablesJson,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = TimeSpan.FromSeconds(10),
            }
        );
}
