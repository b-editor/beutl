using Beutl.Media;

namespace Beutl.Editor.Services;

// One frame sample: its scene time and how different it looks from the previous sample.
internal readonly record struct CutFrameScore(MediaTime Time, double Score)
{
    internal long SourceFrame { get; init; }
}

internal static class CutDetector
{
    internal static IReadOnlyList<CutFrameScore> DetectScored(
        IReadOnlyList<CutFrameScore> frames,
        TimeRange clipRange,
        Rational frameRate,
        double threshold,
        MediaTime minimumInterval
    )
    {
        if (frames.Count == 0 || !double.IsFinite(threshold) || minimumInterval <= MediaTime.Zero)
            return [];

        // A split needs a frame on each side. Drop scores outside that range before suppression:
        // a strong change in trimmed-out media must not hide a valid cut inside the clip.
        MediaTime frameDuration = MediaTime.FromFrames(1, frameRate);
        MediaTime first = clipRange.Start + frameDuration;
        MediaTime last = clipRange.End - frameDuration;

        // Strongest first: a weak neighbour inside the minimum interval is the same visual change,
        // not a second cut. This also lets a low threshold produce one cut per shot change.
        // Accepted times stay sorted: only the nearest on each side can be too close, and an equal one is.
        var accepted = new List<CutFrameScore>();
        foreach (
            CutFrameScore frame in frames
                .Where(frame => frame.Time >= first && frame.Time <= last && frame.Score >= threshold)
                .OrderByDescending(frame => frame.Score)
        )
        {
            int index = accepted.BinarySearch(frame, TimeComparer.Instance);
            if (index >= 0)
                continue;
            index = ~index;
            if (
                (index < accepted.Count && TooClose(accepted[index].Time, frame.Time))
                || (index > 0 && TooClose(accepted[index - 1].Time, frame.Time))
            )
            {
                continue;
            }

            accepted.Insert(index, frame);
        }

        bool TooClose(MediaTime left, MediaTime right)
        {
            MediaTime delta = left - right;
            return Math.Abs((decimal)delta.Flicks) < minimumInterval.Flicks;
        }

        // Rounding inward would move the cut off the frame the decoder reported, so candidates
        // that cannot be split after rounding are dropped instead.
        var result = new List<CutFrameScore>(accepted.Count);
        var added = new HashSet<MediaTime>(accepted.Count);
        foreach (CutFrameScore frame in accepted)
        {
            MediaTime time = frame.Time.RoundToFrame(frameRate, MidpointRounding.AwayFromZero);
            if (time < first || time > last || !added.Add(time))
                continue;
            result.Add(frame with { Time = time });
        }

        result.Sort((left, right) => left.Time.CompareTo(right.Time));
        return result;
    }

    internal static IReadOnlyList<MediaTime> Detect(
        IReadOnlyList<CutFrameScore> frames,
        TimeRange clipRange,
        Rational frameRate,
        double threshold,
        MediaTime minimumInterval
    ) => DetectScored(frames, clipRange, frameRate, threshold, minimumInterval).Select(frame => frame.Time).ToArray();

    private sealed class TimeComparer : IComparer<CutFrameScore>
    {
        public static readonly TimeComparer Instance = new();

        public int Compare(CutFrameScore left, CutFrameScore right) => left.Time.CompareTo(right.Time);
    }
}
