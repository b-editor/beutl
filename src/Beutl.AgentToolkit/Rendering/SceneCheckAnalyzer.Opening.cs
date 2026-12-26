using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

public sealed partial class SceneCheckAnalyzer
{
    private const double OpeningSampleIntervalSeconds = 0.1;

    private static (List<MediaTime> Times, double IntervalSeconds) CreateOpeningSamplePlan(
        Scene scene,
        double openingLengthSeconds
    )
    {
        MediaTime openingEnd = MediaTime.FromSeconds(Math.Max(0, openingLengthSeconds));
        Rational rate = scene.GetFrameRate();
        MediaTime frameLength = MediaTime.FromFrames(1, rate);
        double frameSeconds = frameLength.ToSeconds();
        double intervalSeconds =
            frameSeconds > OpeningSampleIntervalSeconds ? frameSeconds : OpeningSampleIntervalSeconds;
        var times = new List<MediaTime>();
        if (openingEnd <= MediaTime.Zero)
        {
            return (times, intervalSeconds);
        }

        if (frameSeconds > OpeningSampleIntervalSeconds)
        {
            for (long frame = 0; ; frame++)
            {
                MediaTime time = MediaTime.FromFrames(frame, rate);
                if (time >= openingEnd)
                {
                    break;
                }

                times.Add(time);
            }

            return (times, intervalSeconds);
        }

        var seen = new HashSet<MediaTime>();
        for (int index = 0; index <= 101; index++)
        {
            MediaTime nominal = MediaTime.FromSeconds(index * OpeningSampleIntervalSeconds);
            MediaTime time = nominal.RoundToFrame(rate, MidpointRounding.AwayFromZero);
            if (time >= openingEnd)
            {
                break;
            }

            if (time >= MediaTime.Zero && seen.Add(time))
            {
                times.Add(time);
            }
        }

        return (times, intervalSeconds);
    }

    private static (IReadOnlyList<SceneCheckFinding> Findings, SceneCheckOpeningMotion Summary) BuildOpeningMotion(
        IReadOnlyList<MediaTime> openingTimes,
        IReadOnlyList<double> changedRatios,
        double openingLengthSeconds,
        double sampleIntervalSeconds,
        SceneCheckOptions options
    )
    {
        var findings = new List<SceneCheckFinding>();
        var openingRange = new SceneCheckTimeRange(0, Round(openingLengthSeconds));
        if (changedRatios.Count == 0 || openingTimes.Count < 2)
        {
            return (
                findings,
                new SceneCheckOpeningMotion(openingRange, Round(sampleIntervalSeconds), openingTimes.Count, 0, 0, 0)
            );
        }

        double average = changedRatios.Average();
        double peak = double.NegativeInfinity;
        int peakPairIndex = 0;
        for (int index = 0; index < changedRatios.Count; index++)
        {
            if (changedRatios[index] > peak)
            {
                peak = changedRatios[index];
                peakPairIndex = index;
            }
        }

        double peakAtSeconds = openingTimes[peakPairIndex + 1].ToSeconds();
        double roundedAverage = Math.Round(average, 4, MidpointRounding.AwayFromZero);
        double roundedPeak = Math.Round(peak, 4, MidpointRounding.AwayFromZero);
        double threshold =
            double.IsFinite(options.OpeningChangedPixelRatioThreshold)
            && options.OpeningChangedPixelRatioThreshold is >= 0 and <= 1
                ? options.OpeningChangedPixelRatioThreshold
                : 0.01;
        int pixelThreshold = Math.Clamp(options.PixelDeltaThreshold, 1, 3 * byte.MaxValue);

        if (peak <= threshold)
        {
            findings.Add(
                new SceneCheckFinding(
                    SceneCheckCodes.OpeningLowMotion,
                    null,
                    null,
                    null,
                    null,
                    openingRange,
                    $"average changed pixel ratio {FormatRatio(roundedAverage)}, peak {FormatRatio(roundedPeak)}",
                    $"peak changed pixel ratio at or below {FormatRatio(threshold)} with samples every {N(sampleIntervalSeconds)} s and pixel delta threshold {pixelThreshold}"
                )
            );
        }

        var summary = new SceneCheckOpeningMotion(
            openingRange,
            Round(sampleIntervalSeconds),
            openingTimes.Count,
            roundedAverage,
            roundedPeak,
            Round(peakAtSeconds)
        );
        return (findings, summary);
    }
}
