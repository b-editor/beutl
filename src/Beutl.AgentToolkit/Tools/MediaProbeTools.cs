using System.ComponentModel;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.Utilities;
using ModelContextProtocol.Server;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tools;

public sealed record ProbeMediaResponse(string SchemaVersion, IReadOnlyList<ProbedMediaFile> Files);

// One file's probe. Kind is video, audio, image or unknown; fields that do not apply to the
// file (or that its decoder did not report) are omitted from the JSON.
public sealed record ProbedMediaFile(
    string Path,
    bool Exists,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? FileSizeBytes,
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Width = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Height = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Format = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Animated = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? FrameCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? FrameRateNumerator = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? FrameRateDenominator = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? FrameRate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? DurationSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? HasVideo = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? HasAudio = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? VideoCodec = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AudioCodec = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? SampleRate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Channels = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ColorTransfer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ColorPrimaries = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ColorMatrix = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ColorRange = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? HasIccProfile = null);

[McpServerToolType]
public sealed class MediaProbeTools(DecoderRegistry decoders) : ToolBase
{
    private const int MaxPaths = 20;

    private const string KindVideo = "video";
    private const string KindAudio = "audio";
    private const string KindImage = "image";
    private const string KindUnknown = "unknown";

    [McpServerTool(Name = "probe_media", ReadOnly = true)]
    [Description("Inspects local media files through Beutl's registered decoders (and Skia for still images) without placing them on a timeline or needing a session. Pass path for one file or paths for a batch of up to 20; duplicates across path and paths are probed once and results follow the first occurrence. Returns per file: path, exists, fileSizeBytes, kind (video, audio, image or unknown) and, when the file is readable, width, height, frame rate (frameRateNumerator/frameRateDenominator and frameRate in fps), durationSeconds, hasVideo/hasAudio, videoCodec/audioCodec, sampleRate, channels, and image format/animated/frameCount; animated images also report durationSeconds and frameRate; color fields (colorTransfer, colorPrimaries, colorMatrix, colorRange, hasIccProfile) appear only when the video stream declares them. A missing or unreadable file is reported in its own entry's error instead of failing the batch.")]
    public ValueTask<ToolResult<ProbeMediaResponse>> ProbeMedia(
        [Description("Absolute path of one media file to inspect. Combine with paths for a batch; repeated paths are probed once, keeping the first occurrence.")]
        string? path = null,
        [Description("Absolute paths of the media files to inspect, at most 20 per call including path. Combine with path; entries are probed in order.")]
        string[]? paths = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            var requested = new List<string?>(1 + (paths?.Length ?? 0));
            if (path is not null) requested.Add(path);
            if (paths is not null) requested.AddRange(paths);
            if (requested.Count == 0)
                throw ReconcileException.Rejected("Supply at least one absolute file path via path or paths.", nameof(paths));
            if (requested.Count > MaxPaths)
                throw ReconcileException.Rejected($"Give 1 to {MaxPaths} paths across path and paths.", nameof(paths));

            string?[] unique = Deduplicate(requested);
            ProbedMediaFile[] files = await Task.Run(
                () => unique.Select(requestedPath => ProbeOne(requestedPath, cancellationToken)).ToArray(),
                cancellationToken).ConfigureAwait(false);
            return new ProbeMediaResponse(SchemaVersion.Current, files);
        });
    }

    private static string?[] Deduplicate(IReadOnlyList<string?> requested)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<string?>(requested.Count);
        foreach (string? requestedPath in requested)
        {
            if (seen.Add(PathKey(requestedPath)))
                unique.Add(requestedPath);
        }

        return [.. unique];
    }

    // Absolute paths resolve to the same file however they are spelled (for example with "." segments,
    // symbolic links, or a different case on a case-insensitive volume). Canonical paths follow the
    // volume's actual casing, so distinct files on case-sensitive volumes stay separate. Invalid paths
    // stay distinct by their raw text.
    private static string PathKey(string? rawPath)
    {
        string reported = rawPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(reported) || !Path.IsPathFullyQualified(reported))
            return reported;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(reported);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return reported;
        }

        try
        {
            return FilePathComparison.ResolveCanonicalPath(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or System.Security.SecurityException)
        {
            return fullPath;
        }
    }

    private ProbedMediaFile ProbeOne(string? rawPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string reported = rawPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
            return new ProbedMediaFile(reported, false, null, KindUnknown, "Supply a path.");

        if (!Path.IsPathFullyQualified(rawPath))
            return new ProbedMediaFile(reported, false, null, KindUnknown,
                $"'{rawPath}' is not an absolute path. Pass an absolute path.");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new ProbedMediaFile(reported, false, null, KindUnknown, "Supply a valid filesystem path.");
        }

        if (Directory.Exists(fullPath))
            return new ProbedMediaFile(fullPath, false, null, KindUnknown, "The path is a directory, not a file.");

        string kindByExtension = decoders.FileExtensions.Classify(fullPath) switch
        {
            MediaFileKind.Image => KindImage,
            MediaFileKind.Video => KindVideo,
            MediaFileKind.Audio => KindAudio,
            _ => KindUnknown
        };

        if (!File.Exists(fullPath))
            return new ProbedMediaFile(fullPath, false, null, kindByExtension, "File does not exist.");

        long fileSize;
        try
        {
            fileSize = new FileInfo(fullPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new ProbedMediaFile(fullPath, true, null, kindByExtension, "The file could not be read.");
        }

        var probe = new ProbedMediaFile(fullPath, true, fileSize, kindByExtension);
        // The extension's claim decides which opener is tried first, as in the file browser's
        // probe; the other opener is the fallback for a misnamed file.
        ProbedMediaFile? result = kindByExtension == KindImage
            ? TryProbeImage(probe, cancellationToken) ?? TryProbeMedia(probe, cancellationToken)
            : TryProbeMedia(probe, cancellationToken) ?? TryProbeImage(probe, cancellationToken);
        return result ?? probe with { Error = FailureMessage(kindByExtension) };
    }

    private ProbedMediaFile? TryProbeMedia(ProbedMediaFile probe, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using MediaReader? reader = OpenForProbe(probe.Path, probe.Kind, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (reader is null || (!reader.HasVideo && !reader.HasAudio))
                return null;

            VideoStreamInfo? video = reader.HasVideo ? reader.VideoInfo : null;
            AudioStreamInfo? audio = reader.HasAudio ? reader.AudioInfo : null;
            cancellationToken.ThrowIfCancellationRequested();
            Rational simplifiedRate = video is not null ? ReduceRate(video.FrameRate) : default;
            bool hasFrameRate = video is not null && simplifiedRate.Numerator > 0 && simplifiedRate.Denominator != 0
                                 && double.IsFinite(simplifiedRate.ToDouble()) && simplifiedRate.ToDouble() > 0;

            return probe with
            {
                Kind = reader.HasVideo ? KindVideo : KindAudio,
                Width = video is { FrameSize.Width: > 0 } ? video.FrameSize.Width : null,
                Height = video is { FrameSize.Height: > 0 } ? video.FrameSize.Height : null,
                Animated = reader is AnimatedImageReader or AnimatedPngReader ? video is { NumFrames: > 1 } : null,
                FrameCount = video is { NumFrames: > 0 } ? video.NumFrames : null,
                FrameRateNumerator = hasFrameRate ? simplifiedRate.Numerator : null,
                FrameRateDenominator = hasFrameRate ? simplifiedRate.Denominator : null,
                FrameRate = hasFrameRate ? RoundSeconds(simplifiedRate.ToDouble()) : null,
                DurationSeconds = DurationSecondsOf(video?.Duration, audio?.Duration),
                HasVideo = reader.HasVideo,
                HasAudio = reader.HasAudio,
                VideoCodec = NonEmpty(video?.CodecName),
                AudioCodec = NonEmpty(audio?.CodecName),
                SampleRate = audio is { SampleRate: > 0 } ? audio.SampleRate : null,
                Channels = audio is { NumChannels: > 0 } ? audio.NumChannels : null,
                ColorTransfer = video is { } v && v.ColorTags.Transfer != BitmapColorTransfer.Unknown
                    ? v.ColorTags.Transfer.ToString()
                    : null,
                ColorPrimaries = video is { } v2 && v2.ColorTags.Primaries != BitmapColorPrimaries.Unknown
                    ? v2.ColorTags.Primaries.ToString()
                    : null,
                ColorMatrix = video is { } v3 && v3.ColorTags.Matrix != VideoColorMatrix.Unknown
                    ? v3.ColorTags.Matrix.ToString()
                    : null,
                ColorRange = video is { } v4 && v4.ColorTags.Range != VideoColorRange.Unknown
                    ? v4.ColorTags.Range.ToString()
                    : null,
                HasIccProfile = video is not null ? video.HasIccProfile : null
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // AudioVideo first; a decoder that claims both modes can still refuse the stream it lacks
    // (AVFoundation throws outright for an absent stream), so the single modes follow.
    private MediaReader? OpenForProbe(string path, string kindByExtension, CancellationToken cancellationToken)
    {
        MediaMode preferred = kindByExtension == KindAudio ? MediaMode.Audio : MediaMode.Video;
        MediaMode other = preferred == MediaMode.Video ? MediaMode.Audio : MediaMode.Video;
        return TryOpen(MediaMode.AudioVideo) ?? TryOpen(preferred) ?? TryOpen(other);

        MediaReader? TryOpen(MediaMode mode)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return decoders.OpenMediaFile(path, new MediaOptions(mode) { IsBackground = true });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    // Skia reads the header only, so a still image is probed without decoding its pixels.
    // SVG has no SKCodec; LoadedImage opens it as ImageSource does.
    private static ProbedMediaFile? TryProbeImage(ProbedMediaFile probe, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(Path.GetExtension(probe.Path), ".svg", StringComparison.OrdinalIgnoreCase))
            {
                using LoadedImage loaded = LoadedImage.Open(UriHelper.CreateFromPath(probe.Path));
                cancellationToken.ThrowIfCancellationRequested();
                if (loaded.Size.Width <= 0 || loaded.Size.Height <= 0)
                    return null;
                return probe with
                {
                    Kind = KindImage,
                    Width = loaded.Size.Width,
                    Height = loaded.Size.Height,
                    Format = "Svg",
                    Animated = false
                };
            }

            using SKCodec? codec = SKCodec.Create(probe.Path);
            cancellationToken.ThrowIfCancellationRequested();
            if (codec is null)
                return null;
            if (codec.Info.Width <= 0 || codec.Info.Height <= 0)
                return null;

            int frameCount = codec.FrameCount;
            bool animated = frameCount > 1;
            double? durationSeconds = null;
            double? frameRate = null;
            long? frameRateNumerator = null;
            long? frameRateDenominator = null;
            if (animated)
            {
                long totalDurationMs = 0;
                foreach (SKCodecFrameInfo info in codec.FrameInfo)
                {
                    if (info.Duration > 0)
                        totalDurationMs += info.Duration;
                }

                if (totalDurationMs > 0)
                {
                    double seconds = totalDurationMs / 1000.0;
                    Rational rate = ReduceRate(new Rational(frameCount * 1000L, totalDurationMs));
                    durationSeconds = RoundSeconds(seconds);
                    if (rate.Numerator > 0 && rate.Denominator != 0 && double.IsFinite(rate.ToDouble()) && rate.ToDouble() > 0)
                    {
                        frameRateNumerator = rate.Numerator;
                        frameRateDenominator = rate.Denominator;
                        frameRate = RoundSeconds(rate.ToDouble());
                    }
                }
            }

            return probe with
            {
                Kind = KindImage,
                Width = codec.Info.Width,
                Height = codec.Info.Height,
                Format = codec.EncodedFormat.ToString(),
                Animated = animated,
                FrameCount = animated ? frameCount : null,
                FrameRateNumerator = frameRateNumerator,
                FrameRateDenominator = frameRateDenominator,
                DurationSeconds = durationSeconds,
                FrameRate = frameRate
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string FailureMessage(string kindByExtension) => kindByExtension switch
    {
        KindImage => "No image codec could open the file.",
        KindVideo => "No registered video decoder could open the file.",
        KindAudio => "No registered audio decoder could open the file.",
        _ => "The file was not recognized as an image, video or audio file, and no registered decoder could open it."
    };

    private static double? DurationSecondsOf(Rational? videoDuration, Rational? audioDuration)
    {
        double? maxSeconds = null;
        foreach (Rational? duration in new[] { videoDuration, audioDuration })
        {
            if (duration is { } value)
            {
                double seconds = value.ToDouble();
                if (double.IsFinite(seconds) && seconds > 0)
                    maxSeconds = maxSeconds is { } current ? Math.Max(current, seconds) : seconds;
            }
        }

        return maxSeconds is { } result ? RoundSeconds(result) : null;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    // Reduced, since a whole rate such as 60/2 is reported as 30/1 rather than unreduced.
    private static Rational ReduceRate(Rational rate)
    {
        if (rate.Denominator == 0 || rate.Numerator == 0)
            return rate;
        long divisor = MathUtilities.GreatestCommonDivisor(Math.Abs(rate.Numerator), Math.Abs(rate.Denominator));
        return divisor > 1 ? new Rational(rate.Numerator / divisor, rate.Denominator / divisor) : rate;
    }

    private static double RoundSeconds(double seconds) => Math.Round(seconds, 4, MidpointRounding.AwayFromZero);
}
