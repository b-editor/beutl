using Beutl.Extensions.AVFoundation.Decoding;
using Beutl.Media;
using Beutl.Media.Decoding;

namespace Beutl.Extensions.AVFoundation.Tests;

// Frames with non-square pixels are stretched to the size that the reader reports.
[TestFixture]
[Platform("MacOSX")]
public class AVFReaderPixelAspectTests
{
    [TestCase("anamorphic-wide.mp4", 256, 64, BitmapColorType.Bgra8888)]
    [TestCase("anamorphic-tall.mp4", 128, 128, BitmapColorType.Bgra8888)]
    [TestCase("anamorphic-hdr.mp4", 256, 64, BitmapColorType.Rgba16161616)]
    // As with the other decoders, the rotation in the track matrix is left out.
    [TestCase("anamorphic-rotated.mp4", 256, 64, BitmapColorType.Bgra8888)]
    public void ReadVideo_NonSquarePixels_FillsTheReportedSize(string fixture, int width, int height, BitmapColorType type)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture);
        using var reader = new AVFReader(path, new MediaOptions(MediaMode.Video), new AVFDecodingExtension());
        Assert.That(reader.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(width, height)));

        // The last read seeks back.
        foreach (int frame in new[] { 0, 15, 2 })
        {
            Assert.That(reader.ReadVideo(frame, out var image), Is.True);
            using (image)
            {
                Bitmap bitmap = image!.Value;
                Assert.That(bitmap.ColorType, Is.EqualTo(type));
                foreach (int y in new[] { 0, height / 2, height - 1 })
                {
                    Assert.That(Green(bitmap, width / 2 - 8, y), Is.LessThan(64), $"dark at row {y}");
                    Assert.That(Green(bitmap, width / 2 + 8, y), Is.GreaterThan(128), $"light at row {y}");
                    Assert.That(Green(bitmap, width - 1, y), Is.GreaterThan(128), $"light at the right edge of row {y}");
                }
            }
        }
    }

    private static int Green(Bitmap bitmap, int x, int y)
    {
        ReadOnlySpan<byte> row = bitmap.GetRow(y);
        return bitmap.ColorType == BitmapColorType.Rgba16161616 ? row[x * 8 + 3] : row[x * 4 + 1];
    }
}
