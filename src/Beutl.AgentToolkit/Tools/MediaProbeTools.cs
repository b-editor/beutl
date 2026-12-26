using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Media;
using Beutl.Media.Decoding;
using ModelContextProtocol.Server;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tools;

public sealed record ProbedVideo(
    int Width,
    int Height,
    double? DurationSeconds,
    long? FrameRateNumerator,
    long? FrameRateDenominator,
    string? Codec,
    string? ColorPrimaries,
    string? Transfer,
    string? Matrix,
    string? ColorRange,
    bool HasIccProfile
);

public sealed record ProbedAudio(double? DurationSeconds, int? SampleRate, int? Channels, string? Codec);

public sealed record ProbedImage(int Width, int Height, string Format, string EncodedOrientation);

public sealed record MediaProbeEntry(
    string? Path,
    ProbedVideo? Video = null,
    ProbedAudio? Audio = null,
    ProbedImage? Image = null,
    ToolError? Error = null
);

public sealed record MediaProbeResponse(IReadOnlyList<MediaProbeEntry> Files);

[McpServerToolType]
public sealed class MediaProbeTools(DecoderRegistry decoders) : ToolBase
{
    [McpServerTool(Name = "probe_media", ReadOnly = true)]
    [Description(
        "Inspects local media before placement, without changing the scene. Returns the configured decoder's primary video/audio stream metadata, or raster image header information. Unavailable metadata is not reported as a value, and video rotation is not exposed by the decoder interface. Each result corresponds to the input at the same index."
    )]
    public ValueTask<ToolResult<MediaProbeResponse>> ProbeMedia(
        [Description("One to 32 absolute file paths on the Beutl host. URLs and directories are not supported.")]
            string[] paths,
        CancellationToken cancellationToken = default
    ) =>
        ExecuteAsync(async () =>
        {
            if (paths is not { Length: >= 1 and <= 32 })
                throw ReconcileException.Rejected("Supply between 1 and 32 absolute file paths.", nameof(paths));

            return await Task.Run(
                    () =>
                    {
                        var results = new MediaProbeEntry[paths.Length];
                        for (int i = 0; i < paths.Length; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            results[i] = ProbeOne(paths[i]);
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        return new MediaProbeResponse(results);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        });

    private MediaProbeEntry ProbeOne(string? input)
    {
        try
        {
            string path = ToolPaths.RequireAbsolute(input, "paths");
            var file = new FileInfo(path);
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0 || file.Length <= 0)
                throw ReconcileException.Rejected("The path must point to a non-empty media file.", path);

            using (var stream = file.OpenRead())
            using (SKCodec? codec = SKCodec.Create(stream))
            {
                if (codec is not null && codec.FrameCount <= 1)
                {
                    return new MediaProbeEntry(
                        path,
                        Image: new ProbedImage(
                            codec.Info.Width,
                            codec.Info.Height,
                            codec.EncodedFormat.ToString(),
                            codec.EncodedOrigin.ToString()
                        )
                    );
                }
            }

            using MediaReader reader = MediaReader.Open(path, new MediaOptions { IsBackground = true }, decoders);
            ProbedVideo? video = reader.HasVideo ? ToVideo(reader.VideoInfo) : null;
            ProbedAudio? audio = reader.HasAudio ? ToAudio(reader.AudioInfo) : null;
            if (video is null && audio is null)
                throw ReconcileException.Rejected("No supported video or audio stream was found.", path);

            return new MediaProbeEntry(path, video, audio);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new MediaProbeEntry(input, Error: ToolErrorMapper.Map(ex));
        }
    }

    private static ProbedVideo ToVideo(VideoStreamInfo info)
    {
        VideoColorTags color = info.ColorTags;
        bool hasFrameRate = info.FrameRate.Numerator > 0 && info.FrameRate.Denominator > 0;
        return new ProbedVideo(
            info.FrameSize.Width,
            info.FrameSize.Height,
            PositiveDuration(info.Duration.ToDouble()),
            hasFrameRate ? info.FrameRate.Numerator : null,
            hasFrameRate ? info.FrameRate.Denominator : null,
            CodecName(info.CodecName),
            color.Primaries == BitmapColorPrimaries.Unknown ? null : color.Primaries.ToString(),
            color.Transfer == BitmapColorTransfer.Unknown ? null : color.Transfer.ToString(),
            color.Matrix == VideoColorMatrix.Unknown ? null : color.Matrix.ToString(),
            color.Range == VideoColorRange.Unknown ? null : color.Range.ToString(),
            info.HasIccProfile
        );
    }

    private static ProbedAudio ToAudio(AudioStreamInfo info) =>
        new(
            PositiveDuration(info.Duration.ToDouble()),
            info.SampleRate > 0 ? info.SampleRate : null,
            info.NumChannels > 0 ? info.NumChannels : null,
            CodecName(info.CodecName)
        );

    private static double? PositiveDuration(double seconds) => double.IsFinite(seconds) && seconds > 0 ? seconds : null;

    private static string? CodecName(string name) =>
        string.IsNullOrWhiteSpace(name) || name.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? null : name;
}
