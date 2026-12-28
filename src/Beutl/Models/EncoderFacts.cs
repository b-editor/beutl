using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Media.Encoding;

namespace Beutl.Models;

// What the settings of an encoder come to, in terms that do not depend on the encoder.
internal static class EncoderFacts
{
    // The settings of each encoder have a codec of their own. AVFoundation calls that of the sound a format.
    public static IProperty? FindCodec(MediaEncoderSettings settings)
        => settings.Properties.FirstOrDefault(property => property.Name == "Codec")
           ?? settings.Properties.FirstOrDefault(property => property.Name == "Format");

    private static string ReadCodec(MediaEncoderSettings settings)
    {
        object? codec = FindCodec(settings)?.Value;
        string name = codec is CodecRecord record ? record.Name : codec?.ToString() ?? "";
        return name is "Default" or "Auto" ? "" : name;
    }

    // Null when the file decides it, and has none that every encoder agrees on.
    public static string? DescribeVideoCodec(EncodingController controller)
    {
        string name = ReadCodec(controller.VideoSettings);
        return name.ToLowerInvariant() switch
        {
            "" => EndingOf(controller) switch
            {
                ".mp4" or ".m4v" or ".mov" or ".mkv" => "H.264",
                ".webm" => "VP9",
                _ => null,
            },
            var known when known.Contains("265") || known.Contains("hevc") => "HEVC",
            var known when known.Contains("prores") => IsProRes4444(controller.VideoSettings) ? "ProRes 4444" : "ProRes 422",
            var known when known.Contains("av1") => "AV1",
            var known when known.Contains("vp9") => "VP9",
            var known when known.Contains("264") => "H.264",
            "jpeg" or "mjpeg" => "JPEG",
            _ => name,
        };
    }

    public static string? DescribeAudioCodec(EncodingController controller)
    {
        string name = ReadCodec(controller.AudioSettings);
        return name.ToLowerInvariant() switch
        {
            "" => EndingOf(controller) switch
            {
                ".mp4" or ".m4v" or ".mov" or ".m4a" => "AAC",
                ".mp3" => "MP3",
                ".wav" => "PCM",
                ".webm" => "Opus",
                _ => null,
            },
            "float" => "PCM",
            "alac" or "applelossless" => "Apple Lossless",
            "mpeglayer3" => "MP3",
            var known when known.Contains("pcm") => "PCM",
            var known when known.Contains("aac") => "AAC",
            var known when known.Contains("mp3") => "MP3",
            var known when known.Contains("opus") => "Opus",
            _ => name.ToUpperInvariant(),
        };
    }

    private static string EndingOf(EncodingController controller) => Path.GetExtension(controller.OutputFile).ToLowerInvariant();

    private static bool IsProRes4444(VideoEncoderSettings video)
        => video is FFmpegVideoEncoderSettings ffmpeg
           && ffmpeg.Options.Value.Any(option => option is { Name.Value: "profile", Value.Value: "4" or "5" or "4444" or "4444xq" });

    // ProRes has a rate for each profile, which grows with the pixels and the frames. Null for another codec.
    public static double? ProResRate(VideoEncoderSettings video)
        => video is FFmpegVideoEncoderSettings ffmpeg && ffmpeg.Codec.Value.Name.StartsWith("prores", StringComparison.Ordinal)
            ? (IsProRes4444(video) ? 330e6 : 147e6) * video.DestinationSize.Value.Width * video.DestinationSize.Value.Height / (1920 * 1080)
              * video.FrameRate.Value.ToDouble() / 30
            : null;

    // In bits a second, or null when the picture decides it.
    public static double? VideoRate(VideoEncoderSettings video)
        => ProResRate(video) ?? (video.IsUsed(video.Bitrate) && video.Bitrate.Value > 0 ? video.Bitrate.Value : null);

    // What loses nothing has none, and takes about as much as its samples.
    public static bool HasBitRate(EncodingController controller)
        => controller.AudioSettings.IsUsed(controller.AudioSettings.Bitrate) && EndingOf(controller) != ".wav";

    public static double AudioRate(EncodingController controller)
    {
        AudioEncoderSettings audio = controller.AudioSettings;
        return HasBitRate(controller) ? audio.GetClosestBitrate(audio.Bitrate.Value) : audio.SampleRate.Value * 16d * audio.Channels.Value;
    }
}
