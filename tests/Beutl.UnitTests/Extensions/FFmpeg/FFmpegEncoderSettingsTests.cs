using Beutl.Collections;
using Beutl.Editor.Services;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Media.Encoding;

namespace Beutl.UnitTests.Extensions.FFmpeg;

[TestFixture]
[NonParallelizable]
public sealed class FFmpegEncoderSettingsTests
{
    private static readonly CodecRecord s_hevc = new("libx265", "libx265 H.265 / HEVC");

    // SetDynamicRange asks for the codecs, and no worker is started to list them.
    [SetUp]
    public void SetUp() => FFmpegWorkerCodecCache.Set([CodecRecord.Default, s_hevc], [CodecRecord.Default]);

    [TearDown]
    public void TearDown() => FFmpegWorkerCodecCache.Invalidate();

    [TestCase("out.mp4", "Default", "22", false)]
    [TestCase("OUT.MP4", "Default", "22", false)]
    [TestCase("out.m4v", "Default", "22", false)]
    [TestCase("out.mov", "Default", "22", false)]
    [TestCase("out.mkv", "Default", "22", false)]
    [TestCase("out.webm", "Default", "22", true)]
    [TestCase("out.mp4", "Default", null, true)]
    [TestCase("out.mp4", "Default", "", true)]
    [TestCase("out.mp4", "Default", "-1", true)]
    [TestCase("out.mp4", "libx264", "22", false)]
    [TestCase("out.avi", "libx264rgb", "22", false)]
    [TestCase("out.avi", "libx265", "22", false)]
    [TestCase("out.mp4", "h264_videotoolbox", "22", true)]
    [TestCase("out.mov", "prores_ks", null, false)]
    [TestCase("out.mov", "prores", "22", false)]
    public void The_bit_rate_is_used_unless_the_codec_or_crf_sets_the_rate(string file, string codec, string? crf, bool used)
    {
        var settings = new FFmpegVideoEncoderSettings { OutputFile = file };
        settings.Codec.Value = new CodecRecord(codec, codec);
        settings.Options.Value = crf is null ? [] : [new AdditionalOption("crf", crf)];

        Assert.Multiple(() =>
        {
            Assert.That(settings.IsUsed(settings.Bitrate), Is.EqualTo(used));
            Assert.That(settings.IsUsed(settings.KeyframeRate), Is.EqualTo(!codec.StartsWith("prores")));
            Assert.That(settings.IsUsed(settings.Codec), Is.True);
            Assert.That(settings.IsUsed(settings.ColorTrc), Is.True);
        });
    }

    [TestCase("out.gif")]
    [TestCase("out.GIF")]
    public void A_gif_takes_only_its_size_and_frame_rate(string file)
    {
        var settings = new FFmpegVideoEncoderSettings { OutputFile = file };

        Assert.Multiple(() =>
        {
            Assert.That(settings.IsUsed(settings.DestinationSize), Is.True);
            Assert.That(settings.IsUsed(settings.FrameRate), Is.True);
            Assert.That(settings.IsUsed(settings.Bitrate), Is.False);
            Assert.That(settings.IsUsed(settings.KeyframeRate), Is.False);
            Assert.That(settings.IsUsed(settings.Codec), Is.False);
            Assert.That(settings.IsUsed(settings.Format), Is.False);
            Assert.That(settings.IsUsed(settings.ColorTrc), Is.False);
            Assert.That(settings.DynamicRanges, Is.Empty);
        });
    }

    [TestCase("out.wav", "Default", false)]
    [TestCase("out.WAV", "Default", false)]
    [TestCase("out.mov", "pcm_s24le", false)]
    [TestCase("out.wav", "aac", true)]
    [TestCase("out.m4a", "Default", true)]
    [TestCase("out.mp4", "aac", true)]
    public void The_audio_bit_rate_is_used_except_for_pcm(string file, string codec, bool used)
    {
        var settings = new FFmpegAudioEncoderSettings { OutputFile = file };
        settings.Codec.Value = new CodecRecord(codec, codec);

        Assert.Multiple(() =>
        {
            Assert.That(settings.IsUsed(settings.Bitrate), Is.EqualTo(used));
            Assert.That(settings.IsUsed(settings.SampleRate), Is.True);
            Assert.That(settings.IsUsed(settings.Channels), Is.True);
            Assert.That(settings.IsUsed(settings.Codec), Is.True);
        });
    }

    [Test]
    public void It_offers_sdr_and_both_kinds_of_hdr_and_starts_as_sdr()
    {
        var settings = new FFmpegVideoEncoderSettings();

        Assert.Multiple(() =>
        {
            Assert.That(settings.DynamicRanges,
                Is.EqualTo(new[] { VideoDynamicRange.Sdr, VideoDynamicRange.Hdr10, VideoDynamicRange.Hlg }));
            Assert.That(settings.GetDynamicRange(), Is.EqualTo(VideoDynamicRange.Sdr));
        });
    }

    [TestCase(VideoDynamicRange.Hdr10, FFColorTransfer.SMPTE2084)]
    [TestCase(VideoDynamicRange.Hlg, FFColorTransfer.ARIB_STD_B67)]
    public void Hdr_sets_the_color_the_pixel_format_and_a_10_bit_profile(VideoDynamicRange range, FFColorTransfer transfer)
    {
        var settings = new FFmpegVideoEncoderSettings();
        settings.Codec.Value = new CodecRecord("libx264", "libx264");

        settings.SetDynamicRange(range);

        string? x265 = Option(settings, "x265-params");
        Assert.Multiple(() =>
        {
            Assert.That(settings.GetDynamicRange(), Is.EqualTo(range));
            Assert.That(settings.ColorTrc.Value, Is.EqualTo(transfer));
            Assert.That(settings.ColorPrimaries.Value, Is.EqualTo(FFColorPrimaries.BT2020));
            Assert.That(settings.ColorSpace.Value, Is.EqualTo(FFColorSpace.BT2020_NCL));
            Assert.That(settings.ColorRange.Value, Is.EqualTo(FFColorRange.MPEG));
            Assert.That(settings.Format.Value, Is.EqualTo(FFPixelFormat.YUV420P10LE));
            // H.264 is left for x265.
            Assert.That(settings.Codec.Value, Is.EqualTo(s_hevc));
            Assert.That(Option(settings, "profile"), Is.EqualTo("main10"));
            Assert.That(Option(settings, "preset"), Is.EqualTo("medium"));
            Assert.That(Option(settings, "crf"), Is.EqualTo("22"));
            Assert.That(x265, Does.Contain("repeat-headers=1"));
            Assert.That(x265!.Contains("transfer=smpte2084"), Is.EqualTo(range == VideoDynamicRange.Hdr10));
            Assert.That(x265.Contains("master-display="), Is.EqualTo(range == VideoDynamicRange.Hdr10));
        });
    }

    [TestCase(VideoDynamicRange.Hdr10)]
    [TestCase(VideoDynamicRange.Hlg)]
    public void Back_to_sdr_undoes_what_hdr_set(VideoDynamicRange range)
    {
        var settings = new FFmpegVideoEncoderSettings();
        settings.SetDynamicRange(range);

        settings.SetDynamicRange(VideoDynamicRange.Sdr);

        Assert.Multiple(() =>
        {
            Assert.That(settings.GetDynamicRange(), Is.EqualTo(VideoDynamicRange.Sdr));
            Assert.That(settings.ColorTrc.Value, Is.EqualTo(FFColorTransfer.UNSPECIFIED));
            Assert.That(settings.ColorPrimaries.Value, Is.EqualTo(FFColorPrimaries.UNSPECIFIED));
            Assert.That(settings.ColorSpace.Value, Is.EqualTo(FFColorSpace.UNSPECIFIED));
            Assert.That(settings.ColorRange.Value, Is.EqualTo(FFColorRange.UNSPECIFIED));
            Assert.That(settings.Format.Value, Is.EqualTo(FFPixelFormat.None));
            Assert.That(settings.Codec.Value, Is.EqualTo(CodecRecord.Default));
            Assert.That(Option(settings, "profile"), Is.EqualTo("high"));
            Assert.That(Option(settings, "x265-params"), Is.Null);
            Assert.That(Option(settings, "crf"), Is.EqualTo("22"));
        });
    }

    [Test]
    public void Hdr_is_not_offered_without_an_encoder_for_it()
    {
        FFmpegWorkerCodecCache.Set([CodecRecord.Default], [CodecRecord.Default]);
        var settings = new FFmpegVideoEncoderSettings();
        string before = string.Join(", ", settings.Options.Value.Select(option => option.Name.Value));

        settings.SetDynamicRange(VideoDynamicRange.Hdr10);

        Assert.Multiple(() =>
        {
            Assert.That(settings.DynamicRanges, Is.EqualTo(new[] { VideoDynamicRange.Sdr }));
            Assert.That(settings.GetDynamicRange(), Is.EqualTo(VideoDynamicRange.Sdr));
            Assert.That(settings.Format.Value, Is.EqualTo(FFPixelFormat.None));
            Assert.That(string.Join(", ", settings.Options.Value.Select(option => option.Name.Value)), Is.EqualTo(before));
        });

        // ProRes has the bits for it itself.
        settings.Codec.Value = new CodecRecord("prores_ks", "ProRes");
        Assert.That(settings.DynamicRanges, Has.Count.EqualTo(3));
    }

    [Test]
    public void Sdr_on_sdr_settings_keeps_the_codec_the_format_and_the_options()
    {
        var settings = new FFmpegVideoEncoderSettings();
        settings.Codec.Value = new CodecRecord("libvpx-vp9", "VP9");
        settings.Format.Value = FFPixelFormat.YUV420P10LE;
        settings.Options.Value = [new AdditionalOption("profile", "2")];

        settings.SetDynamicRange(VideoDynamicRange.Sdr);

        Assert.Multiple(() =>
        {
            Assert.That(settings.Codec.Value.Name, Is.EqualTo("libvpx-vp9"));
            Assert.That(settings.Format.Value, Is.EqualTo(FFPixelFormat.YUV420P10LE));
            Assert.That(Option(settings, "profile"), Is.EqualTo("2"));
        });
    }

    [Test]
    public void Hdr_keeps_a_codec_that_has_the_bits_for_it()
    {
        var settings = new FFmpegVideoEncoderSettings();
        settings.Codec.Value = new CodecRecord("prores_ks", "ProRes");
        settings.Format.Value = FFPixelFormat.YUVA444P10LE;
        settings.Options.Value = [new AdditionalOption("profile", "4")];

        settings.SetDynamicRange(VideoDynamicRange.Hdr10);

        Assert.Multiple(() =>
        {
            Assert.That(settings.GetDynamicRange(), Is.EqualTo(VideoDynamicRange.Hdr10));
            Assert.That(settings.Codec.Value.Name, Is.EqualTo("prores_ks"));
            Assert.That(settings.Format.Value, Is.EqualTo(FFPixelFormat.YUVA444P10LE));
            Assert.That(Option(settings, "profile"), Is.EqualTo("4"));
            Assert.That(Option(settings, "x265-params"), Is.Null);
        });

        settings.SetDynamicRange(VideoDynamicRange.Sdr);
        Assert.Multiple(() =>
        {
            Assert.That(settings.GetDynamicRange(), Is.EqualTo(VideoDynamicRange.Sdr));
            Assert.That(settings.Codec.Value.Name, Is.EqualTo("prores_ks"));
            Assert.That(settings.Format.Value, Is.EqualTo(FFPixelFormat.YUVA444P10LE));
            Assert.That(Option(settings, "profile"), Is.EqualTo("4"));
        });
    }

    // The options are edited in their list. Whoever follows the settings hears of that too.
    [Test]
    public void An_edited_option_is_a_setting_that_has_changed()
    {
        var settings = new FFmpegVideoEncoderSettings();
        var added = new AdditionalOption("tune", "film");
        CoreList<AdditionalOption> before = settings.Options.Value;
        int changes = 0;
        settings.PropertyChanged += (_, e) => changes += e.PropertyName == nameof(settings.Options) ? 1 : 0;

        settings.Options.Value.Add(added);
        added.Value.Value = "grain";
        settings.Options.Value.Remove(added);
        int edits = changes;
        added.Value.Value = "animation";
        int afterRemoval = changes;
        settings.Options.Value = [];
        int replaced = changes;
        before.Clear();

        Assert.Multiple(() =>
        {
            Assert.That(edits, Is.EqualTo(3));
            Assert.That(afterRemoval, Is.EqualTo(edits), "An option that is gone is no setting any more.");
            Assert.That(replaced, Is.EqualTo(edits + 1));
            Assert.That(changes, Is.EqualTo(replaced), "Nor is a list that was replaced.");
        });
    }

    [TestCase(FFColorTransfer.BT709, FFColorPrimaries.UNSPECIFIED)]
    [TestCase(FFColorTransfer.UNSPECIFIED, FFColorPrimaries.BT2020)]
    public void A_mix_of_color_settings_is_no_dynamic_range(FFColorTransfer transfer, FFColorPrimaries primaries)
    {
        var settings = new FFmpegVideoEncoderSettings();
        settings.ColorTrc.Value = transfer;
        settings.ColorPrimaries.Value = primaries;

        Assert.That(settings.GetDynamicRange(), Is.Null);
    }

    // Another computer can export with a codec that is not here, and FFmpeg can be installed later.
    [Test]
    public void Saved_settings_keep_their_codec_while_FFmpeg_is_missing([Values] bool isMissing)
    {
        if (isMissing) FFmpegWorkerCodecCache.Set([CodecRecord.Default], [CodecRecord.Default]);
        else FFmpegWorkerCodecCache.Set([CodecRecord.Default, s_hevc], [CodecRecord.Default, new CodecRecord("aac", "AAC")]);
        var (video, audio) = (new FFmpegVideoEncoderSettings(), new FFmpegAudioEncoderSettings());
        video.Codec.Value = new CodecRecord("prores_ks", "ProRes");
        audio.Codec.Value = new CodecRecord("pcm_s16le", "PCM");

        var (videoCopy, audioCopy) = (new FFmpegVideoEncoderSettings(), new FFmpegAudioEncoderSettings());
        EncoderSettingsJson.CopyTo(video, videoCopy);
        EncoderSettingsJson.CopyTo(audio, audioCopy);

        Assert.That((videoCopy.Codec.Value.Name, audioCopy.Codec.Value.Name),
            Is.EqualTo(isMissing ? ("prores_ks", "pcm_s16le") : ("Default", "Default")));
    }

    private static string? Option(FFmpegVideoEncoderSettings settings, string name)
        => settings.Options.Value.SingleOrDefault(option => option.Name.Value == name)?.Value.Value;
}
