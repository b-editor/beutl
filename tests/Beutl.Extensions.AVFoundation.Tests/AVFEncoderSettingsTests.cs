using Beutl.Extensions.AVFoundation.Encoding;
using Beutl.Media.Encoding;
using AudioFormat = Beutl.Extensions.AVFoundation.Encoding.AVFAudioEncoderSettings.AudioFormatType;
using Matrix = Beutl.Extensions.AVFoundation.Encoding.AVFVideoEncoderSettings.YCbCrMatrixType;
using Primaries = Beutl.Extensions.AVFoundation.Encoding.AVFVideoEncoderSettings.ColorPrimariesType;
using Transfer = Beutl.Extensions.AVFoundation.Encoding.AVFVideoEncoderSettings.ColorTransferCharacteristic;
using VideoCodec = Beutl.Extensions.AVFoundation.Encoding.AVFVideoEncoderSettings.VideoCodec;

namespace Beutl.Extensions.AVFoundation.Tests;

[TestFixture]
public class AVFEncoderSettingsTests
{
    [TestCase(VideoCodec.Default, false, true)]
    [TestCase(VideoCodec.H264, false, true)]
    [TestCase(VideoCodec.HEVC, false, false)]
    [TestCase(VideoCodec.JPEG, true, false)]
    public void Each_video_codec_takes_its_own_settings(VideoCodec codec, bool jpegQuality, bool profile)
    {
        var settings = new AVFVideoEncoderSettings { Codec = { Value = codec } };

        Assert.Multiple(() =>
        {
            Assert.That(settings.IsUsed(settings.JPEGQuality), Is.EqualTo(jpegQuality));
            Assert.That(settings.IsUsed(settings.ProfileLevelH264), Is.EqualTo(profile));
            Assert.That(settings.IsUsed(settings.Bitrate), Is.EqualTo(!jpegQuality));
            Assert.That(settings.IsUsed(settings.KeyframeRate), Is.EqualTo(!jpegQuality));
            Assert.That(settings.IsUsed(settings.Codec), Is.True);
            Assert.That(settings.IsUsed(settings.ColorTransfer), Is.True);

            // HDR is HEVC.
            settings.ColorTransfer.Value = Transfer.Pq;
            Assert.That(settings.IsUsed(settings.Bitrate), Is.True);
            Assert.That(settings.IsUsed(settings.JPEGQuality), Is.False);
            Assert.That(settings.IsUsed(settings.ProfileLevelH264), Is.False);
        });
    }

    [TestCase(AudioFormat.MPEG4AAC)]
    [TestCase(AudioFormat.MPEG4AAC_HE)]
    public void A_compressed_format_takes_a_quality_and_none_of_the_pcm_settings(AudioFormat format)
    {
        var settings = new AVFAudioEncoderSettings { Format = { Value = format } };

        Assert.Multiple(() =>
        {
            Assert.That(settings.IsUsed(settings.Bitrate), Is.True);
            Assert.That(settings.IsUsed(settings.Quality), Is.True);
            Assert.That(settings.IsUsed(settings.LinearPcmBitDepth), Is.False);
            Assert.That(settings.IsUsed(settings.LinearPcmBigEndian), Is.False);
            Assert.That(settings.IsUsed(settings.LinearPcmFloat), Is.False);
            Assert.That(settings.IsUsed(settings.LinearPcmNonInterleaved), Is.False);
            Assert.That(settings.IsUsed(settings.SampleRate), Is.True);
            Assert.That(settings.IsUsed(settings.Channels), Is.True);
        });
    }

    // Apple Lossless gets the depth as a hint, and nothing else of PCM.
    [TestCase(AudioFormat.LinearPCM, true)]
    [TestCase(AudioFormat.AppleLossless, false)]
    public void What_loses_nothing_has_a_depth_and_no_bit_rate(AudioFormat format, bool isPcm)
    {
        var settings = new AVFAudioEncoderSettings { Format = { Value = format } };

        Assert.Multiple(() =>
        {
            Assert.That(settings.IsUsed(settings.Bitrate), Is.False);
            Assert.That(settings.IsUsed(settings.Quality), Is.False);
            Assert.That(settings.IsUsed(settings.LinearPcmBitDepth), Is.True);
            Assert.That(settings.IsUsed(settings.LinearPcmBigEndian), Is.EqualTo(isPcm));
            Assert.That(settings.IsUsed(settings.LinearPcmFloat), Is.EqualTo(isPcm));
            Assert.That(settings.IsUsed(settings.LinearPcmNonInterleaved), Is.EqualTo(isPcm));
            Assert.That(settings.IsUsed(settings.SampleRate), Is.True);
            Assert.That(settings.IsUsed(settings.Channels), Is.True);
        });
    }

    [TestCase(AudioFormat.MPEG4AAC, 48000, 2, 384_000, 320_000)]
    [TestCase(AudioFormat.MPEG4AAC, 48000, 2, 192_000, 192_000)]
    [TestCase(AudioFormat.MPEG4AAC, 48000, 1, 384_000, 256_000)]
    [TestCase(AudioFormat.MPEG4AAC, 48000, 6, 1_000_000, 768_000)]
    [TestCase(AudioFormat.MPEG4AAC, 32000, 2, 384_000, 192_000)]
    [TestCase(AudioFormat.MPEG4AAC, 48000, 2, -1, -1)]
    // The rate of the scene, which is one of the usual ones.
    [TestCase(AudioFormat.MPEG4AAC, 0, 2, 192_000, 192_000)]
    [TestCase(AudioFormat.AC3, 48000, 2, 640_000, 640_000)]
    public void Aac_has_a_highest_bit_rate(AudioFormat format, int sampleRate, int channels, int bitrate, int closest)
    {
        var settings = new AVFAudioEncoderSettings { Format = { Value = format }, SampleRate = { Value = sampleRate }, Channels = { Value = channels } };

        Assert.That(settings.GetClosestBitrate(bitrate), Is.EqualTo(closest));
    }

    [Test]
    public void It_offers_sdr_and_both_kinds_of_hdr_and_starts_as_sdr()
    {
        var settings = new AVFVideoEncoderSettings();

        Assert.Multiple(() =>
        {
            Assert.That(settings.DynamicRanges,
                Is.EqualTo(new[] { VideoDynamicRange.Sdr, VideoDynamicRange.Hdr10, VideoDynamicRange.Hlg }));
            Assert.That(settings.GetDynamicRange(), Is.EqualTo(VideoDynamicRange.Sdr));
        });
    }

    [TestCase(VideoDynamicRange.Hdr10, Transfer.Pq)]
    [TestCase(VideoDynamicRange.Hlg, Transfer.Hlg)]
    public void Hdr_sets_hevc_and_rec2020_and_sdr_takes_the_color_back(VideoDynamicRange range, Transfer transfer)
    {
        var settings = new AVFVideoEncoderSettings();

        settings.SetDynamicRange(range);

        Assert.Multiple(() =>
        {
            Assert.That(settings.GetDynamicRange(), Is.EqualTo(range));
            Assert.That(settings.Codec.Value, Is.EqualTo(VideoCodec.HEVC));
            Assert.That(settings.ColorTransfer.Value, Is.EqualTo(transfer));
            Assert.That(settings.ColorPrimaries.Value, Is.EqualTo(Primaries.Rec2020));
            Assert.That(settings.YCbCrMatrix.Value, Is.EqualTo(Matrix.Rec2020));
            Assert.That(settings.IsHdr, Is.True);
        });

        settings.SetDynamicRange(VideoDynamicRange.Sdr);

        Assert.Multiple(() =>
        {
            Assert.That(settings.GetDynamicRange(), Is.EqualTo(VideoDynamicRange.Sdr));
            Assert.That(settings.ColorTransfer.Value, Is.EqualTo(Transfer.Default));
            Assert.That(settings.ColorPrimaries.Value, Is.EqualTo(Primaries.Default));
            Assert.That(settings.YCbCrMatrix.Value, Is.EqualTo(Matrix.Default));
            Assert.That(settings.IsHdr, Is.False);
        });
    }

    [Test]
    public void Sdr_keeps_the_codec()
    {
        var settings = new AVFVideoEncoderSettings { Codec = { Value = VideoCodec.JPEG } };

        settings.SetDynamicRange(VideoDynamicRange.Sdr);

        Assert.That(settings.Codec.Value, Is.EqualTo(VideoCodec.JPEG));
    }

    [TestCase(Transfer.Bt709, Primaries.Default)]
    [TestCase(Transfer.Default, Primaries.Rec2020)]
    public void A_mix_of_color_settings_is_no_dynamic_range(Transfer transfer, Primaries primaries)
    {
        var settings = new AVFVideoEncoderSettings
        {
            ColorTransfer = { Value = transfer },
            ColorPrimaries = { Value = primaries },
        };

        Assert.That(settings.GetDynamicRange(), Is.Null);
    }
}
