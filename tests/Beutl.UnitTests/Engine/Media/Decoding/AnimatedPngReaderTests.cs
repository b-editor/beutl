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
public class AnimatedPngReaderTests
{
    private const byte Keep = 0, Clear = 1, Restore = 2;
    private const byte Source = 0, Over = 1;

    private static readonly SKColor s_red = SKColors.Red, s_green = SKColors.Lime, s_blue = SKColors.Blue;

    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"beutl-animated-png-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [TestCase(Source)]
    [TestCase(Over)]
    public void A_sub_rectangle_keeps_the_pixels_around_it(byte blend)
    {
        using AnimatedPngReader reader = Open(new Part(0, 4, s_red), new Part(1, 2, s_green, Blend: blend), new Part(3, 1, s_blue, Blend: blend));

        AssertRow(reader, 1, s_red, s_green, s_green, s_red);
        AssertRow(reader, 2, s_red, s_green, s_green, s_blue);
        // Reading backward composes from the start again.
        AssertRow(reader, 1, s_red, s_green, s_green, s_red);
    }

    [Test]
    public void The_first_frame_lies_on_a_transparent_canvas()
    {
        using AnimatedPngReader reader = Open(new Part(1, 1, s_red, Blend: Over), new Part(2, 1, s_green));

        AssertRow(reader, 0, default, s_red, default, default);
    }

    [Test]
    public void Source_replaces_and_over_blends()
    {
        var half = new SKColor(0, 0, 255, 128);
        using AnimatedPngReader reader = Open(new Part(0, 4, s_red), new Part(0, 1, half, Blend: Source), new Part(1, 1, half, Blend: Over));

        ReadPixel(reader, 1, 0);
        SKColor replaced = ReadPixel(reader, 2, 0);
        SKColor blended = ReadPixel(reader, 2, 1);
        Assert.Multiple(() =>
        {
            Assert.That(replaced.Alpha, Is.EqualTo(128));
            Assert.That(replaced.Red, Is.Zero);
            Assert.That(blended.Alpha, Is.EqualTo(255));
            Assert.That(blended.Red, Is.EqualTo(127).Within(2));
            Assert.That(blended.Blue, Is.EqualTo(128).Within(2));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Background_disposal_clears_only_the_frame_area(bool sequential)
    {
        using AnimatedPngReader reader = Open(new Part(0, 4, s_red), new Part(1, 2, s_green, Clear), new Part(3, 1, s_blue, Blend: Over));

        if (sequential)
        {
            AssertRow(reader, 1, s_red, s_green, s_green, s_red);
            AssertRow(reader, 1, s_red, s_green, s_green, s_red);
        }

        AssertRow(reader, 2, s_red, default, default, s_blue);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Previous_disposal_restores_what_was_under_the_frame(bool sequential)
    {
        using AnimatedPngReader reader = Open(new Part(0, 4, s_red), new Part(1, 2, s_green, Restore),
            new Part(0, 1, s_blue, Restore), new Part(3, 1, s_blue, Blend: Over));

        if (sequential)
        {
            AssertRow(reader, 1, s_red, s_green, s_green, s_red);
            AssertRow(reader, 2, s_blue, s_red, s_red, s_red);
        }

        AssertRow(reader, 3, s_red, s_red, s_red, s_blue);
    }

    [Test]
    public void Previous_disposal_of_the_first_frame_clears_it()
    {
        using AnimatedPngReader reader = Open(new Part(0, 4, s_red, Restore), new Part(1, 1, s_green, Blend: Over));

        AssertRow(reader, 0, s_red, s_red, s_red, s_red);
        AssertRow(reader, 1, default, s_green, default, default);
    }

    private static void AssertRow(AnimatedPngReader reader, int frame, params SKColor[] expected)
    {
        Assert.That(reader.ReadVideo(frame, out Ref<Bitmap>? image), Is.True, $"frame {frame}");
        using (image)
        {
            SKColor[] actual = [.. Enumerable.Range(0, expected.Length).Select(x => image!.Value.SKBitmap.GetPixel(x, 0))];
            Assert.That(actual, Is.EqualTo(expected), $"frame {frame}");
        }
    }

    private static SKColor ReadPixel(AnimatedPngReader reader, int frame, int x)
    {
        Assert.That(reader.ReadVideo(frame, out Ref<Bitmap>? image), Is.True, $"frame {frame}");
        using (image)
        {
            return image!.Value.SKBitmap.GetPixel(x, 0);
        }
    }

    private AnimatedPngReader Open(params Part[] parts)
    {
        string file = Path.Combine(_directory, "test.apng");
        File.WriteAllBytes(file, CreateApng(4, 1, parts));
        return new AnimatedPngReader(file);
    }

    // A strip of one color, shown for Delay hundredths of a second.
    private readonly record struct Part(int X, int Width, SKColor Color, byte Dispose = Keep, byte Blend = Source, int Delay = 10);

    // The default image stays out of the animation, so that the first frame can be a sub-rectangle.
    private static byte[] CreateApng(int width, int height, Part[] parts)
    {
        var file = new List<byte>(Frame.Signature);
        file.AddRange(Chunk("IHDR", [.. Int(width), .. Int(height), 8, 6, 0, 0, 0]));
        file.AddRange(Chunk("acTL", [.. Int(parts.Length), .. Int(0)]));
        file.AddRange(Chunk("IDAT", Pixels(width, height, SKColors.Black)));
        int sequence = 0;
        foreach (Part part in parts)
        {
            file.AddRange(Chunk("fcTL",
            [
                .. Int(sequence++), .. Int(part.Width), .. Int(height), .. Int(part.X), .. Int(0),
                (byte)(part.Delay >> 8), (byte)part.Delay, 0, 100, part.Dispose, part.Blend,
            ]));
            file.AddRange(Chunk("fdAT", [.. Int(sequence++), .. Pixels(part.Width, height, part.Color)]));
        }

        file.AddRange(Chunk("IEND", []));
        return [.. file];
    }

    private static byte[] Pixels(int width, int height, SKColor color)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (int y = 0; y < height; y++)
            {
                zlib.WriteByte(0);
                for (int x = 0; x < width; x++)
                    zlib.Write([color.Red, color.Green, color.Blue, color.Alpha]);
            }
        }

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
}
