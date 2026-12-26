using SkiaSharp;

namespace Beutl.Html.Tests;

/// <summary>
/// A frame holds the picture of its own time, also where the page shows something for the first time that takes the browser a while to
/// draw, such as a large picture at a cut (#5958): without <c>run-all-compositor-stages-before-draw</c> the two animation frames that the
/// worker waits for can be over while the new picture is still decoded and rastered, and the frame that it asks for is the one before.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlPictureSwapCefTests
{
    // Each a picture of 3840 by 2160 that no frame before showed, so that every frame has one to decode.
    private const int Pictures = 24;

    // A square in the corner says the time of the frame, and the middle of the picture which picture it is.
    private const string Page = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <style>
          html, body { margin: 0; background: #000; }
          .picture { position: absolute; inset: 0; visibility: hidden; background-size: cover; }
          #time { position: fixed; left: 0; top: 0; width: 64px; height: 64px; }
        </style>
        </head>
        <body>
        <div id="pictures"></div>
        <div id="time"></div>
        <script>
          var pictures = [];
          for (var i = 0; i < 24; i++) {
            var div = document.createElement('div');
            div.className = 'picture';
            div.style.backgroundImage = 'url(' + i + '.jpg)';
            document.getElementById('pictures').appendChild(div);
            pictures.push(div);
          }
          window.__hf = {
            duration: 10,
            seek: function (t) {
              var k = Math.round(t * 10);
              pictures.forEach(function (p, i) { p.style.visibility = i === k ? 'visible' : 'hidden'; });
              document.getElementById('time').style.background = 'rgb(' + k * 10 + ', ' + (255 - k * 10) + ', 100)';
            }
          };
        </script>
        </body>
        </html>
        """;

    private string? _folder;
    private HtmlWorkerProcess? _process;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _folder = Path.Combine(Path.GetTempPath(), "bhs-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "index.html"), Page);
        WritePictures(_folder);
    }

    [TearDown]
    public void TearDown()
    {
        _process?.Dispose();
        if (_folder is not null && Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Test]
    public async Task A_large_picture_that_a_frame_shows_for_the_first_time_is_in_that_frame()
    {
        await using HtmlPage page = await new HtmlWorkerClient(_process!).OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = _folder!,
                Width = 1920,
                Height = 1080,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = TimeSpan.FromSeconds(20),
            }
        );

        var wrong = new List<string>();
        for (int k = 0; k < Pictures; k++)
        {
            using HtmlPageFrame frame = await page.RenderAsync(k / 10.0);
            (byte b, byte g, byte r, byte _) = FrameAssert.Pixel(frame, 32, 32);
            (byte pb, byte pg, byte pr, byte _) = FrameAssert.Pixel(frame, 960, 540);
            (byte mr, byte mg, byte mb) = Middle(k);
            if (
                Math.Abs(r - (k * 10)) > 2
                || Math.Abs(g - (255 - (k * 10))) > 2
                || Math.Abs(b - 100) > 2
                || Math.Abs(pr - mr) > 12
                || Math.Abs(pg - mg) > 12
                || Math.Abs(pb - mb) > 12
            )
            {
                wrong.Add($"frame {k}: the square is R{r} G{g} B{b}, the picture R{pr} G{pg} B{pb}");
            }
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} of {Pictures} frames hold another time's picture");
    }

    private static (byte R, byte G, byte B) Middle(int picture) =>
        ((byte)((picture % 5 * 50) + 20), (byte)((picture / 5 * 50) + 20), 200);

    // Noise, which is slow to decode, and a solid square in the middle that says which picture it is.
    private static void WritePictures(string folder)
    {
        using var noise = new SKBitmap(new SKImageInfo(3840, 2160, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var random = new Random(5958);
        random.NextBytes(noise.GetPixelSpan());
        using var canvas = new SKCanvas(noise);
        using var paint = new SKPaint();
        for (int i = 0; i < Pictures; i++)
        {
            (byte r, byte g, byte b) = Middle(i);
            paint.Color = new SKColor(r, g, b);
            canvas.DrawRect(SKRect.Create(1720, 880, 400, 400), paint);
            using SKData jpeg = noise.Encode(SKEncodedImageFormat.Jpeg, 80);
            using var file = File.Create(Path.Combine(folder, $"{i}.jpg"));
            jpeg.SaveTo(file);
        }
    }
}
