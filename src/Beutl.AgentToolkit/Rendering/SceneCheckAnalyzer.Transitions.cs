using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

// flat_frames and content_dips look for frames that are half built for a moment: a wipe at full cover, a seam
// where the old content has left before the new arrives, or a card that waits empty at a scene start. Both compare
// how much of each frame holds drawn detail. A state held longer than TransitionMaxSeconds counts as a deliberate
// design, such as a one-colour title card, and is not reported.
public sealed partial class SceneCheckAnalyzer
{
    // Sum of the absolute sRGB channel deltas between neighbouring pixels above which a pixel is an edge.
    private const int DetailEdgeDeltaThreshold = 48;

    // Detail is counted in square tiles, about this many across the frame's shorter side. A tile holds detail when
    // at least this share of its pixels are edges.
    private const int DetailTilesAcrossShortSide = 30;
    private const double DetailTileEdgeRatio = 0.02;

    // A frame is flat when at most this share of its tiles hold detail.
    private const double FlatDetailRatio = 0.02;

    // A content dip holds at most this share of the detail found within the window before it and after it, and the
    // frames around it need this much detail, so that sparse designs do not dip on a stray edge.
    private const double ContentDipRatio = 0.5;
    private const double ContentDipMinReferenceRatio = 0.05;

    // Shorter dips read as part of a cut or a dissolve.
    private const double ContentDipMinSeconds = 0.2;

    // Two samples further apart than one frame are probed frame by frame when this share of the pixels changed
    // between them, or when only one of them is flat or dips. Probes are bounded per gap and per call.
    private const double TransitionProbeChangeRatio = 0.25;
    private const int MaxTransitionProbesPerGap = 8;
    private const int MaxTransitionProbeFrames = 160;

    private const string FlatFrameHint =
        "One flat colour or smooth gradient fills the frame between detailed frames, as at the full cover of a wipe or in a flash; look at these frames and shorten the cover or let the next shot show through it.";

    private const string ContentDipHint =
        "These frames show much less than the frames around them, as when the old content has left before the new arrives or a card or screen waits empty at a scene start; look at them and overlap the exit with the entrance or bring the content in sooner.";

    // Reuses the detail the main sweep measured, renders the frames the probe plan picks, and reports both checks
    // on the merged samples.
    private async ValueTask AddTransitionFindingsAsync(
        Scene scene,
        IReadOnlyList<MediaTime> sampleTimes,
        SweepResult sweep,
        SceneCheckOptions options,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        bool wantsFlatFrames,
        bool wantsContentDips,
        bool wantsBlankFrames,
        double transitionMaxSeconds,
        List<SceneCheckFinding> findings,
        List<string> warnings,
        CancellationToken cancellationToken
    )
    {
        List<DetailSample> samples = ToDetailSamples(sampleTimes, sweep.DetailRatios, sweep.Coverage, probe: false);
        TransitionProbePlan plan = CreateTransitionProbePlan(
            scene,
            samples,
            sweep.ChangedRatios,
            transitionMaxSeconds,
            cancellationToken
        );
        if (plan.Times.Count > 0)
        {
            SweepResult probeSweep = await SweepAsync(
                    scene,
                    plan.Times,
                    options,
                    fonts,
                    ignoreIds,
                    false,
                    true,
                    false,
                    true,
                    cancellationToken
                )
                .ConfigureAwait(false);
            warnings.AddRange(probeSweep.Warnings);
            samples = MergeDetailSamples(
                samples,
                ToDetailSamples(plan.Times, probeSweep.DetailRatios, probeSweep.Coverage, probe: true)
            );
        }

        if (plan.ProbedGaps < plan.GapCount)
        {
            warnings.Add(
                $"flat_frames and content_dips render at most {MaxTransitionProbeFrames} frames between samples and probed {plan.ProbedGaps} of {plan.GapCount} transitions; the others are measured on the sample grid only."
            );
        }

        double frameSeconds = MediaTime.FromFrames(1, scene.GetFrameRate()).ToSeconds();
        if (wantsFlatFrames)
        {
            AddFlatFrameFindings(findings, samples, frameSeconds, transitionMaxSeconds, wantsBlankFrames);
        }
        if (wantsContentDips)
            AddContentDipFindings(findings, samples, frameSeconds, transitionMaxSeconds);
    }

    // The share of the frame's tiles that hold drawn detail, from the edges between neighbouring pixels in sRGB.
    private static double MeasureDetailRatio(Bitmap bitmap)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        if (width <= 0 || height <= 0)
            return 0;

        StillRenderer.LumaPixelReader reader = StillRenderer.GetLumaPixelReader(bitmap);
        int tileSize = Math.Max(4, (int)Math.Round(Math.Min(width, height) / (double)DetailTilesAcrossShortSide));
        int tilesX = (width + tileSize - 1) / tileSize;
        int tilesY = (height + tileSize - 1) / tileSize;
        var edgeCounts = new int[tilesX * tilesY];
        var upper = new int[width];
        var lower = new int[width];
        ReadRow(0, upper);

        for (int y = 0; y < height; y++)
        {
            bool hasLower = y + 1 < height;
            if (hasLower)
                ReadRow(y + 1, lower);

            int tileRowOffset = y / tileSize * tilesX;
            for (int x = 0; x < width; x++)
            {
                int pixel = upper[x];
                bool edge =
                    (x + 1 < width && ColorDelta(pixel, upper[x + 1]) > DetailEdgeDeltaThreshold)
                    || (hasLower && ColorDelta(pixel, lower[x]) > DetailEdgeDeltaThreshold);
                if (edge)
                    edgeCounts[tileRowOffset + (x / tileSize)]++;
            }

            (upper, lower) = (lower, upper);
        }

        int detailedTiles = 0;
        for (int tileY = 0; tileY < tilesY; tileY++)
        {
            int tileHeight = Math.Min(tileSize, height - (tileY * tileSize));
            for (int tileX = 0; tileX < tilesX; tileX++)
            {
                int tileWidth = Math.Min(tileSize, width - (tileX * tileSize));
                int needed = Math.Max(1, (int)Math.Ceiling(tileWidth * tileHeight * DetailTileEdgeRatio));
                if (edgeCounts[(tileY * tilesX) + tileX] >= needed)
                    detailedTiles++;
            }
        }

        return detailedTiles / (double)(tilesX * tilesY);

        void ReadRow(int rowIndex, int[] row)
        {
            Span<byte> data = bitmap.GetRow(rowIndex);
            for (int x = 0; x < width; x++)
            {
                reader.Read(data, x * bitmap.BytesPerPixel, out byte r, out byte g, out byte b);
                row[x] = (r << 16) | (g << 8) | b;
            }
        }

        static int ColorDelta(int first, int second) =>
            Math.Abs(((first >> 16) & 0xFF) - ((second >> 16) & 0xFF))
            + Math.Abs(((first >> 8) & 0xFF) - ((second >> 8) & 0xFF))
            + Math.Abs((first & 0xFF) - (second & 0xFF));
    }

    private static List<DetailSample> ToDetailSamples(
        IReadOnlyList<MediaTime> times,
        IReadOnlyList<double> detailRatios,
        IReadOnlyList<FrameCoverage> coverage,
        bool probe
    )
    {
        var samples = new List<DetailSample>(times.Count);
        for (int index = 0; index < times.Count && index < detailRatios.Count; index++)
        {
            bool blank = index < coverage.Count && coverage[index].ForegroundPixels == 0;
            samples.Add(new DetailSample(times[index], detailRatios[index], blank, probe));
        }

        return samples;
    }

    // Frames to render between the main samples: around samples that are flat or dip, to find where the state starts
    // and ends, then across the largest changes, where a short wipe or gap can hide between two samples.
    private static TransitionProbePlan CreateTransitionProbePlan(
        Scene scene,
        IReadOnlyList<DetailSample> samples,
        IReadOnlyList<double> changedRatios,
        double windowSeconds,
        CancellationToken cancellationToken
    )
    {
        int count = samples.Count;
        bool[] candidates = [.. samples.Select(IsFlat)];
        foreach (ContentDipRun run in FindContentDipRuns(samples, windowSeconds))
        {
            for (int index = run.Start; index <= run.End; index++)
                candidates[index] = true;
        }

        var gaps = new List<int>();
        var queued = new HashSet<int>();
        for (int index = 0; index + 1 < count; index++)
        {
            if (candidates[index] != candidates[index + 1] && queued.Add(index))
                gaps.Add(index);
        }

        int pairCount = Math.Min(changedRatios.Count, count - 1);
        foreach (
            int index in Enumerable
                .Range(0, Math.Max(0, pairCount))
                .Where(index => changedRatios[index] >= TransitionProbeChangeRatio)
                .OrderByDescending(index => changedRatios[index])
                .ThenBy(index => index)
        )
        {
            if (queued.Add(index))
                gaps.Add(index);
        }

        Rational rate = scene.GetFrameRate();
        var times = new List<MediaTime>();
        int probedGaps = 0;
        foreach (int gap in gaps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<MediaTime>? chosen = PickFramesBetween(
                samples[gap].Time,
                samples[gap + 1].Time,
                rate,
                MaxTransitionProbesPerGap,
                MaxTransitionProbeFrames - times.Count
            );
            if (chosen is null)
                break;

            times.AddRange(chosen);
            probedGaps++;
        }

        MediaTime[] ordered = [.. times.Distinct().OrderBy(time => time)];
        return new TransitionProbePlan(ordered, probedGaps, gaps.Count);
    }

    // At most maximum frames strictly between start and end, evenly spread and including the first and the last,
    // picked by frame number so that a long gap costs no more than a short one. Null when they would not fit in
    // budget, the probes left for the call.
    internal static List<MediaTime>? PickFramesBetween(
        MediaTime start,
        MediaTime end,
        Rational rate,
        int maximum,
        int budget
    )
    {
        long first = start.ToFrame(rate, MidpointRounding.ToNegativeInfinity) + 1;
        long last = end.ToFrame(rate, MidpointRounding.ToPositiveInfinity) - 1;
        long available = last - first + 1;
        if (available <= 0 || maximum <= 0)
            return [];

        int count = (int)Math.Min(available, maximum);
        if (count > budget)
            return null;

        var chosen = new List<MediaTime>(count);
        for (int index = 0; index < count; index++)
        {
            long frame = count == 1 ? first : first + (long)Math.Round(index * (available - 1) / (double)(count - 1));
            MediaTime time = MediaTime.FromFrames(frame, rate);
            if (time > start && time < end && (chosen.Count == 0 || chosen[^1] != time))
                chosen.Add(time);
        }

        return chosen;
    }

    private static List<DetailSample> MergeDetailSamples(
        IReadOnlyList<DetailSample> first,
        IReadOnlyList<DetailSample> second
    ) => [.. first.Concat(second).DistinctBy(sample => sample.Time).OrderBy(sample => sample.Time)];

    private static bool IsFlat(DetailSample sample) => sample.DetailRatio <= FlatDetailRatio;

    // Runs of samples that dip, each grown over the neighbours that are as low as its threshold, so that a run
    // measures the whole low state: the middle of a minimal card held a little longer than the window also sees
    // richer frames on both sides, and only the grown run shows that the card is held. A run that reaches the start
    // or the end of the checked window is not between richer frames and is left out.
    private static List<ContentDipRun> FindContentDipRuns(IReadOnlyList<DetailSample> samples, double windowSeconds)
    {
        bool[] dips = FindContentDips(samples, windowSeconds, out double[] references);
        int count = samples.Count;
        var runs = new List<ContentDipRun>();
        for (int index = 0; index < count; )
        {
            if (!dips[index])
            {
                index++;
                continue;
            }

            int start = index;
            while (index + 1 < count && dips[index + 1])
                index++;
            int end = index;
            index++;

            int lowest = start;
            for (int sample = start + 1; sample <= end; sample++)
            {
                if (samples[sample].DetailRatio < samples[lowest].DetailRatio)
                    lowest = sample;
            }

            double threshold = ContentDipRatio * references[lowest];
            while (start > 0 && samples[start - 1].DetailRatio <= threshold)
                start--;
            while (end < count - 1 && samples[end + 1].DetailRatio <= threshold)
                end++;

            if (runs.Count > 0 && start <= runs[^1].End + 1)
            {
                ContentDipRun previous = runs[^1];
                bool lower = samples[lowest].DetailRatio < samples[previous.Lowest].DetailRatio;
                runs[^1] = new ContentDipRun(
                    previous.Start,
                    Math.Max(previous.End, end),
                    lower ? lowest : previous.Lowest,
                    lower ? references[lowest] : previous.Reference
                );
            }
            else
            {
                runs.Add(new ContentDipRun(start, end, lowest, references[lowest]));
            }

            index = Math.Max(index, end + 1);
        }

        runs.RemoveAll(run => run.Start == 0 || run.End == count - 1);
        return runs;
    }

    // A sample dips when it holds at most ContentDipRatio of the detail of both the richest sample within the window
    // before it and the richest within the window after it. A sample without frames on both sides never dips, so
    // the opening and the ending of the checked window are left to opening_motion and blank_frames.
    private static bool[] FindContentDips(
        IReadOnlyList<DetailSample> samples,
        double windowSeconds,
        out double[] references
    )
    {
        int count = samples.Count;
        var dips = new bool[count];
        references = new double[count];
        for (int index = 0; index < count; index++)
        {
            double time = samples[index].Seconds;
            double before = -1;
            for (int other = index - 1; other >= 0 && time - samples[other].Seconds <= windowSeconds + Epsilon; other--)
            {
                before = Math.Max(before, samples[other].DetailRatio);
            }

            double after = -1;
            for (
                int other = index + 1;
                other < count && samples[other].Seconds - time <= windowSeconds + Epsilon;
                other++
            )
            {
                after = Math.Max(after, samples[other].DetailRatio);
            }

            if (before < 0 || after < 0)
                continue;

            double reference = Math.Min(before, after);
            references[index] = reference;
            dips[index] =
                reference >= ContentDipMinReferenceRatio && samples[index].DetailRatio <= ContentDipRatio * reference;
        }

        return dips;
    }

    private static void AddFlatFrameFindings(
        List<SceneCheckFinding> findings,
        IReadOnlyList<DetailSample> samples,
        double frameSeconds,
        double maxSeconds,
        bool blankFramesReported
    )
    {
        int count = samples.Count;
        for (int index = 0; index < count; )
        {
            if (!IsFlat(samples[index]))
            {
                index++;
                continue;
            }

            int start = index;
            while (index + 1 < count && IsFlat(samples[index + 1]))
                index++;
            int end = index;
            index++;

            // Only a flat run between detailed frames is transitional: at the window's edge it may open or close the
            // video. A run of blank samples is blank_span's when blank_frames runs and the run holds a sample of the
            // regular grid, the only samples blank_frames sees; any other blank run is reported here.
            if (start == 0 || end == count - 1)
                continue;
            if (
                blankFramesReported
                && Enumerable.Range(start, end - start + 1).All(sample => samples[sample].Blank)
                && Enumerable.Range(start, end - start + 1).Any(sample => !samples[sample].Probe)
            )
            {
                continue;
            }

            double duration = samples[end].Seconds - samples[start].Seconds + frameSeconds;
            if (duration > maxSeconds + Epsilon)
                continue;

            double peakDetail = Enumerable.Range(start, end - start + 1).Max(sample => samples[sample].DetailRatio);
            findings.Add(
                new SceneCheckFinding(
                    SceneCheckCodes.FlatFrame,
                    null,
                    null,
                    null,
                    null,
                    new SceneCheckTimeRange(Round(samples[start].Seconds), Round(samples[end].Seconds)),
                    $"edges in at most {FormatPercent(peakDetail)} of the frame's tiles for about {N(duration)} s between detailed frames",
                    $"flat when edges show in at most {FormatPercent(FlatDetailRatio)} of the frame's tiles; reported for a run of at most {N(maxSeconds)} s between detailed frames",
                    null,
                    end - start + 1,
                    start == end,
                    FlatFrameHint
                )
            );
        }
    }

    private static void AddContentDipFindings(
        List<SceneCheckFinding> findings,
        IReadOnlyList<DetailSample> samples,
        double frameSeconds,
        double maxSeconds
    )
    {
        foreach (ContentDipRun run in FindContentDipRuns(samples, maxSeconds))
        {
            double duration = samples[run.End].Seconds - samples[run.Start].Seconds + frameSeconds;
            if (duration < ContentDipMinSeconds - Epsilon || duration > maxSeconds + Epsilon)
                continue;

            findings.Add(
                new SceneCheckFinding(
                    SceneCheckCodes.ContentDip,
                    null,
                    null,
                    null,
                    null,
                    new SceneCheckTimeRange(Round(samples[run.Start].Seconds), Round(samples[run.End].Seconds)),
                    $"edges in {FormatPercent(samples[run.Lowest].DetailRatio)} of the frame's tiles at the lowest against {FormatPercent(run.Reference)} within {N(maxSeconds)} s before and after, for about {N(duration)} s",
                    $"a dip holds at most {FormatPercent(ContentDipRatio)} of the detail within {N(maxSeconds)} s before and after it; reported for a run of {N(ContentDipMinSeconds)} to {N(maxSeconds)} s",
                    null,
                    run.End - run.Start + 1,
                    run.Start == run.End,
                    ContentDipHint
                )
            );
        }
    }

    // Probe marks a frame rendered between the regular samples, which blank_frames does not see.
    private readonly record struct DetailSample(MediaTime Time, double DetailRatio, bool Blank, bool Probe)
    {
        public double Seconds => Time.ToSeconds();
    }

    private sealed record TransitionProbePlan(IReadOnlyList<MediaTime> Times, int ProbedGaps, int GapCount);

    private readonly record struct ContentDipRun(int Start, int End, int Lowest, double Reference);
}
