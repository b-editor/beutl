namespace Beutl.AgentToolkit.Rendering;

// What an FFmpeg export wrote, as the worker resolved it and the settings that were applied.
public sealed record ExportedEncoderSettings(
    string? VideoCodec,
    string? PixelFormat,
    string? ColorPrimaries,
    string? ColorTransfer,
    string? ColorMatrix,
    string? ColorRange,
    IReadOnlyDictionary<string, string> EncoderOptions,
    int? VideoBitrate,
    string? AudioCodec,
    int? AudioBitrate,
    IReadOnlyDictionary<string, string> ContainerOptions
);
