using Beutl.Embedding.MediaFoundation.Encoding;

namespace Beutl.Extensions.MediaFoundation.Tests;

[TestFixture]
public class MFEncoderSettingsTests
{
    [TestCase("out.mp4", MFVideoCodec.Auto, true)]
    [TestCase("out.wmv", MFVideoCodec.WMV9, true)]
    [TestCase("out.AVI", MFVideoCodec.Auto, false)]
    [TestCase("out.avi", MFVideoCodec.RGB32, false)]
    public void The_bit_rate_and_the_key_frames_are_used_except_for_rgb(string file, MFVideoCodec codec, bool used)
    {
        MFVideoEncoderSettings settings = new MFEncodingController(file).VideoSettings;
        settings.Codec.Value = codec;

        Assert.Multiple(() =>
        {
            Assert.That(settings.IsUsed(settings.Bitrate), Is.EqualTo(used));
            Assert.That(settings.IsUsed(settings.KeyframeRate), Is.EqualTo(used));
            Assert.That(settings.IsUsed(settings.Codec), Is.True);
            Assert.That(settings.IsUsed(settings.FrameRate), Is.True);
            Assert.That(settings.IsUsed(settings.UseHardwareAcceleration), Is.True);
        });
    }

    [TestCase("out.mp4", MFAudioCodec.Auto, true, false)]
    [TestCase("out.mp3", MFAudioCodec.Auto, true, false)]
    [TestCase("out.wma", MFAudioCodec.WMAPro, true, false)]
    [TestCase("out.wav", MFAudioCodec.Auto, false, true)]
    [TestCase("out.wav", MFAudioCodec.Float, false, false)]
    [TestCase("out.flac", MFAudioCodec.Auto, false, true)]
    [TestCase("out.mp4", MFAudioCodec.ALAC, false, true)]
    public void What_loses_nothing_has_a_depth_and_the_rest_a_bit_rate(string file, MFAudioCodec codec, bool bitrate, bool depth)
    {
        MFAudioEncoderSettings settings = new MFEncodingController(file).AudioSettings;
        settings.Codec.Value = codec;

        Assert.Multiple(() =>
        {
            Assert.That(settings.IsUsed(settings.Bitrate), Is.EqualTo(bitrate));
            Assert.That(settings.IsUsed(settings.BitDepth), Is.EqualTo(depth));
            Assert.That(settings.IsUsed(settings.Codec), Is.True);
            Assert.That(settings.IsUsed(settings.SampleRate), Is.True);
            Assert.That(settings.IsUsed(settings.Channels), Is.True);
        });
    }

    [TestCase("out.mp4", 2, 384_000, 192_000)]
    [TestCase("out.mp4", 2, 170_000, 160_000)]
    [TestCase("out.mp4", 1, 32_000, 96_000)]
    [TestCase("out.mp4", 6, 512_000, 576_000)]
    [TestCase("out.mp3", 2, 320_000, 320_000)]
    public void Aac_takes_four_bit_rates(string file, int channels, int bitrate, int closest)
    {
        MFAudioEncoderSettings settings = new MFEncodingController(file).AudioSettings;
        settings.Channels.Value = channels;

        Assert.That(settings.GetClosestBitrate(bitrate), Is.EqualTo(closest));
    }

    [Test]
    public void A_stream_that_is_turned_off_has_only_its_codec()
    {
        var controller = new MFEncodingController("out.mp4");
        controller.VideoSettings.Codec.Value = MFVideoCodec.None;
        controller.AudioSettings.Codec.Value = MFAudioCodec.None;

        Assert.Multiple(() =>
        {
            Assert.That(controller.VideoSettings.Properties.Where(controller.VideoSettings.IsUsed), Is.EqualTo(new[] { controller.VideoSettings.Codec }));
            Assert.That(controller.AudioSettings.Properties.Where(controller.AudioSettings.IsUsed), Is.EqualTo(new[] { controller.AudioSettings.Codec }));
        });
    }

    [TestCase(MFVideoCodec.Auto)]
    [TestCase(MFVideoCodec.H264)]
    public void A_file_for_sound_alone_uses_none_of_the_settings_of_a_picture(MFVideoCodec codec)
    {
        MFVideoEncoderSettings settings = new MFEncodingController("out.wav").VideoSettings;
        settings.Codec.Value = codec;

        Assert.That(settings.Properties.Where(settings.IsUsed), Is.EqualTo(new[] { settings.Codec }));
    }
}
