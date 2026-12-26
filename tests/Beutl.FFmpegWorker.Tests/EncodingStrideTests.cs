using Beutl.Extensibility;
using Beutl.FFmpegWorker.Decoding;
using Beutl.FFmpegWorker.Encoding;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;

namespace Beutl.FFmpegWorker.Tests;

[TestFixture]
public sealed class EncodingStrideTests
{
    private string _workDir = string.Empty;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        FFmpegTestHelpers.RequireFFmpeg();
    }

    [SetUp]
    public void SetUp()
    {
        _workDir = Path.Combine(Path.GetTempPath(), "beutl-ffmpeg-stride-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workDir);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_workDir, recursive: true);
    }

    [Test]
    public async Task LosslessEncodingPreservesEveryRow(
        [Values(64, 854, 1366)] int width, [Values] bool hdr)
    {
        const int height = 24;
        string outputPath = Path.Combine(_workDir, "columns.mkv");
        FFmpegEncodingController controller = FFmpegTestHelpers.CreateLosslessController(
            outputPath, new PixelSize(width, height), new PixelSize(width, height), hdr);

        using (var frame = MediaFrame.CreateVideoFrame(
            width, height, hdr ? AVPixelFormat.AV_PIX_FMT_RGBA64LE : AVPixelFormat.AV_PIX_FMT_BGRA))
        {
            int packedRowBytes = width * (hdr ? 8 : 4);
            TestContext.WriteLine($"Input row: {packedRowBytes} bytes; FFmpeg stride: {frame.Linesize[0]} bytes.");
            Assert.That(frame.Linesize[0], width == 64 ? Is.EqualTo(packedRowBytes) : Is.GreaterThan(packedRowBytes));
        }

        using var frames = new ColumnFrameProvider(width, height);
        using var samples = new EmptySampleProvider();

        await controller.Encode(frames, samples, CancellationToken.None);

        using var bitmapReader = new FFmpegReader(outputPath, new MediaOptions(MediaMode.Video), new FFmpegDecodingSettings());
        using var spanReader = new FFmpegReader(outputPath, new MediaOptions(MediaMode.Video), new FFmpegDecodingSettings());
        Assert.That(bitmapReader.IsHdr, Is.EqualTo(hdr));
        int bytesPerPixel = hdr ? 8 : 4;
        var pixels = new byte[width * height * bytesPerPixel];

        using Bitmap source = frames.CreateFrame();
        using Bitmap expected = FFmpegTestHelpers.ToDecodedLayout(source, hdr);
        Assert.That(bitmapReader.ReadVideo(0, out Ref<Bitmap>? decoded), Is.True);
        using (decoded)
        {
            Assert.That(decoded, Is.Not.Null);
            Bitmap actual = decoded!.Value;
            Assert.That(actual.Width, Is.EqualTo(width));
            Assert.That(actual.Height, Is.EqualTo(height));
            Assert.That(actual.BytesPerPixel, Is.EqualTo(bytesPerPixel));

            Array.Fill(pixels, (byte)0xCD);
            Assert.That(spanReader.ReadVideo(0, pixels.AsSpan(0, pixels.Length - 1), out VideoFrameInfo required), Is.False);
            Assert.That(required.DataLength, Is.EqualTo(pixels.Length));
            Assert.That(pixels, Is.All.EqualTo((byte)0xCD), "A short IPC buffer must remain untouched.");

            Assert.That(spanReader.ReadVideo(0, pixels, out VideoFrameInfo info), Is.True);
            Assert.That(info.DataLength, Is.EqualTo(pixels.Length));

            for (int row = 0; row < height; row++)
            {
                Assert.That(expected.GetRow(row).SequenceEqual(actual.GetRow(row)), Is.True,
                    $"Bitmap row {row} differs from the rendered pixels.");
                Assert.That(expected.GetRow(row).SequenceEqual(pixels.AsSpan(row * width * bytesPerPixel, width * bytesPerPixel)), Is.True,
                    $"IPC row {row} differs from the rendered pixels.");
            }
        }
    }

    // The encoder converts every frame into the same buffer, so nothing of an earlier frame may stay in it.
    [Test]
    public async Task LosslessEncodingPreservesEveryFrame([Values(64, 854)] int width, [Values] bool hdr)
    {
        const int height = 24;
        const int frameCount = 4;
        string outputPath = Path.Combine(_workDir, "frames.mkv");
        FFmpegEncodingController controller = FFmpegTestHelpers.CreateLosslessController(
            outputPath, new PixelSize(width, height), new PixelSize(width, height), hdr);
        using var frames = new ColumnFrameProvider(width, height, frameCount);
        using var samples = new EmptySampleProvider();

        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = new FFmpegReader(outputPath, new MediaOptions(MediaMode.Video), new FFmpegDecodingSettings());
        for (int index = 0; index < frameCount; index++)
        {
            using Bitmap source = frames.CreateFrame(index);
            using Bitmap expected = FFmpegTestHelpers.ToDecodedLayout(source, hdr);
            Assert.That(reader.ReadVideo(index, out Ref<Bitmap>? decoded), Is.True, $"Frame {index}");
            using (decoded)
            {
                for (int row = 0; row < height; row++)
                {
                    Assert.That(expected.GetRow(row).SequenceEqual(decoded!.Value.GetRow(row)), Is.True,
                        $"Frame {index}, row {row} differs from the rendered pixels.");
                }
            }
        }
    }

    private sealed class ColumnFrameProvider(int width, int height, int frameCount = 1) : IFrameProvider
    {
        private int _next;

        public long FrameCount => frameCount;

        public Rational FrameRate => new(30, 1);

        public ValueTask<Bitmap?> ReadNextFrame()
        {
            return ValueTask.FromResult(_next < frameCount ? CreateFrame(_next++) : null);
        }

        // Later frames have other colors, and a transparent block that moves on from frame to frame.
        public Bitmap CreateFrame(int index = 0)
        {
            var bitmap = new Bitmap(width, height);
            for (int y = 0; y < height; y++)
            {
                Span<byte> row = bitmap.GetRow(y);
                for (int x = 0; x < width; x++)
                {
                    if (index > 0 && x / 8 == index)
                        continue;

                    row[x * 4] = (byte)((x * 17 + index * 41) & 0xFF);
                    row[x * 4 + 1] = (byte)((y * 13 + index * 67) & 0xFF);
                    row[x * 4 + 2] = (byte)((x / 7 * 23 + y * 7 + index * 97) & 0xFF);
                    row[x * 4 + 3] = 255;
                }
            }

            return bitmap;
        }

        public void Dispose()
        {
        }
    }
}
