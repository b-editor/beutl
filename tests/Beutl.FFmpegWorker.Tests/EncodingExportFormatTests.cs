using Beutl.Extensibility;
using Beutl.FFmpegIpc;
using Beutl.FFmpegWorker.Decoding;
using Beutl.FFmpegWorker.Encoding;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;

namespace Beutl.FFmpegWorker.Tests;

// The formats that the export panel offers beside ordinary video: GIF, and ProRes with and without alpha.
[TestFixture]
public sealed class EncodingExportFormatTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        FFmpegTestHelpers.RequireFFmpeg();
        _directory = Path.Combine(Path.GetTempPath(), "beutl-encoding-export-format-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        if (_directory != null) Directory.Delete(_directory, recursive: true);
    }

    // 16x16 of the gradient is 256 colors that lie close together, another set in every frame.
    [Test]
    public async Task A_gif_picks_a_palette_for_the_colors_of_each_frame()
    {
        RequireEncoder("gif");
        var size = new PixelSize(16, 16);
        var rate = new Rational(10);
        FFmpegEncodingController controller = FFmpegTestHelpers.CreateController(
            Path.Combine(_directory, "gradient.gif"), size, rate, 44100, 2);
        using var frames = new GradientFrameProvider(3, rate, size.Width, size.Height);
        using var samples = new EmptySampleProvider();

        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = OpenVideo(controller.OutputFile);
        using var sources = new GradientFrameProvider(3, rate, size.Width, size.Height);
        for (int frame = 0; frame < 3; frame++)
        {
            using Bitmap source = (await sources.ReadNextFrame())!;
            Assert.That(reader.ReadVideo(frame, out Ref<Bitmap>? decoded), Is.True);
            using (decoded)
            {
                int worst = 0;
                for (int y = 0; y < size.Height; y++)
                {
                    ReadOnlySpan<byte> expected = source.GetRow(y);
                    ReadOnlySpan<byte> actual = decoded!.Value.GetRow(y);
                    for (int i = 0; i < size.Width * 4; i++)
                        worst = Math.Max(worst, Math.Abs(expected[i] - actual[i]));
                }

                Assert.That(worst, Is.LessThanOrEqualTo(4), $"frame {frame}");
            }
        }
    }

    [Test]
    public async Task A_gif_has_the_size_and_the_rate_asked_for()
    {
        RequireEncoder("gif");
        var rate = new Rational(10);
        FFmpegEncodingController controller = FFmpegTestHelpers.CreateController(
            Path.Combine(_directory, "bars.gif"), new PixelSize(96, 32), rate, 44100, 2);
        controller.VideoSettings.SourceSize.Value = new PixelSize(ColorBarsFrameProvider.Width, ColorBarsFrameProvider.Height);
        using var frames = new ColorBarsFrameProvider();
        using var samples = new EmptySampleProvider();

        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = OpenVideo(controller.OutputFile);
        Assert.Multiple(() =>
        {
            Assert.That(reader.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(96, 32)));
            Assert.That(reader.VideoInfo.FrameRate.ToDouble(), Is.EqualTo(10));
            Assert.That(reader.VideoInfo.NumFrames, Is.EqualTo(3));
        });
        Assert.That(reader.ReadVideo(0, out Ref<Bitmap>? decoded), Is.True);
        using (decoded)
        {
            // Red, green, blue, gray, black and white, in the middle of each bar.
            byte[][] bars = [[0, 0, 255], [0, 255, 0], [255, 0, 0], [128, 128, 128], [0, 0, 0], [255, 255, 255]];
            for (int bar = 0; bar < bars.Length; bar++)
            {
                byte[] pixel = decoded!.Value.GetRow(16).Slice((bar * 16 + 8) * 4, 3).ToArray();
                Assert.That(pixel, Is.EqualTo(bars[bar]).Within(4), $"bar {bar}");
            }
        }
    }

    // As they are when a GIF takes the place of an MP4.
    [Test]
    public async Task A_gif_leaves_the_settings_of_other_formats_aside()
    {
        RequireEncoder("gif");
        FFmpegEncodingController controller = FFmpegTestHelpers.CreateController(
            Path.Combine(_directory, "other.gif"), new PixelSize(16, 16), new Rational(10), 44100, 2);
        controller.VideoSettings.Codec.Value = new CodecRecord("libx265", "libx265");
        controller.VideoSettings.Format.Value = FFPixelFormat.YUV420P10LE;
        controller.VideoSettings.ColorTrc.Value = FFColorTransfer.SMPTE2084;
        controller.VideoSettings.ColorPrimaries.Value = FFColorPrimaries.BT2020;
        controller.VideoSettings.ColorSpace.Value = FFColorSpace.BT2020_NCL;
        controller.VideoSettings.ColorRange.Value = FFColorRange.MPEG;
        // A GIF knows the last one, and neither preset nor tune.
        controller.VideoSettings.Options.Value = [new("preset", "medium"), new("profile", "main10"), new("tune", "film"), new("global_palette", "0")];
        using var frames = new SolidFrameProvider(new PixelSize(16, 16), 3);
        using var samples = new EmptySampleProvider();

        await controller.Encode(frames, samples, CancellationToken.None);

        Assert.That(controller.Warnings, Is.Empty);
        Assert.That(controller.WrittenVideoOptions!.Keys, Does.Contain("global_palette").And.Not.Contain("preset").And.Not.Contain("tune"));
        using var reader = OpenVideo(controller.OutputFile);
        Assert.That(reader.VideoInfo.NumFrames, Is.EqualTo(3));
        Assert.That(reader.ReadVideo(0, out Ref<Bitmap>? decoded), Is.True);
        using (decoded)
        using (Bitmap source = SolidFrameProvider.CreateFrame(new PixelSize(1, 1)))
            Assert.That(decoded!.Value.GetRow(8).Slice(8 * 4, 4).ToArray(), Is.EqualTo(source.GetRow(0).ToArray()).Within(4));
    }

    [Test]
    public async Task ProRes_4444_keeps_alpha_apart_from_the_colors()
    {
        (byte[] red, byte[] empty) = await EncodeHalfRed("prores.mov", "prores_ks", FFPixelFormat.YUVA444P10LE, new AdditionalOption("profile", "4"));

        Assert.Multiple(() =>
        {
            Assert.That(red, Is.EqualTo(new byte[] { 0, 0, 255, 128 }).Within(4), "half transparent red, not darkened");
            Assert.That(empty[3], Is.Zero);
        });
    }

    [Test]
    public async Task A_lossless_format_of_8_bits_keeps_alpha_apart_from_the_colors()
    {
        (byte[] red, byte[] empty) = await EncodeHalfRed("lossless.mkv", "ffv1", (int)AVPixelFormat.AV_PIX_FMT_BGRA);

        Assert.Multiple(() =>
        {
            Assert.That(red, Is.EqualTo(new byte[] { 0, 0, 255, 128 }).Within(1));
            Assert.That(empty[3], Is.Zero);
        });
    }

    [Test]
    public async Task ProRes_422_is_opaque()
    {
        (byte[] red, byte[] empty) = await EncodeHalfRed("prores.mov", "prores_ks", FFPixelFormat.None, new AdditionalOption("profile", "2"));

        Assert.Multiple(() =>
        {
            Assert.That(red, Is.EqualTo(new byte[] { 0, 0, 128, 255 }).Within(4), "half transparent red over black");
            Assert.That(empty, Is.EqualTo(new byte[] { 0, 0, 0, 255 }).Within(4));
        });
    }

    // The left half of the frame is a half transparent red, premultiplied as frames are rendered, and the right half is empty.
    private async Task<(byte[] Red, byte[] Empty)> EncodeHalfRed(string file, string codec, int format, params AdditionalOption[] options)
    {
        RequireEncoder(codec);
        var size = new PixelSize(64, 32);
        FFmpegEncodingController controller = FFmpegTestHelpers.CreateController(
            Path.Combine(_directory, file), size, new Rational(30), 44100, 2);
        controller.VideoSettings.Codec.Value = new CodecRecord(codec, codec);
        controller.VideoSettings.Options.Value = [.. options];
        controller.VideoSettings.Format.Value = format;
        using var frames = new HalfRedFrameProvider(size);
        using var samples = new EmptySampleProvider();

        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = OpenVideo(controller.OutputFile);
        Assert.That(reader.ReadVideo(0, out Ref<Bitmap>? decoded), Is.True);
        using (decoded)
        {
            ReadOnlySpan<byte> row = decoded!.Value.GetRow(16);
            return (row.Slice(16 * 4, 4).ToArray(), row.Slice(48 * 4, 4).ToArray());
        }
    }

    private static FFmpegReader OpenVideo(string path)
        => new(path, new MediaOptions(MediaMode.Video), new FFmpegDecodingSettings());

    private static void RequireEncoder(string name)
    {
        if (MediaCodec.FindEncoder(name) == null)
            Assert.Ignore($"This FFmpeg build has no {name} encoder.");
    }

    private sealed class HalfRedFrameProvider(PixelSize size) : IFrameProvider
    {
        private bool _isRead;

        public long FrameCount => 1;

        public Rational FrameRate => new(30, 1);

        public ValueTask<Bitmap?> ReadNextFrame()
        {
            if (_isRead) return ValueTask.FromResult<Bitmap?>(null);

            _isRead = true;
            var bitmap = new Bitmap(size.Width, size.Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
            for (int y = 0; y < size.Height; y++)
            {
                Span<byte> row = bitmap.GetRow(y);
                for (int x = 0; x < size.Width / 2; x++)
                {
                    row[x * 4 + 2] = 128;
                    row[x * 4 + 3] = 128;
                }
            }

            return ValueTask.FromResult<Bitmap?>(bitmap);
        }

        public void Dispose()
        {
        }
    }
}
