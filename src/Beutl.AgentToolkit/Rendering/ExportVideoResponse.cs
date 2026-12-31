namespace Beutl.AgentToolkit.Rendering;

public sealed record ExportVideoResponse(
    string OutputPath,
    long Frames,
    long Samples,
    string Duration,
    string Encoder,
    IReadOnlyList<string> Warnings)
{
    // The size of the picture that was written; null without video.
    public int? Width { get; init; }

    public int? Height { get; init; }

    public int AudioChannels { get; init; }

    // Measured by decoding the written file. Null without audio, when it cannot be decoded, and for silence.
    public double? AudioIntegratedLufs { get; init; }

    public double? AudioTruePeakDbtp { get; init; }

    // The FFmpeg encoder settings the file was written with; null for encoders other than FFmpeg.
    public ExportedEncoderSettings? EncoderSettings { get; init; }
}
