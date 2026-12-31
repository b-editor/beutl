namespace Beutl.AgentToolkit.Rendering;

public sealed record ExportVideoResponse(
    string OutputPath,
    long Frames,
    long Samples,
    string Duration,
    string Encoder,
    IReadOnlyList<string> Warnings)
{
    // The computer that made the file, when it was not this one. Encoder is what the export was set up with here then.
    public string? Computer { get; init; }

    // The preset that the settings were saved as.
    public string? SavedPreset { get; init; }

    // How many files the encoder wrote, when it is not one, as for an image sequence. OutputPath is the first of them then.
    public int? FileCount { get; init; }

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
