namespace Beutl.AgentToolkit.Rendering;

public sealed record ExportVideoResponse(
    string OutputPath,
    long Frames,
    long Samples,
    string Duration,
    string Encoder,
    IReadOnlyList<string> Warnings)
{
    public int AudioChannels { get; init; }

    // Measured by decoding the written file. Null without audio, when it cannot be decoded, and for silence.
    public double? AudioIntegratedLufs { get; init; }

    public double? AudioTruePeakDbtp { get; init; }
}
