using Beutl.Editor.Services;

namespace Beutl.AgentToolkit.Rendering;

public sealed record AudioSilenceRange(double StartSeconds, double EndSeconds);

public sealed record AudioLoudnessReadings(
    double? IntegratedLufs,
    double? MomentaryMaxLufs,
    double? ShortTermMaxLufs,
    double? LoudnessRangeLu,
    double? SamplePeakDbfs,
    double? TruePeakDbtp,
    long ClippedSamples,
    double? FirstClippedSeconds,
    IReadOnlyList<AudioSilenceRange> SilentRanges
)
{
    internal static AudioLoudnessReadings From(AudioLoudnessMetrics metrics)
    {
        return new AudioLoudnessReadings(
            Round(metrics.IntegratedLufs),
            Round(metrics.MomentaryMaxLufs),
            Round(metrics.ShortTermMaxLufs),
            Round(metrics.LoudnessRangeLu),
            Round(metrics.SamplePeakDbfs),
            Round(metrics.TruePeakDbtp),
            metrics.ClippedSamples,
            metrics.FirstClippedSeconds is { } seconds ? RoundSeconds(seconds) : null,
            [
                .. metrics.SilentRanges.Select(range => new AudioSilenceRange(
                    RoundSeconds(range.StartSeconds),
                    RoundSeconds(range.EndSeconds)
                )),
            ]
        );

        static double? Round(double? value) =>
            value is { } number ? Math.Round(number, 2, MidpointRounding.AwayFromZero) : null;
    }

    internal static double RoundSeconds(double seconds) => Math.Round(seconds, 4, MidpointRounding.AwayFromZero);
}
