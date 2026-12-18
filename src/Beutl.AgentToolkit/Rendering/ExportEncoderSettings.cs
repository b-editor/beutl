using Beutl.FFmpegIpc;

namespace Beutl.AgentToolkit.Rendering;

// The FFmpeg encoder settings an agent requested for one export. Null properties keep the encoder's defaults.
public sealed record ExportEncoderSettings
{
    public string? VideoCodec { get; init; }

    public string? PixelFormat { get; init; }

    public FFColorPrimaries? ColorPrimaries { get; init; }

    public FFColorTransfer? ColorTransfer { get; init; }

    public FFColorSpace? ColorMatrix { get; init; }

    public FFColorRange? ColorRange { get; init; }

    public IReadOnlyDictionary<string, string>? EncoderOptions { get; init; }

    public string? AudioCodec { get; init; }

    public int? AudioBitrate { get; init; }

    public IReadOnlyDictionary<string, string>? ContainerOptions { get; init; }

    public bool HasAnySettings =>
        VideoCodec is not null
        || PixelFormat is not null
        || ColorPrimaries is not null
        || ColorTransfer is not null
        || ColorMatrix is not null
        || ColorRange is not null
        || EncoderOptions is not null
        || AudioCodec is not null
        || AudioBitrate is not null
        || ContainerOptions is not null;
}
