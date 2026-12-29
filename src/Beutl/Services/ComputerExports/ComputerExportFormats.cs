using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.RemoteControl;

namespace Beutl.Services.ComputerExports;

// An encoder of this computer, with its settings as it writes them.
internal sealed record ChosenEncoder(ControllableEncodingExtension Encoder, JsonObject? Video, JsonObject? Audio);

// Tells another computer what an export writes, and finds an encoder there. The one that the export was set up with keeps all of
// its settings. Another one gets the format, the size, the rates and the codecs.
internal static class ComputerExportFormats
{
    // Of the codecs that FFmpeg has several encoders for, those that need no special hardware.
    private static readonly string[] s_preferredCodecs =
        ["libx264", "libx265", "prores_ks", "libsvtav1", "libvpx-vp9", "mjpeg", "aac", "alac", "libmp3lame", "libopus", "flac", "pcm_s16le"];

    public static RemoteComputerExportFormat Describe(ControllableEncodingExtension encoder, EncodingController controller)
    {
        VideoEncoderSettings video = controller.VideoSettings;
        AudioEncoderSettings audio = controller.AudioSettings;
        Rational rate = video.FrameRate.Value;
        VideoDynamicRange? range = video.GetDynamicRange();
        string? codec = EncoderFacts.DescribeVideoCodec(controller);
        // As the encoder of the Mac does, whatever its settings say: H.264 has no HDR. FFmpeg does what it is told.
        if (codec == "H.264" && range is VideoDynamicRange.Hdr10 or VideoDynamicRange.Hlg && video is not FFmpegVideoEncoderSettings) codec = "HEVC";
        return new RemoteComputerExportFormat(
            Path.GetExtension(controller.OutputFile).ToLowerInvariant(),
            TypeFormat.ToString(encoder.GetType()),
            controller.IsVideoEnabled
                ? new RemoteComputerExportVideo(
                    video.DestinationSize.Value.Width, video.DestinationSize.Value.Height, $"{rate.Numerator}/{rate.Denominator}",
                    codec,
                    EncoderFacts.VideoRate(video) is { } bits ? (int)Math.Min(bits, int.MaxValue) : null,
                    video.IsUsed(video.KeyframeRate) && video.KeyframeRate.Value > 0 ? video.KeyframeRate.Value : null,
                    range?.ToString())
                : null,
            controller.IsAudioEnabled
                ? new RemoteComputerExportAudio(
                    audio.SampleRate.Value, audio.Channels.Value, EncoderFacts.DescribeAudioCodec(controller),
                    EncoderFacts.HasBitRate(controller) && audio.Bitrate.Value > 0 ? audio.Bitrate.Value : null)
                : null);
    }

    // Null when no encoder here writes the format. needsFFmpeg says whether one would once FFmpeg is installed. videoSettings and
    // audioSettings are those of the encoder that the format names.
    public static ChosenEncoder? Choose(
        IEnumerable<ControllableEncodingExtension> encoders, RemoteComputerExportFormat format, JsonElement? videoSettings, JsonElement? audioSettings,
        bool hasFFmpeg, out bool needsFFmpeg)
    {
        needsFFmpeg = false;
        string file = "export" + format.FileType;
        foreach (ControllableEncodingExtension encoder in encoders
                     .Where(encoder => encoder.IsSupported(file))
                     .OrderByDescending(IsNamed)
                     .ThenBy(encoder => encoder is FFmpegControlledEncodingExtension))
        {
            if (encoder is FFmpegControlledEncodingExtension && !hasFFmpeg)
            {
                needsFFmpeg = true;
                continue;
            }

            EncodingController controller = encoder.CreateController(file);
            if (IsNamed(encoder) && videoSettings is { } video && audioSettings is { } audio)
            {
                EncoderSettingsJson.Populate(controller.VideoSettings, JsonObject.Create(video)!);
                EncoderSettingsJson.Populate(controller.AudioSettings, JsonObject.Create(audio)!);
                // FFmpeg has encoders that only some systems do, and then falls back to one for another codec.
                if (!SetCodecs(controller, format)) continue;
            }
            else if (!SetUp(controller, format))
            {
                continue;
            }

            needsFFmpeg = false;
            return new ChosenEncoder(
                encoder, EncoderSettingsJson.Serialize(controller.VideoSettings), EncoderSettingsJson.Serialize(controller.AudioSettings));
        }

        return null;

        bool IsNamed(ControllableEncodingExtension encoder) => TypeFormat.ToString(encoder.GetType()) == format.Encoder;
    }

    private static bool SetUp(EncodingController controller, RemoteComputerExportFormat format)
    {
        if (format.Video is { } video)
        {
            VideoEncoderSettings settings = controller.VideoSettings;
            settings.DestinationSize.Value = new PixelSize(video.Width, video.Height);
            if (Rational.TryParse(video.FrameRate, CultureInfo.InvariantCulture, out Rational rate)) settings.FrameRate.Value = rate;
            if (Enum.TryParse(video.DynamicRange, out VideoDynamicRange range) && range != VideoDynamicRange.Sdr)
            {
                // The encoder of the Mac would write HEVC in place of H.264.
                if (!settings.DynamicRanges.Contains(range) || (video.Codec == "H.264" && settings is not FFmpegVideoEncoderSettings)) return false;
                settings.SetDynamicRange(range);
            }

            if (video.BitRate is { } bits)
            {
                settings.Bitrate.Value = bits;
                // With crf, x264 would take no notice of the bit rate.
                if (settings is FFmpegVideoEncoderSettings ffmpeg)
                    ffmpeg.Options.Value = [.. ffmpeg.Options.Value.Where(option => option.Name.Value != "crf")];
            }

            if (video.KeyframeInterval is { } frames) settings.KeyframeRate.Value = frames;
        }

        if (format.Video is null) LeaveOut(controller.VideoSettings);
        if (format.Audio is null) LeaveOut(controller.AudioSettings);
        if (!SetCodecs(controller, format)) return false;
        if (format.Audio is { } audio)
        {
            AudioEncoderSettings settings = controller.AudioSettings;
            settings.Channels.Value = audio.Channels;
            settings.SampleRate.Value = audio.SampleRate;
            if (audio.BitRate is { } bits) settings.Bitrate.Value = settings.GetClosestBitrate(bits);
        }

        return controller.IsVideoEnabled == format.Video is not null && controller.IsAudioEnabled == format.Audio is not null;
    }

    // The encoder of Windows has a codec that stands for none. The others go by the file.
    private static void LeaveOut(MediaEncoderSettings settings)
    {
        if (EncoderFacts.FindCodec(settings) is { ValueType.IsEnum: true } property && Enum.TryParse(property.ValueType, "None", out object? none))
            property.Value = none;
    }

    private static bool SetCodecs(EncodingController controller, RemoteComputerExportFormat format)
        => SetCodec(controller.VideoSettings, format.Video?.Codec, () => EncoderFacts.DescribeVideoCodec(controller))
           && SetCodec(controller.AudioSettings, format.Audio?.Codec, () => EncoderFacts.DescribeAudioCodec(controller))
           && IsPossible(controller);

    // The encoder of Windows throws for a codec that the file cannot have.
    private static bool IsPossible(EncodingController controller)
    {
        try
        {
            _ = controller.IsVideoEnabled;
            _ = controller.IsAudioEnabled;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool SetCodec(MediaEncoderSettings settings, string? codec, Func<string?> describe)
    {
        if (codec is null || describe() == codec) return true;
        if (EncoderFacts.FindCodec(settings) is not { } property) return false;

        object? before = property.Value;
        IEnumerable<object> choices = settings switch
        {
            FFmpegVideoEncoderSettings => SortCodecs(VideoCodecChoicesProvider.GetChoices()),
            FFmpegAudioEncoderSettings => SortCodecs(AudioCodecChoicesProvider.GetChoices()),
            _ when property.ValueType.IsEnum => Enum.GetValues(property.ValueType).Cast<object>(),
            _ => [],
        };
        foreach (object choice in choices)
        {
            property.Value = choice;
            if (describe() == codec) return true;
        }

        property.Value = before;
        return false;

        static IEnumerable<object> SortCodecs(IEnumerable<object> codecs) => codecs.OfType<CodecRecord>()
            .OrderBy(codec => Array.IndexOf(s_preferredCodecs, codec.Name) is >= 0 and var place ? place : int.MaxValue);
    }
}
