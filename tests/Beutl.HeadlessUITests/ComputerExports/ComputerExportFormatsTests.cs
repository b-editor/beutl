#if !WITHOUT_MEDIA_FOUNDATION
using System.Text.Json;
using Beutl.Editor.Services;
using Beutl.Embedding.MediaFoundation.Encoding;
using Beutl.Extensibility;
using Beutl.Extensions.AVFoundation.Encoding;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;

namespace Beutl.HeadlessUITests.ComputerExports;

// An export that was set up with the encoder of one system comes out the same way with that of another one.
[TestFixture]
[NonParallelizable] // the codecs of FFmpeg are shared
public sealed class ComputerExportFormatsTests
{
    private static readonly AVFEncodingExtension s_mac = new();
    private static readonly MFEncodingExtension s_windows = new();
    private static readonly FFmpegControlledEncodingExtension s_ffmpeg = new();

    [SetUp]
    public void SetUp() => FFmpegWorkerCodecCache.Set(
        [CodecRecord.Default, new CodecRecord("hevc_nvenc", "NVENC"), new CodecRecord("libx264", "H.264"), new CodecRecord("libx265", "H.265"), new CodecRecord("prores_ks", "ProRes")],
        [CodecRecord.Default, new CodecRecord("aac", "AAC"), new CodecRecord("pcm_s16le", "PCM")]);

    [TearDown]
    public void TearDown() => FFmpegWorkerCodecCache.Invalidate();

    private static RemoteComputerExportFormat Describe(ControllableEncodingExtension encoder, string file, Action<EncodingController> set, out EncodingController controller)
    {
        controller = encoder.CreateController(file);
        controller.VideoSettings.DestinationSize.Value = new PixelSize(1920, 1080);
        controller.VideoSettings.FrameRate.Value = new Rational(30000, 1001);
        controller.VideoSettings.Bitrate.Value = 8_000_000;
        controller.VideoSettings.KeyframeRate.Value = 60;
        controller.AudioSettings.SampleRate.Value = 48000;
        controller.AudioSettings.Bitrate.Value = 192_000;
        set(controller);
        return ComputerExportFormats.Describe(encoder, controller);
    }

    private static ChosenEncoder? Choose(RemoteComputerExportFormat format, EncodingController? from, bool hasFFmpeg, out bool needsFFmpeg, params ControllableEncodingExtension[] encoders)
    {
        JsonElement? video = from is null ? null : JsonSerializer.SerializeToElement(EncoderSettingsJson.Serialize(from.VideoSettings));
        JsonElement? audio = from is null ? null : JsonSerializer.SerializeToElement(EncoderSettingsJson.Serialize(from.AudioSettings));
        return ComputerExportFormats.Choose(encoders, format, video, audio, hasFFmpeg, out needsFFmpeg);
    }

    private static EncodingController Apply(ChosenEncoder chosen, string file)
    {
        EncodingController controller = chosen.Encoder.CreateController(file);
        EncoderSettingsJson.Populate(controller.VideoSettings, chosen.Video!);
        EncoderSettingsJson.Populate(controller.AudioSettings, chosen.Audio!);
        return controller;
    }

    [Test]
    public void The_same_encoder_keeps_every_setting()
    {
        RemoteComputerExportFormat format = Describe(s_mac, "video.mp4", controller =>
        {
            var settings = (AVFVideoEncoderSettings)controller.VideoSettings;
            settings.ProfileLevelH264.Value = AVFVideoEncoderSettings.VideoProfileLevelH264.Main41;
        }, out EncodingController here);

        ChosenEncoder chosen = Choose(format, here, hasFFmpeg: true, out bool needsFFmpeg, s_ffmpeg, s_mac)!;

        Assert.That(chosen.Encoder, Is.SameAs(s_mac));
        Assert.That(needsFFmpeg, Is.False);
        Assert.That(((AVFVideoEncoderSettings)Apply(chosen, "video.mp4").VideoSettings).ProfileLevelH264.Value,
            Is.EqualTo(AVFVideoEncoderSettings.VideoProfileLevelH264.Main41));
    }

    [TestCase(AVFVideoEncoderSettings.VideoCodec.H264, MFVideoCodec.H264)]
    [TestCase(AVFVideoEncoderSettings.VideoCodec.HEVC, MFVideoCodec.HEVC)]
    public void A_Mac_hands_over_to_Windows(AVFVideoEncoderSettings.VideoCodec here, MFVideoCodec there)
    {
        RemoteComputerExportFormat format = Describe(
            s_mac, "video.mp4", controller => ((AVFVideoEncoderSettings)controller.VideoSettings).Codec.Value = here, out EncodingController from);

        ChosenEncoder chosen = Choose(format, from, hasFFmpeg: true, out _, s_ffmpeg, s_windows)!;

        Assert.That(chosen.Encoder, Is.SameAs(s_windows), "the encoder of the system comes before FFmpeg");
        EncodingController controller = Apply(chosen, "video.mp4");
        var video = (MFVideoEncoderSettings)controller.VideoSettings;
        Assert.Multiple(() =>
        {
            Assert.That(video.Codec.Value is MFVideoCodec.Auto ? MFVideoCodec.H264 : video.Codec.Value, Is.EqualTo(there));
            Assert.That(video.DestinationSize.Value, Is.EqualTo(new PixelSize(1920, 1080)));
            Assert.That(video.FrameRate.Value, Is.EqualTo(new Rational(30000, 1001)));
            Assert.That(video.Bitrate.Value, Is.EqualTo(8_000_000));
            Assert.That(video.KeyframeRate.Value, Is.EqualTo(60));
            Assert.That(controller.AudioSettings.SampleRate.Value, Is.EqualTo(48000));
            Assert.That(controller.AudioSettings.Bitrate.Value, Is.EqualTo(192_000));
        });
    }

    [Test]
    public void Windows_hands_over_to_a_Mac()
    {
        RemoteComputerExportFormat format = Describe(s_windows, "video.mov", controller =>
        {
            ((MFVideoEncoderSettings)controller.VideoSettings).Codec.Value = MFVideoCodec.HEVC;
            ((MFAudioEncoderSettings)controller.AudioSettings).Codec.Value = MFAudioCodec.ALAC;
        }, out EncodingController from);

        ChosenEncoder chosen = Choose(format, from, hasFFmpeg: false, out bool needsFFmpeg, s_ffmpeg, s_mac)!;

        EncodingController controller = Apply(chosen, "video.mov");
        Assert.That(((AVFVideoEncoderSettings)controller.VideoSettings).Codec.Value, Is.EqualTo(AVFVideoEncoderSettings.VideoCodec.HEVC));
        Assert.That(((AVFAudioEncoderSettings)controller.AudioSettings).Format.Value, Is.EqualTo(AVFAudioEncoderSettings.AudioFormatType.AppleLossless));
        Assert.That(needsFFmpeg, Is.False, "there is another one that writes it");
    }

    // Media Foundation puts no PCM into a .mov.
    [Test]
    public void FFmpeg_takes_a_codec_that_the_system_does_not_put_into_the_file()
    {
        RemoteComputerExportFormat format = Describe(s_mac, "video.mov",
            controller => ((AVFAudioEncoderSettings)controller.AudioSettings).Format.Value = AVFAudioEncoderSettings.AudioFormatType.LinearPCM,
            out EncodingController from);

        ChosenEncoder chosen = Choose(format, from, hasFFmpeg: true, out _, s_ffmpeg, s_windows)!;

        Assert.That(((FFmpegAudioEncoderSettings)Apply(chosen, "video.mov").AudioSettings).Codec.Value.Name, Is.EqualTo("pcm_s16le"));
    }

    // Before anything is sent, the settings are not there yet.
    [Test]
    public void A_video_without_sound_needs_no_other_encoder([Values] bool withSettings)
    {
        RemoteComputerExportFormat format = Describe(
            s_windows, "video.mp4", controller => ((MFAudioEncoderSettings)controller.AudioSettings).Codec.Value = MFAudioCodec.None,
            out EncodingController from);
        Assert.That(format.Audio, Is.Null);

        ChosenEncoder chosen = Choose(format, withSettings ? from : null, hasFFmpeg: false, out bool needsFFmpeg, s_ffmpeg, s_windows)!;

        Assert.That(needsFFmpeg, Is.False);
        Assert.That(Apply(chosen, "video.mp4").IsAudioEnabled, Is.False);
    }

    // The encoder of a Mac writes HEVC then, although H.264 is chosen.
    [Test]
    public void HDR_is_handed_over_as_HEVC()
    {
        RemoteComputerExportFormat format = Describe(s_mac, "video.mp4", controller =>
        {
            controller.VideoSettings.SetDynamicRange(VideoDynamicRange.Hlg);
            ((AVFVideoEncoderSettings)controller.VideoSettings).Codec.Value = AVFVideoEncoderSettings.VideoCodec.H264;
        }, out _);

        Assert.That((format.Video!.Codec, format.Video.DynamicRange), Is.EqualTo(("HEVC", "Hlg")));
    }

    // FFmpeg writes what it is told, and the encoder of a Mac would not.
    [Test]
    public void HDR_with_the_H264_of_FFmpeg_stays_as_it_is()
    {
        RemoteComputerExportFormat format = Describe(s_ffmpeg, "video.mp4", controller =>
        {
            controller.VideoSettings.SetDynamicRange(VideoDynamicRange.Hlg);
            ((FFmpegVideoEncoderSettings)controller.VideoSettings).Codec.Value = new CodecRecord("libx264", "H.264");
        }, out _);

        Assert.That((format.Video!.Codec, format.Video.DynamicRange), Is.EqualTo(("H.264", "Hlg")));
        Assert.That(Choose(format, null, hasFFmpeg: false, out bool needsFFmpeg, s_ffmpeg, s_mac), Is.Null);
        Assert.That(needsFFmpeg, Is.True);
    }

    // The encoder of Windows has no HDR.
    [Test]
    public void FFmpeg_takes_what_the_system_cannot_write([Values] bool hasFFmpeg)
    {
        RemoteComputerExportFormat format = Describe(
            s_mac, "video.mp4", controller => controller.VideoSettings.SetDynamicRange(VideoDynamicRange.Hdr10), out EncodingController from);

        ChosenEncoder? chosen = Choose(format, from, hasFFmpeg, out bool needsFFmpeg, s_ffmpeg, s_windows);

        Assert.That(needsFFmpeg, Is.EqualTo(!hasFFmpeg));
        if (!hasFFmpeg)
        {
            Assert.That(chosen, Is.Null);
            return;
        }

        var video = (FFmpegVideoEncoderSettings)Apply(chosen!, "video.mp4").VideoSettings;
        Assert.That(video.Codec.Value.Name, Is.EqualTo("libx265"));
        Assert.That(video.GetDynamicRange(), Is.EqualTo(VideoDynamicRange.Hdr10));
        Assert.That(video.IsUsed(video.Bitrate), Is.True, "the bit rate counts, and not crf");
        Assert.That(video.Bitrate.Value, Is.EqualTo(8_000_000));
    }

    // FFmpeg on a Mac has encoders that no other system has.
    [Test]
    public void A_codec_of_FFmpeg_that_is_not_there_gives_way_to_one_for_the_same_format()
    {
        FFmpegWorkerCodecCache.Set([CodecRecord.Default, new CodecRecord("hevc_videotoolbox", "VideoToolbox")], [CodecRecord.Default]);
        RemoteComputerExportFormat format = Describe(
            s_ffmpeg, "video.mkv", controller => ((FFmpegVideoEncoderSettings)controller.VideoSettings).Codec.Value = new CodecRecord("hevc_videotoolbox", ""),
            out EncodingController from);
        SetUp();

        ChosenEncoder chosen = Choose(format, from, hasFFmpeg: true, out _, s_ffmpeg)!;

        Assert.That(((FFmpegVideoEncoderSettings)Apply(chosen, "video.mkv").VideoSettings).Codec.Value.Name, Is.EqualTo("libx265"),
            "the one that needs no graphics card comes first");
    }

    [Test]
    public void Nothing_writes_a_format_that_nobody_knows()
    {
        Assert.That(Choose(new RemoteComputerExportFormat(".xyz", ""), null, hasFFmpeg: false, out bool needsFFmpeg, s_ffmpeg, s_mac), Is.Null);
        Assert.That(needsFFmpeg, Is.False);
    }

    // Before anything is sent, only the format is known.
    [Test]
    public void The_format_alone_tells_whether_there_is_an_encoder()
    {
        RemoteComputerExportFormat format = Describe(s_mac, "video.mp4", _ => { }, out _);
        Assert.That(Choose(format, null, hasFFmpeg: false, out _, s_ffmpeg, s_windows)?.Encoder, Is.SameAs(s_windows));
        Assert.That(Choose(format, null, hasFFmpeg: true, out _, s_ffmpeg)?.Encoder, Is.SameAs(s_ffmpeg));
    }
}
#endif
