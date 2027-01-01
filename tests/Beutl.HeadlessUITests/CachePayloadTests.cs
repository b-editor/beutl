using Beutl.Media;
using Beutl.Models;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class CachePayloadTests
{
    [TestCase(nameof(CacheFormat.Bgra8888), 321, 181)]
    [TestCase(nameof(CacheFormat.LinearRgbaF16), 321, 181)]
    [TestCase(nameof(CacheFormat.I420), 641, 361)]
    [TestCase(nameof(CacheFormat.I420), 640, 360)]
    public void A_compressed_frame_is_smaller_and_decodes_to_the_same_picture(string formatName, int width, int height)
    {
        CacheFormat format = Enum.Parse<CacheFormat>(formatName);
        byte[] pixels = Gradient(CachePayload.GetPixelLength(width, height, format), 1);
        CachePayload compressed = Create(pixels, width, height, format);
        var plain = new CachePayload(pixels.Length, width, height, format);
        pixels.CopyTo(plain.Data);
        try
        {
            Assert.That(compressed.StripLengths, Is.Not.Null);
            Assert.That(compressed.DataLength, Is.LessThan(pixels.Length));
            using Bitmap expected = plain.DecodeBitmap(), actual = compressed.DecodeBitmap();
            for (int y = 0; y < height; y++)
                Assert.That(actual.GetRow<byte>(y).SequenceEqual(expected.GetRow<byte>(y)), Is.True, $"row {y}");
        }
        finally
        {
            compressed.Release();
            plain.Release();
        }
    }

    [Test]
    public void Noise_stays_as_it_is()
    {
        byte[] pixels = new byte[320 * 180 * 4];
        new Random(1).NextBytes(pixels);
        CachePayload payload = Create(pixels, 320, 180, CacheFormat.Bgra8888);

        Assert.That(payload.StripLengths, Is.Null);
        Assert.That(payload.Data.SequenceEqual(pixels), Is.True);
        payload.Release();
    }

    internal static byte[] Gradient(int rowLength, int rows)
    {
        byte[] pixels = new byte[rowLength * rows];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(i / 97);
        return pixels;
    }

    internal static unsafe CachePayload Create(byte[] pixels, int width, int height, CacheFormat format)
    {
        int stride = format switch { CacheFormat.I420 => width, CacheFormat.LinearRgbaF16 => width * 8, _ => width * 4 };
        fixed (byte* data = pixels)
            return CachePayload.Create(data, stride, width, height, format);
    }
}
