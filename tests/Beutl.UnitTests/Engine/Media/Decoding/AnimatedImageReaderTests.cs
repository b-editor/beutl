using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media.Decoding;

// Skia's RepetitionCount counts the repetitions after the first pass; a GIF without a loop extension plays once.
[TestFixture]
public class AnimatedImageReaderTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"beutl-animated-image-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void APlayOnceGif_AnimatesOnceAndThenShowsNothing()
    {
        using var reader = Open(CreateGif(loopCount: null));

        Assert.Multiple(() =>
        {
            Assert.That(ReadPixel(reader, 0), Is.EqualTo(SKColors.Black));
            Assert.That(ReadPixel(reader, 1), Is.EqualTo(SKColors.White));
            Assert.That(reader.ReadVideo(2, out _), Is.False);
        });
    }

    [Test]
    public void AGifThatRepeatsOnce_PlaysTwoPasses()
    {
        using var reader = Open(CreateGif(loopCount: 1));

        Assert.Multiple(() =>
        {
            Assert.That(ReadPixel(reader, 2), Is.EqualTo(SKColors.Black));
            Assert.That(ReadPixel(reader, 3), Is.EqualTo(SKColors.White));
            Assert.That(reader.ReadVideo(4, out _), Is.False);
        });
    }

    [Test]
    public void AGifThatLoopsForever_KeepsAnimating()
    {
        using var reader = Open(CreateGif(loopCount: 0));

        Assert.That(ReadPixel(reader, 101), Is.EqualTo(SKColors.White));
    }

    [Test]
    public void Each_frame_lasts_for_its_own_delay_across_repetitions()
    {
        using var reader = Open(CreateGif(loopCount: 1, blackDelay: 15, whiteDelay: 10));

        Assert.That(reader.VideoInfo.FrameRate, Is.EqualTo(new Rational(20)));
        Assert.That(reader.VideoInfo.NumFrames, Is.EqualTo(5));
        SKColor[] cycle = [SKColors.Black, SKColors.Black, SKColors.Black, SKColors.White, SKColors.White];
        Assert.That(Enumerable.Range(0, 10).Select(i => ReadPixel(reader, i)), Is.EqualTo(cycle.Concat(cycle)));
        Assert.That(reader.ReadVideo(10, out _), Is.False);
    }

    [Test]
    public void WebP_frame_boundaries_use_milliseconds()
    {
        // Two lossless 1 × 1 images with 75 ms and 125 ms delays, looping indefinitely.
        string path = Path.Combine(_directory, "variable.webp");
        File.WriteAllBytes(path,
        [
            .. "RIFF"u8, 132, 0, 0, 0, .. "WEBPVP8X"u8, 10, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            .. "ANIM"u8, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            .. "ANMF"u8, 38, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 75, 0, 0, 2,
            .. "VP8L"u8, 14, 0, 0, 0, 0x2f, 0, 0, 0, 0, 7, 0x10, 0x11, 0xfd, 0x0f, 0x44, 0x44, 0xff, 3,
            .. "ANMF"u8, 42, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 125, 0, 0, 2,
            .. "VP8L"u8, 17, 0, 0, 0, 0x2f, 0, 0, 0, 0, 7, 0xd0, 0xff, 0xfe, 0xf7, 0xbf, 0xff, 0x81, 0x88, 0xe8, 0x7f, 0, 0,
        ]);
        using var reader = new AnimatedImageReader(path);
        Assert.That(reader.VideoInfo.FrameRate, Is.EqualTo(new Rational(40)));
        Assert.That(reader.VideoInfo.NumFrames, Is.EqualTo(8));
        Assert.That(ReadPixel(reader, 2), Is.EqualTo(SKColors.Black));
        Assert.That(ReadPixel(reader, 3), Is.EqualTo(SKColors.White));
        Assert.That(ReadPixel(reader, 7), Is.EqualTo(SKColors.White));
        Assert.That(ReadPixel(reader, 8), Is.EqualTo(SKColors.Black));
    }

    [Test]
    public void A_long_last_hold_does_not_hide_the_middle_frame()
    {
        using var reader = Open(CreateGif(loopCount: null, finalHold: 80));

        Assert.That(reader.VideoInfo.NumFrames, Is.EqualTo(10));
        Assert.That(ReadPixel(reader, 0), Is.EqualTo(SKColors.Black));
        Assert.That(ReadPixel(reader, 1), Is.EqualTo(SKColors.White));
        Assert.That(ReadPixel(reader, 2), Is.EqualTo(SKColors.Black));
        Assert.That(ReadPixel(reader, 9), Is.EqualTo(SKColors.Black));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_translucent_WebP_frame_is_composited_once(bool sequential)
    {
        var half = new SKColor(255, 0, 0, 128);
        string path = Path.Combine(_directory, "translucent.webp");
        File.WriteAllBytes(path, CreateWebP(4, (0, 2, half), (2, 2, half), (2, 2, SKColors.Blue)));
        using var reader = new AnimatedImageReader(path);
        if (sequential)
            Assert.That(ReadPixel(reader, 0).Alpha, Is.EqualTo(128));

        Assert.That(reader.ReadVideo(1, out Ref<Bitmap>? image), Is.True);
        using (image)
        {
            Assert.That(image!.Value.SKBitmap.GetPixel(0, 0).Alpha, Is.EqualTo(128));
            Assert.That(image.Value.SKBitmap.GetPixel(3, 0).Alpha, Is.EqualTo(128));
        }

        Assert.That(ReadPixel(reader, 2).Alpha, Is.EqualTo(128));
    }

    // An animation of strips one pixel high that are blended over what is below them and kept.
    private static byte[] CreateWebP(int width, params (int X, int Width, SKColor Color)[] frames)
    {
        const int height = 1;
        var body = new List<byte>("WEBP"u8.ToArray());
        body.AddRange(RiffChunk("VP8X", [0x12, 0, 0, 0, .. Int24(width - 1), .. Int24(height - 1)]));
        body.AddRange(RiffChunk("ANIM", [0, 0, 0, 0, 0, 0]));
        foreach ((int x, int frameWidth, SKColor color) in frames)
        {
            using var bitmap = new SKBitmap(new SKImageInfo(frameWidth, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            bitmap.Erase(color);
            using SKPixmap pixmap = bitmap.PeekPixels();
            using SKData data = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 100));
            byte[] still = data.ToArray();
            int start = still.AsSpan().IndexOf("VP8L"u8);
            int length = BitConverter.ToInt32(still, start + 4);
            body.AddRange(RiffChunk("ANMF",
            [
                .. Int24(x / 2), .. Int24(0), .. Int24(frameWidth - 1), .. Int24(height - 1), .. Int24(100), 0,
                .. RiffChunk("VP8L", still.AsSpan(start + 8, length).ToArray()),
            ]));
        }

        return RiffChunk("RIFF", [.. body]);
    }

    private static byte[] Int24(int value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16)];

    private static byte[] RiffChunk(string type, byte[] data)
        => [.. System.Text.Encoding.ASCII.GetBytes(type), .. BitConverter.GetBytes(data.Length), .. data,
            .. data.Length % 2 == 1 ? new byte[1] : []];

    private AnimatedImageReader Open(byte[] gif)
    {
        string file = Path.Combine(_directory, "two-frames.gif");
        File.WriteAllBytes(file, gif);
        return new AnimatedImageReader(file);
    }

    private static SKColor ReadPixel(AnimatedImageReader reader, int frame)
    {
        Assert.That(reader.ReadVideo(frame, out Ref<Bitmap>? image), Is.True, $"frame {frame}");
        using (image)
        {
            return image!.Value.SKBitmap.GetPixel(0, 0);
        }
    }

    // Delays are in hundredths of a second. A loop
    // count adds the NETSCAPE2.0 extension; 0 there means to loop forever.
    private static byte[] CreateGif(ushort? loopCount, byte blackDelay = 10, byte whiteDelay = 10, byte finalHold = 0)
    {
        byte[] loop = loopCount is { } count
            ? [0x21, 0xFF, 11, .. "NETSCAPE2.0"u8, 3, 1, (byte)count, (byte)(count >> 8), 0]
            : [];
        return
        [
            .. "GIF89a"u8, 1, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF,
            .. loop,
            .. Frame(0, blackDelay),
            .. Frame(1, whiteDelay),
            .. finalHold == 0 ? Array.Empty<byte>() : Frame(0, finalHold),
            0x3B,
        ];
    }

    // The LZW data is a clear code, the color index and the end code.
    private static byte[] Frame(int colorIndex, byte delay)
        => [0x21, 0xF9, 4, 0, delay, 0, 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, colorIndex == 0 ? (byte)0x44 : (byte)0x4C, 1, 0];
}
