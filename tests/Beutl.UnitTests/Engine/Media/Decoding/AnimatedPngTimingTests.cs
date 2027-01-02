using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Decoding.APNG;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media.Decoding;

[TestFixture]
public class AnimatedPngTimingTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"beutl-apng-timing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void Each_frame_lasts_for_its_own_delay_across_plays()
    {
        using AnimatedPngReader reader = Open(2, (15, 100), (1, 10));

        Assert.That(reader.VideoInfo.FrameRate, Is.EqualTo(new Rational(20)));
        Assert.That(reader.VideoInfo.NumFrames, Is.EqualTo(5));
        int[] cycle = [0, 0, 0, 1, 1];
        Assert.That(Enumerable.Range(0, 10).Select(i => ReadFrame(reader, i)), Is.EqualTo(cycle.Concat(cycle)));
        Assert.That(reader.ReadVideo(10, out _), Is.False);
        Assert.That(reader.ReadVideo(-1, out _), Is.False);
    }

    [Test]
    public void A_long_last_hold_does_not_hide_the_middle_frame()
    {
        using AnimatedPngReader reader = Open(0, (1, 10), (1, 10), (8, 10));

        Assert.That(reader.VideoInfo.NumFrames, Is.EqualTo(10));
        Assert.That(new[] { 0, 1, 2, 9, 10, 11 }.Select(i => ReadFrame(reader, i)), Is.EqualTo(new[] { 0, 1, 2, 2, 0, 1 }));
    }

    [Test]
    public void Equal_delays_keep_one_sample_for_each_frame()
    {
        using AnimatedPngReader reader = Open(0, (1001, 30000), (1001, 30000));

        Assert.That(reader.VideoInfo.FrameRate, Is.EqualTo(new Rational(30000, 1001)));
        Assert.That(reader.VideoInfo.NumFrames, Is.EqualTo(2));
        Assert.That(ReadFrame(reader, 1), Is.EqualTo(1));
    }

    // The grid that meets every boundary of these two delays is too fine to use.
    [Test]
    public void Unrelated_delays_are_sampled_every_millisecond()
    {
        using AnimatedPngReader reader = Open(0, (1000, 9973), (1000, 9967));

        Assert.That(reader.VideoInfo.FrameRate, Is.EqualTo(new Rational(1000)));
        Assert.That(ReadFrame(reader, 100), Is.EqualTo(0));
        Assert.That(ReadFrame(reader, 101), Is.EqualTo(1));
        Assert.That(ReadFrame(reader, 201), Is.EqualTo(0));
    }

    private static int ReadFrame(AnimatedPngReader reader, int frame)
    {
        Assert.That(reader.ReadVideo(frame, out Ref<Bitmap>? image), Is.True, $"frame {frame}");
        using (image)
        {
            SKColor color = image!.Value.SKBitmap.GetPixel(0, 0);
            return color.Red;
        }
    }

    // One pixel for each frame, whose red is the frame's index.
    private AnimatedPngReader Open(int plays, params (int Numerator, int Denominator)[] delays)
    {
        var file = new List<byte>(Frame.Signature);
        file.AddRange(Chunk("IHDR", [.. Int(1), .. Int(1), 8, 6, 0, 0, 0]));
        file.AddRange(Chunk("acTL", [.. Int(delays.Length), .. Int(plays)]));
        int sequence = 0;
        for (int i = 0; i < delays.Length; i++)
        {
            file.AddRange(Chunk("fcTL",
            [
                .. Int(sequence++), .. Int(1), .. Int(1), .. Int(0), .. Int(0),
                .. Short(delays[i].Numerator), .. Short(delays[i].Denominator), 0, 0,
            ]));
            file.AddRange(i == 0 ? Chunk("IDAT", Pixel(i)) : Chunk("fdAT", [.. Int(sequence++), .. Pixel(i)]));
        }

        file.AddRange(Chunk("IEND", []));
        string path = Path.Combine(_directory, "test.apng");
        File.WriteAllBytes(path, [.. file]);
        return new AnimatedPngReader(path);
    }

    private static byte[] Pixel(int red)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write([0, (byte)red, 0, 0, 255]);
        return output.ToArray();
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        byte[] body = [.. Encoding.ASCII.GetBytes(type), .. data];
        return [.. Int(data.Length), .. body, .. Int((int)CrcHelper.Calculate(body))];
    }

    private static byte[] Int(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Short(int value) => [(byte)(value >> 8), (byte)value];
}
