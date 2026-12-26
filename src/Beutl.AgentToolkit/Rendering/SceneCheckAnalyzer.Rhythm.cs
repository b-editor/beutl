using Beutl;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

public sealed partial class SceneCheckAnalyzer
{
    private const double RhythmSectionSeconds = 15;
    private const double RhythmJoinRemainderSeconds = 5;
    private const double RhythmPadSeconds = 0.5;
    private const double RhythmMaxAnalysisSeconds = 600;
    private const double RhythmDuplicateToleranceSeconds = 0.05;

    private async ValueTask<RhythmCheckResult> AnalyzeRhythmAsync(
        Scene scene,
        double windowStart,
        double windowEnd,
        SceneCheckOptions options,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        double toleranceMilliseconds =
            double.IsFinite(options.BeatToleranceMilliseconds) && options.BeatToleranceMilliseconds is > 0 and <= 1000
                ? options.BeatToleranceMilliseconds
                : 50;
        double toleranceSeconds = toleranceMilliseconds / 1000.0;
        var warnings = new List<string>();

        var analyzer = new AudioRhythmAnalyzer(decoders);
        Element? rhythmElement = null;
        string? audioPath = null;
        double sourceAvailableStart;
        double sourceAvailableEnd;
        if (options.RhythmElementId is { } rhythmElementId)
        {
            rhythmElement = scene.Children.FirstOrDefault(element => element.Id.Value == rhythmElementId);
            if (rhythmElement is null)
            {
                return Skipped("rhythm_alignment could not find the source Element; skipped the check.");
            }

            sourceAvailableStart = scene.ToWindowTime(rhythmElement.Range.Start).ToSeconds();
            sourceAvailableEnd = scene.ToWindowTime(rhythmElement.Range.End).ToSeconds();
        }
        else
        {
            audioPath = options.RhythmAudioPath!;
            using AudioRhythmFile file = analyzer.OpenAudioFile(audioPath);
            sourceAvailableStart = 0;
            sourceAvailableEnd = file.DurationSeconds;
        }

        double stretchStart = Math.Max(windowStart, sourceAvailableStart);
        double stretchEnd = Math.Min(windowEnd, sourceAvailableEnd);
        if (stretchEnd < stretchStart)
        {
            stretchEnd = stretchStart;
        }

        double analyzedEnd = Math.Min(stretchEnd, stretchStart + RhythmMaxAnalysisSeconds);
        if (stretchEnd > analyzedEnd + 1e-9)
        {
            warnings.Add(
                $"rhythm_alignment analyzed only the first {N(RhythmMaxAnalysisSeconds)} s of the source stretch; cuts after it were left out."
            );
        }

        List<(double Start, double End)> sectionBounds = [];
        for (double start = stretchStart; start < analyzedEnd - 1e-9; start += RhythmSectionSeconds)
        {
            double end = Math.Min(start + RhythmSectionSeconds, analyzedEnd);
            if (end > start)
            {
                sectionBounds.Add((start, end));
            }
        }

        if (sectionBounds.Count > 1)
        {
            (double lastStart, double lastEnd) = sectionBounds[^1];
            if (lastEnd - lastStart < RhythmJoinRemainderSeconds - 1e-9)
            {
                sectionBounds[^1] = (sectionBounds[^2].Start, lastEnd);
                sectionBounds.RemoveAt(sectionBounds.Count - 2);
            }
        }

        var sections = new List<SceneCheckRhythmSection>();
        var beats = new List<double>();
        var onsets = new List<double>();
        int sampleRate = scene.GetSampleRate();

        // The nearest beat of a cut beside the edge of the stretch can lie outside it. Those beats are matched but
        // not counted, and the extra padding keeps the start of the analyzed audio from adding a false onset there.
        double outerReach = Math.Max(RhythmPadSeconds, toleranceSeconds);
        try
        {
            for (int index = 0; index < sectionBounds.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (double sectionStart, double sectionEnd) = sectionBounds[index];
                bool isFirst = index == 0;
                bool isLast = index == sectionBounds.Count - 1;
                double paddedStart = sectionStart - RhythmPadSeconds - (isFirst ? outerReach : 0);
                double paddedEnd = sectionEnd + RhythmPadSeconds + (isLast ? outerReach : 0);
                double keptStart = sectionStart - (isFirst ? outerReach : RhythmDuplicateToleranceSeconds);
                double keptEnd = sectionEnd + (isLast ? outerReach : RhythmDuplicateToleranceSeconds);
                AudioRhythmAnalysis analysis;
                double offset;
                if (rhythmElement is not null)
                {
                    double analysisStart = Math.Max(paddedStart, sourceAvailableStart);
                    double analysisEnd = Math.Min(paddedEnd, sourceAvailableEnd);
                    if (analysisEnd <= analysisStart)
                    {
                        continue;
                    }

                    TimeRange absoluteRange = TimeRange.FromRange(
                        scene.FromWindowTime(MediaTime.FromSeconds(analysisStart)),
                        scene.FromWindowTime(MediaTime.FromSeconds(analysisEnd))
                    );
                    float[] samples = await ElementAudioSampler
                        .ReadMonoAsync(
                            scene,
                            rhythmElement,
                            absoluteRange,
                            sampleRate,
                            fonts,
                            decoders,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    analysis = analyzer.AnalyzePcm(samples, sampleRate, cancellationToken);
                    offset = analysisStart;
                }
                else
                {
                    double analysisStart = Math.Max(0, paddedStart);
                    double analysisEnd = Math.Min(sourceAvailableEnd, paddedEnd);
                    double analysisDuration = Math.Max(0, analysisEnd - analysisStart);
                    analysis = await analyzer
                        .AnalyzeFileAsync(audioPath!, analysisStart, analysisDuration, null, null, cancellationToken)
                        .ConfigureAwait(false);
                    offset = 0;
                }

                sections.Add(
                    new SceneCheckRhythmSection(
                        Round(sectionStart),
                        Round(sectionEnd),
                        analysis.EstimatedBpm,
                        analysis.Confidence
                    )
                );
                foreach (double beat in analysis.BeatTimesSeconds)
                {
                    double time = beat + offset;
                    if (time >= keptStart && time <= keptEnd)
                    {
                        beats.Add(time);
                    }
                }

                foreach (double onset in analysis.StrongOnsetTimesSeconds)
                {
                    double time = onset + offset;
                    if (time >= keptStart && time <= keptEnd)
                    {
                        onsets.Add(time);
                    }
                }
            }
        }
        catch (InvalidDataException) when (rhythmElement is not null)
        {
            return Skipped("rhythm_alignment could not read the source Element's audio; skipped the check.");
        }

        beats.Sort();
        onsets.Sort();
        beats = MergeNearRhythms(beats);
        onsets = MergeNearRhythms(onsets);
        if (beats.Count == 0 && onsets.Count == 0)
        {
            warnings.Add(
                "rhythm_alignment found no beats or onsets in the source within the checked window; no cuts were compared."
            );
            var emptySummary = new SceneCheckRhythmAlignment(sections, 0, 0, 0, 0);
            return new RhythmCheckResult([], warnings, emptySummary, true);
        }

        Rational rate = scene.GetFrameRate();
        var grouped = new Dictionary<long, List<RhythmMomentCandidate>>();
        void AddMoment(Element element, MediaTime moment, bool transitionStart)
        {
            double seconds = scene.ToWindowTime(moment).ToSeconds();
            if (
                seconds < windowStart - 1e-9
                || seconds >= windowEnd - 1e-9
                || seconds < stretchStart - 1e-9
                || seconds >= analyzedEnd - 1e-9
            )
            {
                return;
            }

            MediaTime delta = moment - scene.Start.Value;
            long frame = delta.ToFrame(rate, MidpointRounding.AwayFromZero);
            if (frame <= 0)
            {
                return;
            }

            if (!grouped.TryGetValue(frame, out List<RhythmMomentCandidate>? candidates))
            {
                candidates = [];
                grouped.Add(frame, candidates);
            }

            candidates.Add(new RhythmMomentCandidate(element, seconds, transitionStart));
        }

        bool HasMoments(Element element) =>
            element.IsEnabled.Value
            && element.IsVisibleInOutput.Value
            && !ignoreIds.Contains(element.Id.Value)
            && HasVisualObject(element);

        foreach (Element element in scene.Children)
        {
            if (!HasMoments(element))
            {
                continue;
            }

            if (ElementTransitions.GetBoundaryAtStart(element) is { } startTransition)
            {
                AddMoment(element, startTransition.Region.Start, true);
            }
            else
            {
                AddMoment(element, element.Start.Value, false);
            }

            // The element after it, when there is one, adds the transition they share.
            if (
                ElementTransitions.GetBoundaryAtEnd(element) is { } endTransition
                && (endTransition.Incoming is not { } incoming || !HasMoments(incoming))
            )
            {
                AddMoment(element, endTransition.Region.Start, true);
            }
        }

        int momentCount = 0;
        int alignedMomentCount = 0;
        var offBeatFindings = new List<SceneCheckFinding>();
        foreach (KeyValuePair<long, List<RhythmMomentCandidate>> group in grouped.OrderBy(pair => pair.Key))
        {
            List<RhythmMomentCandidate> candidates = group.Value;
            RhythmMomentCandidate representative = candidates
                .OrderBy(candidate => candidate.Element.ZIndex.Value)
                .ThenBy(candidate => candidate.MomentSeconds)
                .ThenBy(candidate => candidate.Element.Id.Value.ToString(), StringComparer.Ordinal)
                .First();
            int elementCount = candidates.Select(candidate => candidate.Element.Id.Value).Distinct().Count();
            bool hasCut = candidates.Any(candidate => !candidate.IsTransitionStart);
            bool hasTransition = candidates.Any(candidate => candidate.IsTransitionStart);
            string kind =
                hasCut && hasTransition ? "cut and transition start"
                : hasTransition ? "transition start"
                : "cut";
            string detail = elementCount > 1 ? $"{kind}, {elementCount} elements start there" : kind;

            momentCount++;
            (double? beatTime, double beatDelta) = FindNearestRhythm(beats, representative.MomentSeconds);
            (double? onsetTime, double onsetDelta) = FindNearestRhythm(onsets, representative.MomentSeconds);
            bool aligned =
                (beatTime.HasValue && Math.Abs(beatDelta) <= toleranceSeconds + 1e-9)
                || (onsetTime.HasValue && Math.Abs(onsetDelta) <= toleranceSeconds + 1e-9);
            if (aligned)
            {
                alignedMomentCount++;
                continue;
            }

            double closerDelta =
                beatTime.HasValue && onsetTime.HasValue
                    ? (Math.Abs(beatDelta) <= Math.Abs(onsetDelta) ? beatDelta : onsetDelta)
                : beatTime.HasValue ? beatDelta
                : onsetDelta;
            var measuredParts = new List<string>(2);
            if (beatTime is { } nearestBeat)
            {
                measuredParts.Add(DescribeRhythmDelta(representative.MomentSeconds - nearestBeat, nearestBeat, "beat"));
            }

            if (onsetTime is { } nearestOnset)
            {
                measuredParts.Add(
                    DescribeRhythmDelta(representative.MomentSeconds - nearestOnset, nearestOnset, "onset")
                );
            }

            offBeatFindings.Add(
                new SceneCheckFinding(
                    SceneCheckCodes.CutOffBeat,
                    representative.Element.Id.Value.ToString(),
                    null,
                    null,
                    null,
                    new SceneCheckTimeRange(Round(representative.MomentSeconds), Round(representative.MomentSeconds)),
                    string.Join(", ", measuredParts),
                    $"within {N(toleranceMilliseconds)} ms of a beat or an onset",
                    null,
                    null,
                    false,
                    detail
                )
                {
                    DeltaMilliseconds = Math.Round(closerDelta * 1000.0, 3, MidpointRounding.AwayFromZero),
                }
            );
        }

        AddFindingsWithLimit(offBeatFindings, warnings, SceneCheckCodes.CutOffBeat);
        var summary = new SceneCheckRhythmAlignment(
            sections,
            CountInStretch(beats),
            CountInStretch(onsets),
            momentCount,
            alignedMomentCount
        );
        return new RhythmCheckResult(offBeatFindings, warnings, summary, true);

        int CountInStretch(List<double> times) =>
            times.Count(time =>
                time >= stretchStart - RhythmDuplicateToleranceSeconds
                && time <= analyzedEnd + RhythmDuplicateToleranceSeconds
            );
    }

    // Two sections can place one beat a few milliseconds apart. At their boundary each could then leave it to the
    // other, so both keep it and this makes it one again.
    private static List<double> MergeNearRhythms(List<double> sorted)
    {
        if (sorted.Count <= 1)
        {
            return sorted;
        }

        var merged = new List<double>(sorted.Count) { sorted[0] };
        for (int index = 1; index < sorted.Count; index++)
        {
            if (sorted[index] - merged[^1] > RhythmDuplicateToleranceSeconds)
            {
                merged.Add(sorted[index]);
            }
        }

        return merged;
    }

    private static (double? Time, double DeltaSeconds) FindNearestRhythm(
        IReadOnlyList<double> sortedTimes,
        double momentSeconds
    )
    {
        if (sortedTimes.Count == 0)
        {
            return (null, 0);
        }

        int low = 0;
        int high = sortedTimes.Count - 1;
        int insertion = sortedTimes.Count;
        while (low <= high)
        {
            int middle = low + ((high - low) / 2);
            double value = sortedTimes[middle];
            if (value == momentSeconds)
            {
                return (value, 0);
            }

            if (value < momentSeconds)
            {
                low = middle + 1;
            }
            else
            {
                insertion = middle;
                high = middle - 1;
            }
        }

        double? bestTime = null;
        double bestDelta = 0;
        double bestAbs = double.PositiveInfinity;

        if (insertion < sortedTimes.Count)
        {
            double time = sortedTimes[insertion];
            double delta = momentSeconds - time;
            double abs = Math.Abs(delta);
            if (abs < bestAbs)
            {
                bestAbs = abs;
                bestTime = time;
                bestDelta = delta;
            }
        }

        if (insertion > 0)
        {
            double time = sortedTimes[insertion - 1];
            double delta = momentSeconds - time;
            double abs = Math.Abs(delta);
            if (abs < bestAbs)
            {
                bestTime = time;
                bestDelta = delta;
            }
        }

        return (bestTime, bestDelta);
    }

    private static string DescribeRhythmDelta(double deltaSeconds, double referenceSeconds, string referenceKind)
    {
        double milliseconds = Math.Abs(deltaSeconds * 1000.0);
        string direction = deltaSeconds >= 0 ? "after" : "before";
        return $"{N(milliseconds)} ms {direction} the nearest {referenceKind} ({N(referenceSeconds)} s)";
    }

    private static RhythmCheckResult Skipped(string warning) => new([], [warning], null, false);

    private sealed record RhythmCheckResult(
        IReadOnlyList<SceneCheckFinding> Findings,
        IReadOnlyList<string> Warnings,
        SceneCheckRhythmAlignment? Summary,
        bool Ran
    );

    private sealed record RhythmMomentCandidate(Element Element, double MomentSeconds, bool IsTransitionStart);
}
