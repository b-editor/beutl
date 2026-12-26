using Beutl.FFmpegWorker.Encoding;
using Beutl.Media;
using FFmpeg.AutoGen.Abstractions;

namespace Beutl.FFmpegWorker.Tests;

public sealed class H264LevelTests
{
    [TestCase("4.0", 1920, 1080, 30, 1, "4.0")]
    [TestCase("4.0", 1920, 1080, 60, 1, "4.2")]
    [TestCase("4.0", 1920, 1080, 60_000, 1001, "4.2")]
    [TestCase("4.0", 3840, 2160, 30, 1, "5.1")]
    [TestCase("5.1", 3840, 2160, 60, 1, "5.2")]
    [TestCase("5.2", 1920, 1080, 30, 1, "5.2")]
    [TestCase("40", 1920, 1080, 60, 1, "42")]
    // Rounding 1080 lines down to 67 macroblocks would incorrectly accept 4.0 at 30.5 fps.
    [TestCase("4.0", 1920, 1080, 61, 2, "4.2")]
    [TestCase("4.0", 1920, 1072, 61, 2, "4.0")]
    // MaxFS also limits the width and height individually.
    [TestCase("3.0", 4096, 64, 30, 1, "4.0")]
    [TestCase("5.2", 7680, 4320, 60, 1, "6.1")]
    public void Explicit_h264_level_is_raised_only_if_needed(
        string requested,
        int width,
        int height,
        int fpsNum,
        int fpsDen,
        string expected
    )
    {
        KeyValuePair<string, string>[] options = [KeyValuePair.Create("level", requested)];

        string? warning = H264Level.RaiseIfNeeded(
            AVCodecID.AV_CODEC_ID_H264,
            options,
            new PixelSize(width, height),
            new Rational(fpsNum, fpsDen)
        );

        Assert.Multiple(() =>
        {
            Assert.That(options[0].Value, Is.EqualTo(expected));
            if (requested == expected)
                Assert.That(warning, Is.Null);
            else
                Assert.That(warning, Does.Contain($"from {requested} to {expected}"));
        });
    }

    [TestCase(AVCodecID.AV_CODEC_ID_H264, null)]
    [TestCase(AVCodecID.AV_CODEC_ID_H264, "auto")]
    [TestCase(AVCodecID.AV_CODEC_ID_HEVC, "4.0")]
    public void Auto_and_non_h264_options_are_left_as_set(AVCodecID codec, string? requested)
    {
        KeyValuePair<string, string>[] options = requested == null ? [] : [KeyValuePair.Create("level", requested)];

        Assert.That(H264Level.RaiseIfNeeded(codec, options, new PixelSize(3840, 2160), new Rational(60)), Is.Null);
        Assert.That(options.SingleOrDefault().Value, Is.EqualTo(requested));
    }

    [Test]
    public void A_stream_beyond_the_highest_level_fails_with_the_requested_size_and_rate()
    {
        KeyValuePair<string, string>[] options = [KeyValuePair.Create("level", "6.2")];

        Assert.That(
            () =>
                H264Level.RaiseIfNeeded(
                    AVCodecID.AV_CODEC_ID_H264,
                    options,
                    new PixelSize(7680, 4320),
                    new Rational(240)
                ),
            Throws.InvalidOperationException.With.Message.Contains("7680x4320 at 240 fps")
        );
    }
}
