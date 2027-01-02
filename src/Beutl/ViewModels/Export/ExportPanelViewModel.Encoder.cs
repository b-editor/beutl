using System.Text.Json.Nodes;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.ViewModels.Tools;
using static Beutl.Models.EncoderFacts;

namespace Beutl.ViewModels.Export;

// What the choices of the panel mean for the encoder.
internal sealed partial class ExportPanelViewModel
{
    // What the choices last gave each setting of the encoder. One that is something else by now was changed on the page of
    // details, and stays that way until the row that decides it is used again.
    private readonly Dictionary<(bool IsVideo, string Name), object?> _given = [];

    // The length of what is exported that the settings were last worked out for.
    private MediaTime _length;

    private void ApplyChoices()
    {
        if (Draft.Value is not { } draft || _isApplying) return;

        Quietly(() =>
        {
            UpdateDestination();
            draft.Range.Value = _range;
            draft.SizeLimit = Purpose.Value == ExportPurpose.Discord ? (long)(SizeLimit * 1024 * 1024) : null;
            if (Purpose.Value != ExportPurpose.Preset) draft.FrameFit.Value = Purpose.Value != ExportPurpose.Vertical ? FrameFitMode.Letterbox
                : Option(FitChoice) == 0 ? FrameFitMode.Crop
                : FrameFitMode.BlurredBackground;
            draft.Loudness.Value = Choices.Any(choice => choice.Id == LoudnessChoice) ? ChosenLoudness : null;
            if (draft.Controller.Value is { } controller) Apply(controller);
        });
        // A row says nothing of a setting that is no longer what it gave.
        foreach (ExportChoiceViewModel choice in Choices)
        {
            choice.MarkAsOwn(choice.Id != LimitChoice && DecidedBy(choice.Id).Any(IsOwn));
            choice.IsUsed.Value = draft.Controller.Value is not { } encoder || choice.Id switch
            {
                QualityChoice => HasQuality(encoder),
                LoudnessChoice => encoder.IsAudioEnabled,
                ChaptersChoice => TakesChapters,
                _ => true,
            };
        }

        UpdateThumbnail();
        Describe();
        ShowLoudness();
        ShowChapters();
        Check();
    }

    // The bit rate for Discord goes by the length, which changes with that of the scene. What was changed on the page of details stays.
    private void FollowLength()
    {
        if (Purpose.Value == ExportPurpose.Discord && _length != ExportedRange.Duration) ApplyChoices();
    }

    // The lists of codecs were empty without FFmpeg, where a codec stands for its name alone. The draft stays with what was set
    // in it, and gets the listed codecs of those names.
    private void FollowFFmpeg()
    {
        if (Draft.Value?.Controller.Value is { VideoSettings: FFmpegVideoEncoderSettings video, AudioSettings: FFmpegAudioEncoderSettings audio })
        {
            Quietly(() =>
            {
                FindListed(video.Codec, VideoCodecChoicesProvider.GetChoices);
                FindListed(audio.Codec, AudioCodecChoicesProvider.GetChoices);
            });
        }

        // A scene that got another size or rate meanwhile is followed, as when the panel opens.
        if (_format == SceneFormat) ShowChoices();
        else FollowSceneFormat();

        // The property would keep the one that it has, which is equal by its name.
        void FindListed(IProperty<CodecRecord> codec, Func<IReadOnlyList<object>> list)
        {
            // The default one needs no list, which a worker has to give.
            if (codec.Value.Equals(CodecRecord.Default)) return;

            bool isGiven = _given.ContainsKey(KeyOf(codec)) && !IsOwn(codec);
            codec.SetValueEvenIfEqual(CodecRecord.Find(list(), codec.Value.Name));
            // One that the panel gave stays the panel's, also where it is the default one now.
            if (isGiven) _given[KeyOf(codec)] = codec.Value;
        }
    }

    // Whether a bit rate decides it. There is none in a WAV, and none is used with the crf of x264.
    private bool HasQuality(EncodingController controller)
        => Purpose.Value == ExportPurpose.Audio ? HasBitRate(controller) : controller.VideoSettings.IsUsed(controller.VideoSettings.Bitrate);

    // In MB.
    private double SizeLimit => HasCustomLimit ? CustomLimit : s_limits[Math.Min(Option(LimitChoice), s_limits.Length - 1)];

    // The settings that a row decides.
    private IEnumerable<IProperty> DecidedBy(string choice)
    {
        if (Draft.Value?.Controller.Value is not { VideoSettings: { } video, AudioSettings: { } audio }) return [];

        var ffmpeg = video as FFmpegVideoEncoderSettings;
        return choice switch
        {
            SizeChoice or AspectChoice => [video.DestinationSize],
            RateChoice => [video.FrameRate],
            QualityChoice => [Purpose.Value == ExportPurpose.Audio ? audio.Bitrate : video.Bitrate],
            LimitChoice => ffmpeg is null ? [video.Bitrate, video.DestinationSize] : [video.Bitrate, video.DestinationSize, ffmpeg.Options],
            BackgroundChoice when ffmpeg is not null => [ffmpeg.Codec, ffmpeg.Format, ffmpeg.Options],
            _ => [],
        };
    }

    // The row is used, so it decides them again.
    private void Release(string choice)
    {
        foreach (IProperty setting in DecidedBy(choice)) _given.Remove(KeyOf(setting));
    }

    private bool IsOwn(IProperty setting) => _given.TryGetValue(KeyOf(setting), out object? given) && !Equals(given, Read(setting));

    private void Give<T>(IProperty<T> setting, T value)
    {
        if (IsOwn(setting)) return;

        setting.Value = value;
        _given[KeyOf(setting)] = Read(setting);
    }

    private static (bool, string) KeyOf(IProperty setting) => (setting.GetOwnerObject() is VideoEncoderSettings, setting.Name);

    // The options of FFmpeg are edited in their list, so what they say is compared.
    private static object? Read(IProperty setting) => setting.Value is IEnumerable<AdditionalOption> options ? ToText(options) : setting.Value;

    private static string ToText(IEnumerable<AdditionalOption> options)
        => string.Join('\n', options.Select(option => $"{option.Name.Value}={option.Value.Value}"));

    private void Apply(EncodingController controller)
    {
        VideoEncoderSettings video = controller.VideoSettings;
        AudioEncoderSettings audio = controller.AudioSettings;
        // The bit rate goes by the size and the rate that the video really gets.
        Rational rate = IsOwn(video.FrameRate) ? video.FrameRate.Value : Purpose.Value switch
        {
            ExportPurpose.YouTube => FrameRates(Scene.GetFrameRate())[Option(RateChoice)],
            ExportPurpose.Gif => new Rational(s_gifRates[Option(RateChoice)], 1),
            _ => Scene.GetFrameRate(),
        };
        _length = ExportedRange.Duration;
        double seconds = Math.Max(0.1, _length.ToSeconds());
        PixelSize size = IsOwn(video.DestinationSize) ? video.DestinationSize.Value : Purpose.Value switch
        {
            ExportPurpose.YouTube => ScaleTo(s_youTubeHeights[Option(SizeChoice)]),
            ExportPurpose.Vertical => s_verticalSizes[Option(AspectChoice)],
            ExportPurpose.Gif => ScaleToWidth(s_gifWidths[Option(SizeChoice)]),
            ExportPurpose.Discord => Scene.FrameSize.Value,
            ExportPurpose.Audio => Scene.FrameSize.Value,
            _ when HasCustomSize => new PixelSize(CustomWidth, CustomHeight),
            _ => ScaleTo(s_heights[Option(SizeChoice)]),
        };
        int channels = CountChannels();
        int audioBits = ForChannels(Purpose.Value == ExportPurpose.Audio ? s_audioRates[Option(QualityChoice)] : 192_000, channels);
        double videoBits;
        if (Purpose.Value == ExportPurpose.Discord)
        {
            double limit = SizeLimit * 1024 * 1024 * 8;
            // The encoder of Windows takes no less than 96 kbps.
            audioBits = channels > 1 && limit / seconds > 1_500_000 ? 128_000 : 96_000;
            videoBits = Math.Clamp((limit * 0.94 / seconds) - audioBits, 50_000, 20_000_000);
            // Fewer pixels look better than more of them that are starved.
            int height = videoBits > 2_500_000 ? 1080 : videoBits > 1_000_000 ? 720 : 480;
            if (Math.Min(size.Width, size.Height) > height) size = ScaleTo(height);
        }
        else if (Purpose.Value == ExportPurpose.YouTube)
        {
            // As its page of recommended upload settings has them.
            bool isHdr = video.GetDynamicRange() is VideoDynamicRange.Hdr10 or VideoDynamicRange.Hlg;
            videoBits = s_youTubeRates[Option(SizeChoice)] * 1e6 * (rate.ToDouble() > 45 ? 1.5 : 1) * (isHdr ? 1.25 : 1);
            audioBits = channels switch { 1 => 128_000, 2 => 384_000, _ => 512_000 };
        }
        else
        {
            videoBits = 8e6 * Math.Pow(size.Width * (double)size.Height / (1920 * 1080), 0.9) * Math.Pow(rate.ToDouble() / 30, 0.6)
                        * s_quality[Purpose.Value is ExportPurpose.Mp4 or ExportPurpose.X or ExportPurpose.Vertical ? Option(QualityChoice) : 1];
        }

        Give(video.DestinationSize, size);
        // A preset has all the rest already, but for the rate of the sound where it goes by the scene.
        if (Purpose.Value == ExportPurpose.Preset)
        {
            if (!SetsSampleRate(_preset!)) Give(audio.SampleRate, UsualSampleRate);
            return;
        }

        Give(video.FrameRate, rate);
        if (Purpose.Value is not (ExportPurpose.Gif or ExportPurpose.Editing)) Give(video.Bitrate, (int)Math.Round(videoBits / 1000) * 1000);
        // YouTube asks for half a second. Two seconds otherwise, for the encoders that do not choose it themselves.
        if (Purpose.Value == ExportPurpose.YouTube) Give(video.KeyframeRate, Math.Max(1, (int)Math.Round(rate.ToDouble() / 2)));
        else if (video.KeyframeRate.DefaultValue > 0) Give(video.KeyframeRate, Math.Max(1, (int)Math.Round(rate.ToDouble() * 2)));
        Give(audio.Channels, channels);
        Give(audio.SampleRate, UsualSampleRate);
        Give(audio.Bitrate, audio.GetClosestBitrate(audioBits));
        if (video is FFmpegVideoEncoderSettings ffmpegVideo && audio is FFmpegAudioEncoderSettings ffmpegAudio)
            Apply(ffmpegVideo, ffmpegAudio, videoBits);
    }

    // The channels of the scene, as far as the purpose takes them: MP3 and the sites have no more than two, and the encoders of
    // the systems write no more than six as AAC.
    private int CountChannels() => Math.Min(Scene.GetChannelLayout().ChannelCount, Purpose.Value switch
    {
        ExportPurpose.X or ExportPurpose.Vertical or ExportPurpose.Discord => 2,
        ExportPurpose.Mp4 or ExportPurpose.YouTube => 6,
        ExportPurpose.Audio when FileExtension == ".mp3" => 2,
        ExportPurpose.Audio when FileExtension == ".m4a" => 6,
        _ => int.MaxValue,
    });

    // From the bit rate that two channels get.
    private static int ForChannels(int stereo, int channels) => stereo * channels / 2;

    // AAC and MP3 take these two everywhere, and no more than 48 kHz. PCM takes any.
    private int UsualSampleRate
        => Purpose.Value == ExportPurpose.Editing || (Draft.Value?.Controller.Value is { } controller && DescribeAudioCodec(controller) == "PCM")
            ? Scene.GetSampleRate()
            : Scene.GetSampleRate() is 22050 or 44100 or 88200 ? 44100
            : 48000;

    private static bool SetsSampleRate(OutputPresetItem preset)
        => IsSet(OutputViewModel.AppliesFrameSizeAndRatesKey, preset) || IsSet(OutputViewModel.AppliesSampleRateKey, preset);

    private static bool IsSet(string key, OutputPresetItem preset) => preset.Json[key] is JsonValue value && value.TryGetValue(out bool isSet) && isSet;

    private void Apply(FFmpegVideoEncoderSettings video, FFmpegAudioEncoderSettings audio, double videoBits)
    {
        if (Purpose.Value == ExportPurpose.Editing)
        {
            bool keepsAlpha = Option(BackgroundChoice) == 1;
            Give(video.Codec, CodecRecord.Find(VideoCodecChoicesProvider.GetChoices(), "prores_ks"));
            Give(video.Format, keepsAlpha ? FFPixelFormat.YUVA444P10LE : FFPixelFormat.None);
            GiveOptions(("profile", keepsAlpha ? "4" : "2"), ("vendor", "apl0"));
            Give(audio.Codec, CodecRecord.Find(AudioCodecChoicesProvider.GetChoices(), "pcm_s16le"));
            Give(audio.Format, FFmpegAudioEncoderSettings.AudioFormat.S16);
        }
        else if (Draft.Value.Controller.Value is { IsVideoEnabled: false })
        {
            // Each format of sound alone has samples of its own.
            Give(audio.Format, FFmpegAudioEncoderSettings.AudioFormat.Default);
        }
        else if (Purpose.Value != ExportPurpose.Gif)
        {
            Give(video.Codec, CodecRecord.Default);
            // With crf, x264 would take no notice of the bit rate.
            if (Purpose.Value == ExportPurpose.Discord)
                GiveOptions(("preset", "slow"), ("profile", "high"), ("maxrate", $"{(long)(videoBits * 1.2)}"), ("bufsize", $"{(long)(videoBits * 2)}"));
            else
                GiveOptions(("preset", "medium"), ("profile", "high"));
        }

        // Another codec has options of its own. The editors follow the list, so it is replaced only for others.
        void GiveOptions(params (string Name, string Value)[] options)
        {
            CoreList<AdditionalOption> list = [.. options.Select(option => new AdditionalOption(option.Name, option.Value))];
            bool isNew = !_given.ContainsKey(KeyOf(video.Options)) || ToText(list) != ToText(video.Options.Value);
            if (isNew && !IsOwn(video.Codec)) Give(video.Options, list);
        }
    }
}
