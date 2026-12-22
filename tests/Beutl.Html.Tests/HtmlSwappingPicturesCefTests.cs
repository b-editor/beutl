using System.Diagnostics;
using SkiaSharp;

namespace Beutl.Html.Tests;

/// <summary>
/// A page whose large pictures swap at each time holds the picture of its own time (#5958): the frame
/// a capture answers with used to be the one before it, where the picture the page changed to was still
/// being decoded and rastered. The pictures are big enough to be in the browser's way at the frame, and
/// each carries a bar of its own color at the bottom, and the page a square whose color says the time,
/// so a frame of another time is told both ways.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlSwappingPicturesCefTests
{
    // A frame of this page takes milliseconds (more on a machine that is busy); one that stalls waits for the frame timeout.
    private static readonly TimeSpan s_frameTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan s_slowest = TimeSpan.FromSeconds(4);

    // The pictures are 3840 by 2160, at the size of a page of twice 1920 by 1080, so the page shows them
    // at half. A picture of this size is still being decoded and rastered when the frame is asked for,
    // which is where the frame before it used to be drawn instead (#5958).
    private const int PictureWidth = 3840;
    private const int PictureHeight = 2160;

    // The bar at the bottom of picture k, in the page's half scale: 48 pixels of the picture, 24 of the page.
    private const int PageBarY = 1056;

    private readonly string _pageFolder =
        Path.Combine(Path.GetTempPath(), "beutl-swapping-pictures-" + Path.GetRandomFileName());

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_pageFolder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Test]
    public async Task A_frame_shows_the_picture_and_the_time_it_was_asked_for()
    {
        CefTestEnvironment.RequireRenderer();
        WritePage();
        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        await using HtmlPage page = await new HtmlWorkerClient(process).OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = _pageFolder,
            Width = 1920,
            Height = 1080,
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = s_frameTimeout,
        });

        var milliseconds = new List<long>();
        try
        {
            for (int frameNumber = 0; frameNumber < 30; frameNumber++)
            {
                var clock = Stopwatch.StartNew();
                using HtmlPageFrame frame = await page.RenderAsync(frameNumber * 0.5);
                clock.Stop();
                milliseconds.Add(clock.ElapsedMilliseconds);

                // The time the page was sought to, as the page itself works it out from the seconds.
                int index = frameNumber * 5;
                string what = $"frame {frameNumber} at {frameNumber * 0.5} s";
                Assert.That(clock.Elapsed, Is.LessThan(s_slowest), $"{what} took {clock.ElapsedMilliseconds} ms");

                // The square says the time: a frame of the time before it carries its color.
                FrameAssert.AssertPixel(
                    frame, 16, 16, (byte)((index * 37) & 255), (byte)((index >> 8) & 255), (byte)(index & 255), 255);

                // And a time that shows a picture shows that picture's own bar, so the picture is the one of
                // this time, not the one that the page had up before it.
                int layer = index * 5 % 16;
                if (layer % 2 == 0)
                {
                    (byte r, byte g, byte b) = BarColor(layer / 2);
                    FrameAssert.AssertPixel(frame, 960, PageBarY, b, g, r, 255, tolerance: 8);
                }
            }
        }
        finally
        {
            TestContext.Out.WriteLine($"frame times (ms): {string.Join(", ", milliseconds)}");
        }
    }

    private void WritePage()
    {
        CefTestEnvironment.CopyPage("swapping-pictures", _pageFolder);
        for (int k = 0; k < 8; k++)
        {
            WritePicture(Path.Combine(_pageFolder, $"p{k}.jpg"), k);
        }
    }

    // Fills a picture with noise, so that decoding and rastering it takes the browser real work, and paints
    // the bar of its color at the bottom. The noise is settled by the index, so a run is like another.
    private static void WritePicture(string path, int index)
    {
        var info = new SKImageInfo(PictureWidth, PictureHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var bitmap = new SKBitmap(info);
        var noise = new byte[info.BytesSize];
        new Random(1000 + index).NextBytes(noise);
        System.Runtime.InteropServices.Marshal.Copy(noise, 0, bitmap.GetPixels(), noise.Length);

        (byte r, byte g, byte b) = BarColor(index);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint { Color = new SKColor(r, g, b) };
            canvas.DrawRect(0, PictureHeight - 48, PictureWidth, 48, paint);
        }

        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 75);
        using FileStream stream = File.Create(path);
        data.SaveTo(stream);
    }

    // Eight colors that differ where it counts: the bar of a picture is told from the bar of another.
    private static readonly byte[][] s_barColors =
    {
        new byte[] { 255, 0, 0 },
        new byte[] { 0, 255, 0 },
        new byte[] { 0, 0, 255 },
        new byte[] { 255, 255, 0 },
        new byte[] { 255, 0, 255 },
        new byte[] { 0, 255, 255 },
        new byte[] { 255, 128, 0 },
        new byte[] { 128, 0, 255 },
    };

    private static (byte R, byte G, byte B) BarColor(int index)
    {
        byte[] rgb = s_barColors[index & 7];
        return (rgb[0], rgb[1], rgb[2]);
    }
}
