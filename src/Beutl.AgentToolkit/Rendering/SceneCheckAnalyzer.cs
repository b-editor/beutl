using System.Globalization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Threading;

namespace Beutl.AgentToolkit.Rendering;

// Sweeps a scene for objective layout, timing, and audio measurements. Findings are questions for the agent to
// judge, not rules: no score and no pass/fail verdict is produced.
public sealed partial class SceneCheckAnalyzer(DecoderRegistry decoders)
{
    private const double FrameTolerancePixels = 0.5;
    private const double OverlapTolerancePixels = 1.0;
    private const double Epsilon = 0.001;
    private const int MaxGapSamples = 32;
    private const int MaxOverlapPairChecks = 200_000;
    private const int MaxOverlapRuns = 256;

    private const string UnmeasuredReason = "The text bounds could not be measured at any rendered sample.";
    private const string SceneDrawableReason =
        "Text inside a referenced SceneDrawable is not inspected for bounds or reading time.";
    private const string FrameSizedReason =
        "An effect on the text, such as TransformEffect with ApplyToTarget or DelayAnimationEffect, has no bounds until it draws, so the text measures as large as the whole frame; text_bounds and text_overlap skip the samples where it does.";

    private static readonly string[] s_renderChecks =
    [
        SceneCheckCategories.TextBounds,
        SceneCheckCategories.TextOverlap,
        SceneCheckCategories.BlankFrames,
        SceneCheckCategories.FlatFrames,
        SceneCheckCategories.ContentDips,
        SceneCheckCategories.Flashes,
        SceneCheckCategories.StaticStretches,
        SceneCheckCategories.OpeningMotion,
    ];

    public async ValueTask<CheckSceneResponse> AnalyzeAsync(
        Scene scene,
        SceneCheckOptions options,
        FontManager fonts,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(fonts);

        PixelSize frameSize = scene.FrameSize.Value;
        IReadOnlyList<string> checks = ResolveChecks(options);
        var enabledChecks = new HashSet<string>(checks, StringComparer.Ordinal);
        IReadOnlySet<Guid> ignoreIds = options.IgnoreIds ?? new HashSet<Guid>();

        double sampleInterval =
            double.IsFinite(options.SampleIntervalSeconds) && options.SampleIntervalSeconds > 0
                ? options.SampleIntervalSeconds
                : 0.25;
        double sceneDuration = Math.Max(0, scene.Duration.Value.ToSeconds());
        double windowStart = double.IsFinite(options.StartSeconds) ? Math.Max(0, options.StartSeconds) : 0;
        double windowEnd =
            options.DurationSeconds is { } requestedDuration
            && double.IsFinite(requestedDuration)
            && requestedDuration > 0
                ? Math.Min(sceneDuration, windowStart + requestedDuration)
                : sceneDuration;
        if (windowEnd < windowStart)
            windowEnd = windowStart;

        double titleSafeScale =
            double.IsFinite(options.TitleSafeScale) && options.TitleSafeScale > 0
                ? Math.Min(options.TitleSafeScale, 1.0)
                : 0.9;
        double safeWidth = frameSize.Width * titleSafeScale;
        double safeHeight = frameSize.Height * titleSafeScale;
        double safeLeft = (frameSize.Width - safeWidth) / 2;
        double safeTop = (frameSize.Height - safeHeight) / 2;
        var titleSafeBounds = new ObjectBoundsRect(
            Round(safeLeft),
            Round(safeTop),
            Round(safeLeft + safeWidth),
            Round(safeTop + safeHeight),
            Round(safeWidth),
            Round(safeHeight)
        );

        if (scene.Duration.Value <= MediaTime.Zero)
        {
            return new CheckSceneResponse(
                SchemaVersion.Current,
                scene.Id.Value.ToString(),
                frameSize.Width,
                frameSize.Height,
                titleSafeBounds,
                new SceneCheckTimeRange(Round(windowStart), Round(windowStart)),
                Round(sampleInterval),
                0,
                checks,
                [],
                [],
                ["Scene has zero duration."]
            );
        }

        int maxSamples = Math.Max(1, options.MaxSamples);
        bool includeGapSamples = enabledChecks.Contains(SceneCheckCategories.BlankFrames);
        SamplePlan samplePlan = CreateSamplePlan(
            scene,
            windowStart,
            windowEnd,
            sampleInterval,
            maxSamples,
            includeGapSamples,
            scene.Duration.Value
        );

        var findings = new List<SceneCheckFinding>();
        var unmeasured = new List<SceneCheckUnmeasuredObject>();
        var warnings = new List<string>();
        var completedChecks = new List<string>(checks);
        SceneCheckMotionEasings? motionEasings = null;
        SceneCheckOpeningMotion? openingMotion = null;
        SceneCheckRhythmAlignment? rhythmAlignment = null;

        bool wantsTextBounds = enabledChecks.Contains(SceneCheckCategories.TextBounds);
        bool wantsTextOverlap = enabledChecks.Contains(SceneCheckCategories.TextOverlap);
        bool wantsBlankFrames = enabledChecks.Contains(SceneCheckCategories.BlankFrames);
        bool wantsStaticStretches = enabledChecks.Contains(SceneCheckCategories.StaticStretches);
        bool wantsFlatFrames = enabledChecks.Contains(SceneCheckCategories.FlatFrames);
        bool wantsContentDips = enabledChecks.Contains(SceneCheckCategories.ContentDips);
        bool wantsTransitions = wantsFlatFrames || wantsContentDips;
        bool wantsFlashes = enabledChecks.Contains(SceneCheckCategories.Flashes) && windowEnd > windowStart;
        double transitionMaxSeconds =
            double.IsFinite(options.TransitionMaxSeconds) && options.TransitionMaxSeconds > 0
                ? options.TransitionMaxSeconds
                : 1.0;
        bool wantsOpening = enabledChecks.Contains(SceneCheckCategories.OpeningMotion);
        if (wantsOpening && windowStart != 0)
        {
            wantsOpening = false;
            completedChecks.Remove(SceneCheckCategories.OpeningMotion);
            warnings.Add(
                $"opening_motion measures the scene's opening and runs only when the checked window starts at 0; skipped for the window starting at {N(windowStart)} s."
            );
        }

        bool wantsRhythm = enabledChecks.Contains(SceneCheckCategories.RhythmAlignment);

        double openingSeconds =
            double.IsFinite(options.OpeningSeconds) && options.OpeningSeconds is > 0 and <= 10
                ? options.OpeningSeconds
                : 2.0;
        double openingLength = Math.Min(openingSeconds, windowEnd);
        (List<MediaTime> openingTimes, double openingInterval) = wantsOpening
            ? CreateOpeningSamplePlan(scene, openingLength)
            : ([], 0);
        if (wantsOpening && openingTimes.Count < 2)
        {
            wantsOpening = false;
            completedChecks.Remove(SceneCheckCategories.OpeningMotion);
            warnings.Add(
                $"opening_motion needs at least two frame samples in the opening; {openingTimes.Count} sample(s) were available."
            );
        }

        bool needsMainSweep =
            (wantsTextBounds || wantsTextOverlap || wantsBlankFrames || wantsStaticStretches || wantsTransitions)
            && samplePlan.Times.Count > 0;
        bool needsOpeningSweep = wantsOpening && openingTimes.Count >= 2;
        int renderedSampleCount = 0;

        var visibleTexts = new HashSet<TextKey>();
        var measurements = new List<IReadOnlyList<MeasuredText>>();
        var coverage = new List<FrameCoverage>();
        var changedRatios = new List<double>();

        if (needsMainSweep || needsOpeningSweep || wantsFlashes)
        {
            bool gpuOnlyContent = StillRenderer.ContainsGpuOnlyContent(scene, null);
            if (
                gpuOnlyContent
                && !await StillRenderer.Has3DGraphicsContextAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                string[] skippedChecks = [.. completedChecks.Where(s_renderChecks.Contains)];
                completedChecks.RemoveAll(s_renderChecks.Contains);
                string gpuWarning =
                    $"The scene contains 3D content, but no GPU context with 3D rendering support is available; skipped render checks: {string.Join(", ", skippedChecks)}.";
                warnings.Add(gpuWarning);
                if (wantsTextBounds || wantsTextOverlap)
                {
                    CollectVisibleTexts(scene, windowStart, windowEnd, fonts, ignoreIds, visibleTexts, unmeasured);
                    foreach (TextKey text in visibleTexts)
                    {
                        unmeasured.Add(
                            new SceneCheckUnmeasuredObject(text.ElementId, text.ObjectId, nameof(TextBlock), gpuWarning)
                        );
                    }
                }
            }
            else
            {
                if (needsMainSweep)
                {
                    renderedSampleCount = samplePlan.Times.Count;
                    SweepResult sweep = await SweepAsync(
                            scene,
                            samplePlan.Times,
                            options,
                            fonts,
                            ignoreIds,
                            wantsTextBounds || wantsTextOverlap,
                            wantsBlankFrames || wantsStaticStretches || wantsTransitions,
                            wantsStaticStretches || wantsTransitions,
                            wantsTransitions,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    measurements = sweep.Measurements;
                    coverage = sweep.Coverage;
                    changedRatios = sweep.ChangedRatios;
                    warnings.AddRange(sweep.Warnings);
                    unmeasured.AddRange(sweep.Unmeasured);
                    visibleTexts.UnionWith(sweep.VisibleTexts);

                    if (wantsTextBounds)
                    {
                        AddTextBoundsFindings(
                            findings,
                            measurements,
                            samplePlan.Times,
                            frameSize,
                            safeLeft,
                            safeTop,
                            safeWidth,
                            safeHeight
                        );
                    }

                    if (wantsTextOverlap)
                    {
                        AddTextOverlapFindings(findings, warnings, measurements, samplePlan.Times, frameSize);
                    }

                    if (wantsTransitions)
                    {
                        await AddTransitionFindingsAsync(
                                scene,
                                samplePlan.Times,
                                sweep,
                                options,
                                fonts,
                                ignoreIds,
                                wantsFlatFrames,
                                wantsContentDips,
                                wantsBlankFrames,
                                transitionMaxSeconds,
                                findings,
                                warnings,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }

                    if (wantsTextBounds || wantsTextOverlap)
                    {
                        var measuredKeys = measurements.SelectMany(items => items).Select(item => item.Key).ToHashSet();
                        foreach (TextKey text in visibleTexts)
                        {
                            if (!measuredKeys.Contains(text))
                            {
                                unmeasured.Add(
                                    new SceneCheckUnmeasuredObject(
                                        text.ElementId,
                                        text.ObjectId,
                                        nameof(TextBlock),
                                        UnmeasuredReason
                                    )
                                );
                            }
                        }
                    }
                }

                if (needsOpeningSweep)
                {
                    SweepResult openingSweep = await SweepAsync(
                            scene,
                            openingTimes,
                            options,
                            fonts,
                            ignoreIds,
                            false,
                            false,
                            true,
                            false,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    warnings.AddRange(openingSweep.Warnings);
                    (IReadOnlyList<SceneCheckFinding> openingFindings, SceneCheckOpeningMotion openingSummary) =
                        BuildOpeningMotion(
                            openingTimes,
                            openingSweep.ChangedRatios,
                            openingLength,
                            openingInterval,
                            options
                        );
                    findings.AddRange(openingFindings);
                    openingMotion = openingSummary;
                }

                if (wantsFlashes)
                {
                    await AddFlashFindingsAsync(
                            scene,
                            windowStart,
                            windowEnd,
                            options,
                            fonts,
                            findings,
                            warnings,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
            }
        }

        if (enabledChecks.Contains(SceneCheckCategories.ReadingTime))
        {
            AddReadingTimeFindings(
                findings,
                unmeasured,
                scene,
                windowStart,
                windowEnd,
                sceneDuration,
                fonts,
                ignoreIds
            );
        }

        if (wantsBlankFrames)
        {
            AddBlankFrameFindings(findings, coverage, samplePlan.Times, windowStart);
        }

        if (wantsStaticStretches)
        {
            AddStaticStretchFindings(
                findings,
                coverage,
                changedRatios,
                samplePlan.Times,
                options.StaticStretchMinSeconds,
                options.StaticChangedPixelRatioThreshold
            );
        }

        if (enabledChecks.Contains(SceneCheckCategories.MotionEasings))
        {
            (
                IReadOnlyList<SceneCheckFinding> motionFindings,
                IReadOnlyList<string> motionWarnings,
                SceneCheckMotionEasings motionSummary
            ) = AnalyzeMotionEasings(scene, windowStart, windowEnd, options, ignoreIds, cancellationToken);
            findings.AddRange(motionFindings);
            warnings.AddRange(motionWarnings);
            motionEasings = motionSummary;
        }

        if (wantsRhythm)
        {
            RhythmCheckResult rhythmResult = await AnalyzeRhythmAsync(
                    scene,
                    windowStart,
                    windowEnd,
                    options,
                    fonts,
                    ignoreIds,
                    cancellationToken
                )
                .ConfigureAwait(false);
            warnings.AddRange(rhythmResult.Warnings);
            if (rhythmResult.Ran)
            {
                findings.AddRange(rhythmResult.Findings);
                rhythmAlignment = rhythmResult.Summary;
            }
            else
            {
                completedChecks.Remove(SceneCheckCategories.RhythmAlignment);
            }
        }

        if (enabledChecks.Contains(SceneCheckCategories.Audio))
        {
            (IReadOnlyList<SceneCheckFinding> audioFindings, IReadOnlyList<string> audioWarnings) =
                await AnalyzeAudioAsync(scene, windowStart, windowEnd, options, fonts, ignoreIds, cancellationToken)
                    .ConfigureAwait(false);
            findings.AddRange(audioFindings);
            warnings.AddRange(audioWarnings);
        }

        SceneCheckFinding[] orderedFindings =
        [
            .. findings
                .OrderBy(item => item.TimeRange.StartSeconds)
                .ThenBy(item => item.Code, StringComparer.Ordinal)
                .ThenBy(item => item.ElementId, StringComparer.Ordinal),
        ];
        SceneCheckUnmeasuredObject[] orderedUnmeasured =
        [
            .. unmeasured
                .DistinctBy(item => (item.ElementId, item.ObjectId))
                .OrderBy(item => item.ElementId, StringComparer.Ordinal)
                .ThenBy(item => item.ObjectId, StringComparer.Ordinal),
        ];
        string[] orderedWarnings = [.. warnings.Distinct(StringComparer.Ordinal)];

        return new CheckSceneResponse(
            SchemaVersion.Current,
            scene.Id.Value.ToString(),
            frameSize.Width,
            frameSize.Height,
            titleSafeBounds,
            new SceneCheckTimeRange(Round(windowStart), Round(windowEnd)),
            Round(samplePlan.EffectiveInterval),
            renderedSampleCount,
            completedChecks,
            orderedFindings,
            orderedUnmeasured,
            orderedWarnings
        )
        {
            MotionEasings = motionEasings,
            OpeningMotion = openingMotion,
            RhythmAlignment = rhythmAlignment,
        };
    }

    private static IReadOnlyList<string> ResolveChecks(SceneCheckOptions options)
    {
        bool hasRhythmSource = options.RhythmElementId.HasValue || !string.IsNullOrWhiteSpace(options.RhythmAudioPath);
        IReadOnlyList<string> available = hasRhythmSource
            ? SceneCheckCategories.All
            : [.. SceneCheckCategories.All.Where(check => check != SceneCheckCategories.RhythmAlignment)];
        if (options.Checks is not { Count: > 0 })
        {
            return available;
        }

        var requested = new HashSet<string>(options.Checks, StringComparer.Ordinal);
        return [.. available.Where(requested.Contains)];
    }

    private static SamplePlan CreateSamplePlan(
        Scene scene,
        double windowStart,
        double windowEnd,
        double sampleIntervalSeconds,
        int maxSamples,
        bool includeGapSamples,
        MediaTime sceneDuration
    )
    {
        double windowDuration = Math.Max(0, windowEnd - windowStart);
        double effectiveInterval = Math.Max(sampleIntervalSeconds, windowDuration / Math.Max(1, maxSamples - 1));

        var times = new List<MediaTime>(maxSamples + MaxGapSamples);
        AddTime(windowStart);
        if (windowDuration > 0)
        {
            for (int index = 1; index < maxSamples; index++)
            {
                double seconds = windowStart + (index * effectiveInterval);
                if (seconds > windowEnd + 1e-9)
                    break;
                AddTime(seconds);
            }
        }

        if (includeGapSamples)
        {
            int gapAdded = 0;
            foreach (double gapSample in FindTimelineGapSamples(scene, windowStart, windowEnd))
            {
                if (gapAdded >= MaxGapSamples)
                    break;
                if (AddTime(gapSample))
                    gapAdded++;
            }
        }

        MediaTime windowStartTime = MediaTime.FromSeconds(windowStart);
        MediaTime windowEndTime = MediaTime.FromSeconds(windowEnd);
        MediaTime lastRenderable = sceneDuration - new MediaTime(1);
        MediaTime lastInWindow = windowEndTime > windowStartTime ? windowEndTime - new MediaTime(1) : windowStartTime;
        MediaTime upperBound = lastInWindow < lastRenderable ? lastInWindow : lastRenderable;
        MediaTime[] normalized =
        [
            .. times
                .Select(time =>
                    time > upperBound ? upperBound
                    : time < windowStartTime ? windowStartTime
                    : time
                )
                .Distinct()
                .OrderBy(time => time),
        ];
        return new SamplePlan(normalized, effectiveInterval);

        bool AddTime(double seconds)
        {
            MediaTime time = MediaTime.FromSeconds(seconds);
            if (times.Contains(time))
                return false;
            times.Add(time);
            return true;
        }
    }

    private static IEnumerable<double> FindTimelineGapSamples(Scene scene, double windowStart, double windowEnd)
    {
        var intervals = new List<(double Start, double End)>();
        foreach (Element element in scene.Children)
        {
            if (!element.IsEnabled.Value || !element.IsVisibleInOutput.Value || !HasVisualObject(element))
            {
                continue;
            }

            double start = scene.ToWindowTime(element.Range.Start).ToSeconds();
            double end = scene.ToWindowTime(element.Range.End).ToSeconds();
            start = Math.Max(windowStart, start);
            end = Math.Min(windowEnd, end);
            if (end > start)
                intervals.Add((start, end));
        }

        intervals.Sort(
            static (left, right) =>
            {
                int byStart = left.Start.CompareTo(right.Start);
                return byStart != 0 ? byStart : left.End.CompareTo(right.End);
            }
        );

        var merged = new List<(double Start, double End)>();
        foreach ((double start, double end) in intervals)
        {
            if (merged.Count > 0 && start <= merged[^1].End + Epsilon)
            {
                if (end > merged[^1].End)
                    merged[^1] = (merged[^1].Start, end);
            }
            else
            {
                merged.Add((start, end));
            }
        }

        for (int index = 0; index + 1 < merged.Count; index++)
        {
            double gapStart = merged[index].End;
            double gapEnd = merged[index + 1].Start;
            if (gapEnd - gapStart <= Epsilon)
                continue;

            // Sample the gap midpoint and both neighboring cuts so short edge cuts remain visible neighbors.
            yield return (gapStart + gapEnd) / 2;
            double beforeMargin = Math.Min(0.01, (merged[index].End - merged[index].Start) / 2);
            yield return Math.Max(merged[index].Start, gapStart - beforeMargin);
            double afterMargin = Math.Min(0.01, (merged[index + 1].End - merged[index + 1].Start) / 2);
            yield return Math.Min(merged[index + 1].End - 1e-4, gapEnd + afterMargin);
        }
    }

    private static bool HasVisualObject(Element element) =>
        element.Objects.Any(static obj => obj.IsEnabled.Value && obj is Drawable or Object3D or PortalObject);

    private static readonly TimeSpan s_sweepSlice = TimeSpan.FromMilliseconds(30);

    private async ValueTask<SweepResult> SweepAsync(
        Scene scene,
        IReadOnlyList<MediaTime> sampleTimes,
        SceneCheckOptions options,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        bool collectText,
        bool collectCoverage,
        bool compareFrames,
        bool measureDetail,
        CancellationToken cancellationToken
    )
    {
        float renderScale = float.IsFinite(options.RenderScale) && options.RenderScale > 0 ? options.RenderScale : 1f;
        int foregroundLumaThreshold = Math.Clamp(options.ForegroundLumaThreshold, 0, byte.MaxValue);
        bool needsSnapshot = collectCoverage || compareFrames || measureDetail;

        var result = new SweepResult();
        SceneRenderer? renderer = null;
        Bitmap? previousBitmap = null;
        Bitmap? currentBitmap = null;
        MediaTime previousTime = default;
        // The snapshot is not edited while it is swept, so it is walked for its graphs once.
        IReadOnlyList<(EngineObject Owner, Beutl.NodeGraph.GraphModel Root)>? graphRoots = null;
        var seenFailures = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;

        try
        {
            // One slice of samples per operation on the render thread, so that preview renders queued meanwhile run
            // between the slices instead of waiting for the whole sweep.
            while (index < sampleTimes.Count)
            {
                await RenderThread
                    .Dispatcher.InvokeAsync(
                        () =>
                        {
                            renderer ??= ExportRendererFactory.Create(scene, fonts, decoders, renderScale);
                            long sliceStart = System.Diagnostics.Stopwatch.GetTimestamp();
                            do
                            {
                                RenderSample(renderer, sampleTimes[index]);
                                index++;
                            } while (
                                index < sampleTimes.Count
                                && System.Diagnostics.Stopwatch.GetElapsedTime(sliceStart) < s_sweepSlice
                            );
                        },
                        ct: cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (renderer is not null || previousBitmap is not null || currentBitmap is not null)
            {
                // The renderer belongs to the render thread.
                await RenderThread
                    .Dispatcher.InvokeAsync(() =>
                    {
                        currentBitmap?.Dispose();
                        previousBitmap?.Dispose();
                        renderer?.Dispose();
                    })
                    .ConfigureAwait(false);
            }
        }

        return result;

        void RenderSample(SceneRenderer renderer, MediaTime time)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MediaTime absoluteTime = scene.Start.Value + time;

            CompositionFrame frame = renderer.Compositor.EvaluateGraphics(absoluteTime);
            renderer.Render(frame);

            graphRoots ??= NodeGraphDiagnostics.ListGraphRoots(scene);
            foreach (string failure in NodeGraphDiagnostics.CollectRenderFailures(graphRoots))
            {
                if (seenFailures.Add(failure))
                    result.Warnings.Add(failure);
            }

            if (needsSnapshot)
            {
                currentBitmap = renderer.Snapshot();
            }

            if (collectText)
            {
                var context = new CompositionContext(absoluteTime) { Fonts = fonts, Decoders = decoders };
                var sampleMeasurements = new List<MeasuredText>();
                foreach (Element element in scene.Children)
                {
                    if (
                        !element.IsEnabled.Value
                        || !element.IsVisibleInOutput.Value
                        || !element.Range.Contains(absoluteTime)
                        || ignoreIds.Contains(element.Id.Value)
                    )
                    {
                        continue;
                    }

                    foreach (
                        (TextBlock textBlock, TextKey key) in EnumerateVisibleTexts(
                            element,
                            context,
                            ignoreIds,
                            result.Unmeasured
                        )
                    )
                    {
                        result.VisibleTexts.Add(key);
                        if (renderer.GetBoundary(textBlock, out bool unknown) is not { } bounds || !HasArea(bounds))
                        {
                            if (unknown)
                            {
                                result.Unmeasured.Add(
                                    new SceneCheckUnmeasuredObject(
                                        key.ElementId,
                                        key.ObjectId,
                                        nameof(TextBlock),
                                        FrameSizedReason
                                    )
                                );
                            }
                            continue;
                        }

                        sampleMeasurements.Add(new MeasuredText(key, textBlock.Name.Value, bounds));
                    }
                }

                result.Measurements.Add(sampleMeasurements);
            }

            if (collectCoverage && currentBitmap is not null)
            {
                StillRenderer.ForegroundCoverage measured = StillRenderer.MeasureForeground(currentBitmap, (r, g, b) =>
                    Math.Max(r, Math.Max(g, b)) > foregroundLumaThreshold
                );
                result.Coverage.Add(new FrameCoverage(measured.ForegroundPixels));
            }

            if (measureDetail && currentBitmap is not null)
            {
                result.DetailRatios.Add(MeasureDetailRatio(currentBitmap));
            }

            if (compareFrames && previousBitmap is not null && currentBitmap is not null)
            {
                MotionVariationPair pair = FrameDifferenceAnalyzer.CompareBitmaps(
                    previousTime,
                    previousBitmap,
                    absoluteTime,
                    currentBitmap,
                    options.PixelDeltaThreshold
                );
                result.ChangedRatios.Add(pair.ChangedPixelRatio);
            }

            previousBitmap?.Dispose();
            if (compareFrames)
            {
                previousBitmap = currentBitmap;
                previousTime = absoluteTime;
            }
            else
            {
                currentBitmap?.Dispose();
                previousBitmap = null;
            }

            currentBitmap = null;
        }
    }

    private static IEnumerable<TextBlock> EnumerateTextBlocks(
        EngineObject obj,
        CompositionContext context,
        IReadOnlySet<Guid> ignoreIds,
        Element element,
        List<SceneCheckUnmeasuredObject>? unmeasured = null,
        float parentOpacity = 1f
    )
    {
        if (!obj.IsEnabled.Value || ignoreIds.Contains(obj.Id.Value))
            yield break;

        float opacity = parentOpacity;
        if (obj is Drawable drawable)
        {
            opacity *= drawable.Opacity.Evaluate(context) / 100f;
            if (opacity <= 0)
                yield break;
        }

        if (
            obj is SceneDrawable sceneDrawable
            && (sceneDrawable.ReferencedScene.Value is not null || sceneDrawable.ReferencedScene.HasExpression)
        )
        {
            unmeasured?.Add(
                new SceneCheckUnmeasuredObject(
                    element.Id.Value.ToString(),
                    sceneDrawable.Id.Value.ToString(),
                    nameof(SceneDrawable),
                    SceneDrawableReason
                )
            );
            yield break;
        }

        if (obj is TextBlock text)
        {
            yield return text;
            yield break;
        }

        IEnumerable<EngineObject> children = obj switch
        {
            DrawableGroup group => group.Children,
            DrawableDecorator decorator => decorator.Children,
            _ => [],
        };
        foreach (EngineObject child in children)
        {
            foreach (TextBlock nested in EnumerateTextBlocks(child, context, ignoreIds, element, unmeasured, opacity))
            {
                yield return nested;
            }
        }
    }

    private static void CollectVisibleTexts(
        Scene scene,
        double windowStart,
        double windowEnd,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        HashSet<TextKey> texts,
        List<SceneCheckUnmeasuredObject> unmeasured
    )
    {
        double midpoint = (windowStart + windowEnd) / 2;
        MediaTime absoluteMidpoint = scene.Start.Value + MediaTime.FromSeconds(midpoint);
        var context = new CompositionContext(absoluteMidpoint) { Fonts = fonts };
        foreach (Element element in scene.Children)
        {
            if (
                !element.IsEnabled.Value
                || !element.IsVisibleInOutput.Value
                || !OverlapsWindow(scene, element, windowStart, windowEnd)
                || ignoreIds.Contains(element.Id.Value)
            )
            {
                continue;
            }

            foreach ((TextBlock _, TextKey key) in EnumerateVisibleTexts(element, context, ignoreIds, unmeasured))
            {
                texts.Add(key);
            }
        }
    }

    // The text blocks of an element that show non-blank text at the context's time, with their keys.
    private static IEnumerable<(TextBlock Block, TextKey Key)> EnumerateVisibleTexts(
        Element element,
        CompositionContext context,
        IReadOnlySet<Guid> ignoreIds,
        List<SceneCheckUnmeasuredObject> unmeasured
    )
    {
        foreach (EngineObject obj in element.Objects)
        {
            foreach (TextBlock textBlock in EnumerateTextBlocks(obj, context, ignoreIds, element, unmeasured))
            {
                string? text = textBlock.Text.Evaluate(context);
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                yield return (textBlock, new TextKey(element.Id.Value.ToString(), textBlock.Id.Value.ToString()));
            }
        }
    }

    private static void AddTextBoundsFindings(
        List<SceneCheckFinding> findings,
        IReadOnlyList<IReadOnlyList<MeasuredText>> measurements,
        IReadOnlyList<MediaTime> sampleTimes,
        PixelSize frameSize,
        double safeLeft,
        double safeTop,
        double safeWidth,
        double safeHeight
    )
    {
        var runs = new Dictionary<(TextKey Key, string Code), BoundsRun>();
        for (int index = 0; index < measurements.Count; index++)
        {
            var current = new Dictionary<(TextKey Key, string Code), (Rect Bounds, double Overflow)>();
            foreach (MeasuredText item in measurements[index])
            {
                Rect bounds = item.Bounds;
                bool outsideFrame =
                    bounds.X < -FrameTolerancePixels
                    || bounds.Y < -FrameTolerancePixels
                    || bounds.Right > frameSize.Width + FrameTolerancePixels
                    || bounds.Bottom > frameSize.Height + FrameTolerancePixels;
                bool outsideSafe =
                    bounds.X < safeLeft - FrameTolerancePixels
                    || bounds.Y < safeTop - FrameTolerancePixels
                    || bounds.Right > safeLeft + safeWidth + FrameTolerancePixels
                    || bounds.Bottom > safeTop + safeHeight + FrameTolerancePixels;

                if (!outsideFrame && !outsideSafe)
                    continue;

                string code = outsideFrame ? SceneCheckCodes.TextOutsideFrame : SceneCheckCodes.TextOutsideTitleSafe;
                double overflow = outsideFrame
                    ? Overflow(bounds, 0, 0, frameSize.Width, frameSize.Height)
                    : Overflow(bounds, safeLeft, safeTop, safeLeft + safeWidth, safeTop + safeHeight);
                current[(item.Key, code)] = (bounds, overflow);
            }

            foreach ((TextKey Key, string Code) key in runs.Keys.Where(key => !current.ContainsKey(key)).ToArray())
            {
                Add(runs[key]);
                runs.Remove(key);
            }

            foreach (KeyValuePair<(TextKey Key, string Code), (Rect Bounds, double Overflow)> pair in current)
            {
                if (runs.TryGetValue(pair.Key, out BoundsRun? run))
                {
                    run.Add(index, pair.Value.Bounds, pair.Value.Overflow);
                }
                else
                {
                    runs[pair.Key] = new BoundsRun(pair.Key, index, pair.Value.Bounds, pair.Value.Overflow);
                }
            }
        }

        foreach (BoundsRun run in runs.Values)
            Add(run);
        return;

        void Add(BoundsRun run)
        {
            findings.Add(
                new SceneCheckFinding(
                    run.Code,
                    run.TextKey.ElementId,
                    run.TextKey.ObjectId,
                    null,
                    null,
                    new SceneCheckTimeRange(
                        Round(sampleTimes[run.FirstSample].ToSeconds()),
                        Round(sampleTimes[run.LastSample].ToSeconds())
                    ),
                    run.Code == SceneCheckCodes.TextOutsideFrame
                        ? $"bounds {FormatRect(run.WorstBounds)} exceed the {frameSize.Width}x{frameSize.Height} frame"
                        : $"bounds {FormatRect(run.WorstBounds)} exceed the {FormatRect(safeLeft, safeTop, safeWidth, safeHeight)} title-safe area",
                    run.Code == SceneCheckCodes.TextOutsideFrame
                        ? $"the whole {frameSize.Width}x{frameSize.Height} frame"
                        : $"the centered {FormatPercent(safeWidth / frameSize.Width)} title-safe area",
                    ToObjectBoundsRect(run.WorstBounds),
                    run.SampleCount,
                    run.SampleCount == 1,
                    $"'{run.TextKey.ObjectId}' on element '{run.TextKey.ElementId}' overflows by {N(run.WorstOverflow)} px."
                )
            );
        }
    }

    private static void AddTextOverlapFindings(
        List<SceneCheckFinding> findings,
        List<string> warnings,
        IReadOnlyList<IReadOnlyList<MeasuredText>> measurements,
        IReadOnlyList<MediaTime> sampleTimes,
        PixelSize frameSize
    )
    {
        var canvas = new Rect(0, 0, frameSize.Width, frameSize.Height);
        var runs = new Dictionary<(TextKey First, TextKey Second), OverlapRun>();
        int pairChecks = 0;
        int emittedRuns = 0;
        bool truncated = false;

        for (int index = 0; index < measurements.Count && !truncated; index++)
        {
            var current =
                new Dictionary<
                    (TextKey First, TextKey Second),
                    (Rect Bounds, MeasuredText First, MeasuredText Second)
                >();
            IReadOnlyList<MeasuredText> items = measurements[index];
            for (int leftIndex = 0; leftIndex < items.Count && !truncated; leftIndex++)
            {
                Rect leftClipped = items[leftIndex].Bounds.Intersect(canvas);
                if (leftClipped.Width <= OverlapTolerancePixels || leftClipped.Height <= OverlapTolerancePixels)
                {
                    continue;
                }

                for (int rightIndex = leftIndex + 1; rightIndex < items.Count; rightIndex++)
                {
                    if (++pairChecks > MaxOverlapPairChecks)
                    {
                        truncated = true;
                        break;
                    }

                    MeasuredText left = items[leftIndex];
                    MeasuredText right = items[rightIndex];
                    if (left.Key == right.Key)
                        continue;

                    Rect overlap = leftClipped.Intersect(right.Bounds.Intersect(canvas));
                    if (overlap.Width <= OverlapTolerancePixels || overlap.Height <= OverlapTolerancePixels)
                    {
                        continue;
                    }

                    (MeasuredText first, MeasuredText second) =
                        CompareTextKeys(left.Key, right.Key) <= 0 ? (left, right) : (right, left);
                    current[(first.Key, second.Key)] = (overlap, first, second);
                }
            }

            foreach ((TextKey First, TextKey Second) key in runs.Keys.Where(key => !current.ContainsKey(key)).ToArray())
            {
                Add(runs[key]);
                runs.Remove(key);
            }

            foreach (
                KeyValuePair<
                    (TextKey First, TextKey Second),
                    (Rect Bounds, MeasuredText First, MeasuredText Second)
                > pair in current
            )
            {
                if (runs.TryGetValue(pair.Key, out OverlapRun? run))
                {
                    run.Add(index, pair.Value.Bounds, pair.Value.First, pair.Value.Second);
                }
                else
                {
                    if (emittedRuns + runs.Count >= MaxOverlapRuns)
                    {
                        truncated = true;
                        break;
                    }

                    runs[pair.Key] = new OverlapRun(
                        pair.Key,
                        index,
                        pair.Value.Bounds,
                        pair.Value.First,
                        pair.Value.Second
                    );
                }
            }
        }

        foreach (OverlapRun run in runs.Values)
            Add(run);
        if (truncated)
        {
            warnings.Add(
                $"Text overlap scan stopped after reaching the scan budget ({MaxOverlapPairChecks} pair checks / {MaxOverlapRuns} findings); overlap findings may be incomplete."
            );
        }

        return;

        void Add(OverlapRun run)
        {
            emittedRuns++;
            findings.Add(
                new SceneCheckFinding(
                    SceneCheckCodes.TextOverlap,
                    run.First.ElementId,
                    run.First.ObjectId,
                    run.Second.ElementId,
                    run.Second.ObjectId,
                    new SceneCheckTimeRange(
                        Round(sampleTimes[run.FirstSample].ToSeconds()),
                        Round(sampleTimes[run.LastSample].ToSeconds())
                    ),
                    $"two visible text bounds overlap in {FormatRect(run.PeakBounds)} (more than {OverlapTolerancePixels}x{OverlapTolerancePixels} px)",
                    "text bounds that do not overlap while both are visible",
                    ToObjectBoundsRect(run.PeakBounds),
                    run.SampleCount,
                    run.SampleCount == 1,
                    $"{Describe(run.FirstText)} overlaps {Describe(run.SecondText)}."
                )
            );
        }

        static int CompareTextKeys(TextKey left, TextKey right)
        {
            int byElement = string.CompareOrdinal(left.ElementId, right.ElementId);
            return byElement != 0 ? byElement : string.CompareOrdinal(left.ObjectId, right.ObjectId);
        }
    }

    private static void AddReadingTimeFindings(
        List<SceneCheckFinding> findings,
        List<SceneCheckUnmeasuredObject> unmeasured,
        Scene scene,
        double windowStart,
        double windowEnd,
        double sceneDuration,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds
    )
    {
        foreach (Element element in scene.Children)
        {
            if (
                !element.IsEnabled.Value
                || !element.IsVisibleInOutput.Value
                || ignoreIds.Contains(element.Id.Value)
                || !OverlapsWindow(scene, element, windowStart, windowEnd)
            )
            {
                continue;
            }

            double elementStart = scene.ToWindowTime(element.Range.Start).ToSeconds();
            double elementEnd = scene.ToWindowTime(element.Range.End).ToSeconds();
            double overlapStart = Math.Max(windowStart, elementStart);
            double overlapEnd = Math.Min(windowEnd, elementEnd);
            if (overlapEnd <= overlapStart)
                continue;

            // Evaluate visibility inside the checked window so captions faded out before it are not flagged.
            MediaTime sampleTime = scene.Start.Value + MediaTime.FromSeconds((overlapStart + overlapEnd) / 2);
            var context = new CompositionContext(sampleTime) { Fonts = fonts };
            foreach (EngineObject obj in element.Objects)
            {
                foreach (TextBlock textBlock in EnumerateTextBlocks(obj, context, ignoreIds, element, unmeasured))
                {
                    // Intersect the text's own TimeRange when narrower than its containing Element, and keep
                    // full on-screen duration (clamped to the scene) so narrow queries do not undercount it.
                    TimeRange activeRange =
                        textBlock.TimeRange.Value.Duration > MediaTime.Zero
                            ? element.Range.Intersect(textBlock.TimeRange.Value)
                            : element.Range;
                    double activeStart = Math.Max(0, scene.ToWindowTime(activeRange.Start).ToSeconds());
                    double activeEnd = Math.Min(sceneDuration, scene.ToWindowTime(activeRange.End).ToSeconds());
                    if (activeEnd <= windowStart || activeStart >= windowEnd)
                        continue;

                    double visibleDuration = Math.Max(0, activeEnd - activeStart);
                    if (visibleDuration <= 0)
                        continue;

                    string? text = textBlock.Text.Evaluate(context);
                    if (string.IsNullOrWhiteSpace(text))
                        continue;

                    (int cjkCharacters, int words) = CountTextUnits(text);
                    double referenceSeconds =
                        cjkCharacters > 0 ? Math.Max(0.5, (cjkCharacters / 4.0) + (words * 0.3))
                        : words > 0 ? 0.5 + (words * 0.3)
                        : 0.5;

                    if (visibleDuration >= referenceSeconds - Epsilon)
                        continue;

                    findings.Add(
                        new SceneCheckFinding(
                            SceneCheckCodes.TextReadingTime,
                            element.Id.Value.ToString(),
                            textBlock.Id.Value.ToString(),
                            null,
                            null,
                            new SceneCheckTimeRange(Round(activeStart), Round(activeEnd)),
                            $"visible {N(visibleDuration)} s for {DescribeTextUnits(cjkCharacters, words)}",
                            $"about {N(referenceSeconds)} s at 4 CJK characters per second plus 0.3 s per word",
                            null,
                            null,
                            false,
                            $"{Describe(textBlock)} reads '{Truncate(text, 80)}'."
                        )
                    );
                }
            }
        }
    }

    private static void AddBlankFrameFindings(
        List<SceneCheckFinding> findings,
        IReadOnlyList<FrameCoverage> coverage,
        IReadOnlyList<MediaTime> sampleTimes,
        double windowStart
    )
    {
        if (coverage.Count == 0)
            return;

        bool reportedFirstFrame = false;
        if (windowStart == 0 && sampleTimes[0] == MediaTime.Zero && coverage[0].ForegroundPixels == 0)
        {
            reportedFirstFrame = true;
            findings.Add(
                new SceneCheckFinding(
                    SceneCheckCodes.FirstFrameEmpty,
                    null,
                    null,
                    null,
                    null,
                    new SceneCheckTimeRange(0, 0),
                    "0 foreground pixels at the first frame",
                    "at least one foreground pixel at the first frame",
                    null,
                    1,
                    true
                )
            );
        }

        for (int index = 0; index < coverage.Count; )
        {
            if (coverage[index].ForegroundPixels != 0)
            {
                index++;
                continue;
            }

            int start = index;
            while (index + 1 < coverage.Count && coverage[index + 1].ForegroundPixels == 0)
            {
                index++;
            }

            int end = index;
            index++;

            // Avoid duplicating a single-sample empty first frame already emitted as first_frame_empty.
            if (reportedFirstFrame && start == 0 && end == 0)
                continue;

            bool touchesStart = start == 0;
            bool touchesEnd = end == coverage.Count - 1;
            string reference =
                touchesStart || touchesEnd
                    ? "foreground pixels within the checked window"
                    : "foreground pixels in the samples before and after the gap";
            string detail = (touchesStart, touchesEnd) switch
            {
                (true, true) => "Entire checked window rendered blank.",
                (true, false) => "Leading blank stretch at the start of the checked window.",
                (false, true) => "Trailing blank stretch reaching the end of the checked window.",
                (false, false) => "Interior blank gap between visible frames.",
            };

            findings.Add(
                new SceneCheckFinding(
                    SceneCheckCodes.BlankSpan,
                    null,
                    null,
                    null,
                    null,
                    new SceneCheckTimeRange(Round(sampleTimes[start].ToSeconds()), Round(sampleTimes[end].ToSeconds())),
                    $"0 foreground pixels across {end - start + 1} consecutive samples",
                    reference,
                    null,
                    end - start + 1,
                    start == end,
                    detail
                )
            );
        }
    }

    private static void AddStaticStretchFindings(
        List<SceneCheckFinding> findings,
        IReadOnlyList<FrameCoverage> coverage,
        IReadOnlyList<double> changedRatios,
        IReadOnlyList<MediaTime> sampleTimes,
        double minimumSeconds,
        double changedRatioThreshold
    )
    {
        if (
            changedRatios.Count == 0
            || sampleTimes.Count != changedRatios.Count + 1
            || coverage.Count != sampleTimes.Count
        )
        {
            return;
        }

        double minimum = double.IsFinite(minimumSeconds) && minimumSeconds > 0 ? minimumSeconds : 3.0;
        double threshold =
            double.IsFinite(changedRatioThreshold) && changedRatioThreshold is >= 0 and <= 1
                ? changedRatioThreshold
                : 0.002;

        int pairIndex = 0;
        while (pairIndex < changedRatios.Count)
        {
            if (!IsStatic(pairIndex))
            {
                pairIndex++;
                continue;
            }

            int runStart = pairIndex;
            double maxRatio = changedRatios[pairIndex];
            while (pairIndex + 1 < changedRatios.Count && IsStatic(pairIndex + 1))
            {
                pairIndex++;
                maxRatio = Math.Max(maxRatio, changedRatios[pairIndex]);
            }

            int runEnd = pairIndex + 1;
            double duration = (sampleTimes[runEnd] - sampleTimes[runStart]).ToSeconds();
            if (duration >= minimum - Epsilon)
            {
                findings.Add(
                    new SceneCheckFinding(
                        SceneCheckCodes.StaticStretch,
                        null,
                        null,
                        null,
                        null,
                        new SceneCheckTimeRange(
                            Round(sampleTimes[runStart].ToSeconds()),
                            Round(sampleTimes[runEnd].ToSeconds())
                        ),
                        $"no change above the pixel threshold for {N(duration)} s (max changed pixel ratio {FormatRatio(maxRatio)})",
                        $"a stretch shorter than {N(minimum)} s; static when the changed pixel ratio stays at or below {FormatRatio(threshold)}",
                        null,
                        runEnd - runStart + 1,
                        false
                    )
                );
            }

            pairIndex++;
        }

        bool IsStatic(int index) =>
            changedRatios[index] <= threshold
            && (coverage[index].ForegroundPixels > 0 || coverage[index + 1].ForegroundPixels > 0);
    }

    private async ValueTask<(
        IReadOnlyList<SceneCheckFinding> Findings,
        IReadOnlyList<string> Warnings
    )> AnalyzeAudioAsync(
        Scene scene,
        double windowStart,
        double windowEnd,
        SceneCheckOptions options,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        CancellationToken cancellationToken
    )
    {
        var findings = new List<SceneCheckFinding>();
        var warnings = new List<string>();
        TimeRange absoluteWindow = TimeRange.FromRange(
            scene.Start.Value + MediaTime.FromSeconds(windowStart),
            scene.Start.Value + MediaTime.FromSeconds(windowEnd)
        );

        double silenceThresholdDb =
            double.IsFinite(options.SilenceThresholdDb) && options.SilenceThresholdDb is >= -120 and <= 0
                ? options.SilenceThresholdDb
                : AudioLoudnessOptions.DefaultSilenceThresholdDb;
        double silenceMinDurationSeconds =
            double.IsFinite(options.SilenceMinDurationSeconds) && options.SilenceMinDurationSeconds > 0
                ? options.SilenceMinDurationSeconds
                : AudioLoudnessOptions.DefaultSilenceMinDurationSeconds;
        MediaTime silenceMinimum = MediaTime.FromSeconds(silenceMinDurationSeconds);

        var missingService = new MissingMediaService(fonts, decoders);
        IReadOnlyList<MissingMedia> missingMedia = await missingService
            .FindMissingAsync(scene, cancellationToken, revalidateExisting: true)
            .ConfigureAwait(false);

        var reportedMissing = new HashSet<(Guid ElementId, string? ObjectId, string Media)>();
        var audioFlaggedElements = new HashSet<Guid>();

        foreach (MissingMedia media in missingMedia)
        {
            bool isSoundMedia = media.Kind == MissingMediaKind.Sound;
            if (!isSoundMedia && media.Kind != MissingMediaKind.Video)
            {
                warnings.Add(NotInAudioChecks(media));
                continue;
            }

            string mediaKey = media.ExpectedUri?.AbsoluteUri ?? media.Name;
            bool matchedAnyAudioReference = false;
            bool reported = false;
            foreach (MissingMediaReference reference in media.References)
            {
                if (reference.Element is not { } element)
                    continue;
                if (
                    !element.IsEnabled.Value
                    || ignoreIds.Contains(element.Id.Value)
                    || !element.Range.Intersects(absoluteWindow)
                )
                {
                    continue;
                }

                // Walk enabled, non-ignored audio objects (skipping ignored SoundGroups too). For MissingMediaKind.Video,
                // only treat it as an audio failure when an enabled audio source actually references this URI.
                EngineObject[] matchingSources =
                [
                    .. EnumerateAudioObjects(element.Objects, ignoreIds)
                        .Where(obj => media.ExpectedUri is not null && ReferencesUri(obj, media.ExpectedUri)),
                ];
                if (matchingSources.Length == 0)
                {
                    // Check if a matching source existed but was ignored or disabled: skip silently for Sound,
                    // and treat Video without any matching audio source as non-audio media.
                    if (
                        isSoundMedia
                        && media.ExpectedUri is not null
                        && EnumerateAudioObjects(element.Objects, null)
                            .Any(obj => ReferencesUri(obj, media.ExpectedUri))
                    )
                    {
                        matchedAnyAudioReference = true;
                        continue;
                    }

                    if (!isSoundMedia)
                        continue;

                    // Sound reference without a resolved matching object: report at element level.
                    if (AddMissing(element, null))
                        matchedAnyAudioReference = true;
                    continue;
                }

                matchedAnyAudioReference = true;
                foreach (EngineObject audioObject in matchingSources)
                {
                    AddMissing(element, audioObject.Id.Value.ToString());
                }
            }

            if (!isSoundMedia && !matchedAnyAudioReference)
            {
                warnings.Add(NotInAudioChecks(media));
            }
            else if (isSoundMedia && !reported && media.References.All(reference => reference.Element is null))
            {
                warnings.Add($"Missing audio media '{media.Name}' is not referenced by an element.");
            }

            bool AddMissing(Element element, string? objectId)
            {
                if (!reportedMissing.Add((element.Id.Value, objectId, mediaKey)))
                    return false;

                audioFlaggedElements.Add(element.Id.Value);
                reported = true;
                TimeRange range = element.Range.Intersect(absoluteWindow);
                findings.Add(
                    new SceneCheckFinding(
                        SceneCheckCodes.AudioMissingOrUnreadable,
                        element.Id.Value.ToString(),
                        objectId,
                        null,
                        null,
                        ToSceneRange(scene, range, windowStart, windowEnd),
                        $"missing or unreadable {media.Kind.ToString().ToLowerInvariant()} source '{media.Name}'",
                        "a readable audio source within the checked window",
                        null,
                        null,
                        false,
                        media.ExpectedUri?.LocalPath
                    )
                );
                return true;
            }
        }

        foreach (Element element in scene.Children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                !element.IsEnabled.Value
                || ignoreIds.Contains(element.Id.Value)
                || !element.Range.Intersects(absoluteWindow)
                || audioFlaggedElements.Contains(element.Id.Value)
                || !SilenceWaveform.HasAnalyzableAudio(element)
            )
            {
                continue;
            }

            EngineObject[] audioObjects = [.. EnumerateAudioObjects(element.Objects, ignoreIds)];
            if (audioObjects.Length == 0)
                continue;

            // SilenceWaveform composes the element's audio flow; attach an objectId only when a single enabled
            // source represents that mix, and report at element level when multiple enabled sources contribute.
            EngineObject[] allEnabledAudio = [.. EnumerateAudioObjects(element.Objects, null)];
            string? objectId =
                allEnabledAudio.Length == 1 && audioObjects.Length == 1 ? audioObjects[0].Id.Value.ToString() : null;

            TimeRange playedRange = element.Range.Intersect(absoluteWindow);
            double playedDuration = playedRange.Duration.ToSeconds();
            if (playedDuration < silenceMinDurationSeconds - Epsilon)
                continue;

            int chunkCount = SilenceWaveform.GetChunkCount(playedRange.Duration);
            var chunks = new WaveformChunk[chunkCount];
            Array.Fill(chunks, new WaveformChunk(-1, float.NaN, float.NaN));
            bool receivedAnyChunk = false;
            try
            {
                await foreach (
                    WaveformChunk chunk in SilenceWaveform
                        .GetChunksAsync(
                            fonts,
                            scene,
                            element,
                            chunkCount,
                            cancellationToken,
                            decoders: decoders,
                            analysisRange: playedRange
                        )
                        .ConfigureAwait(false)
                )
                {
                    if ((uint)chunk.Index < (uint)chunks.Length)
                    {
                        chunks[chunk.Index] = chunk;
                        receivedAnyChunk = true;
                    }
                }
            }
            catch (InvalidDataException)
            {
                findings.Add(
                    new SceneCheckFinding(
                        SceneCheckCodes.AudioMissingOrUnreadable,
                        element.Id.Value.ToString(),
                        objectId,
                        null,
                        null,
                        ToSceneRange(scene, playedRange, windowStart, windowEnd),
                        "the element's audio could not be read",
                        "a readable audio source within the checked window",
                        null,
                        null,
                        false
                    )
                );
                continue;
            }

            if (!receivedAnyChunk)
                continue;

            IReadOnlyList<TimeRange> silentRanges = SilenceDetector.Detect(
                chunks,
                playedRange.Duration,
                silenceThresholdDb,
                silenceMinimum,
                padding: MediaTime.Zero
            );

            double playedStart = scene.ToWindowTime(playedRange.Start).ToSeconds();
            double binDuration = playedDuration / chunks.Length;
            foreach (TimeRange silent in silentRanges)
            {
                double silentStart = Math.Max(windowStart, playedStart + silent.Start.ToSeconds());
                double silentEnd = Math.Min(windowEnd, playedStart + silent.End.ToSeconds());
                double silentDuration = silentEnd - silentStart;
                if (silentDuration < silenceMinDurationSeconds - Epsilon)
                    continue;

                double maxPeak = 0;
                foreach (WaveformChunk chunk in chunks)
                {
                    if (!float.IsFinite(chunk.MinValue) || !float.IsFinite(chunk.MaxValue))
                        continue;
                    double chunkStart = playedStart + (chunk.Index * binDuration);
                    double chunkEnd = playedStart + ((chunk.Index + 1) * binDuration);
                    if (chunkEnd <= silentStart || chunkStart >= silentEnd)
                        continue;
                    maxPeak = Math.Max(maxPeak, Math.Max(Math.Abs(chunk.MinValue), Math.Abs(chunk.MaxValue)));
                }

                findings.Add(
                    new SceneCheckFinding(
                        SceneCheckCodes.AudioClipSilent,
                        element.Id.Value.ToString(),
                        objectId,
                        null,
                        null,
                        new SceneCheckTimeRange(Round(silentStart), Round(silentEnd)),
                        $"silent {N(silentDuration)} s of {N(playedDuration)} s played; peak {FormatPeak(maxPeak)}",
                        $"silence at or below {N(silenceThresholdDb)} dBFS for at least {N(silenceMinDurationSeconds)} s",
                        null,
                        null,
                        false,
                        $"{Describe(element)} plays a silent part of its audio."
                    )
                );
            }
        }

        return (findings, warnings);
    }

    private static IEnumerable<EngineObject> EnumerateAudioObjects(
        IEnumerable<EngineObject> objects,
        IReadOnlySet<Guid>? ignoreIds
    )
    {
        foreach (EngineObject obj in objects)
        {
            if (!obj.IsEnabled.Value)
                continue;
            if (ignoreIds is not null && ignoreIds.Contains(obj.Id.Value))
                continue;

            if (obj is SourceSound or SceneSound)
                yield return obj;
            if (obj is SoundGroup group)
            {
                foreach (EngineObject nested in EnumerateAudioObjects(group.Children, ignoreIds))
                {
                    yield return nested;
                }
            }
        }
    }

    private static string NotInAudioChecks(MissingMedia media) =>
        $"Missing {media.Kind.ToString().ToLowerInvariant()} media '{media.Name}' is not part of the audio checks.";

    private static bool ReferencesUri(EngineObject obj, Uri expectedUri)
    {
        Uri? uri = obj switch
        {
            SourceSound sound => sound.Source.Value?.Uri,
            SceneSound sound => sound.ReferencedScene.Value?.Uri,
            _ => null,
        };
        return uri is not null && uri.Equals(expectedUri);
    }

    private static bool OverlapsWindow(Scene scene, Element element, double windowStart, double windowEnd)
    {
        double start = scene.ToWindowTime(element.Range.Start).ToSeconds();
        double end = scene.ToWindowTime(element.Range.End).ToSeconds();
        return end > windowStart && start < windowEnd;
    }

    private static SceneCheckTimeRange ToSceneRange(Scene scene, TimeRange range, double windowStart, double windowEnd)
    {
        double start = Math.Max(windowStart, scene.ToWindowTime(range.Start).ToSeconds());
        double end = Math.Min(windowEnd, scene.ToWindowTime(range.End).ToSeconds());
        if (end < start)
            end = start;
        return new SceneCheckTimeRange(Round(start), Round(end));
    }

    private static (int CjkCharacters, int Words) CountTextUnits(string text)
    {
        int cjk = 0;
        int words = 0;
        bool inWord = false;
        foreach (char character in text)
        {
            if (IsCjk(character))
            {
                cjk++;
                inWord = false;
            }
            else if (char.IsLetterOrDigit(character))
            {
                if (!inWord)
                {
                    words++;
                    inWord = true;
                }
            }
            else
            {
                inWord = false;
            }
        }

        return (cjk, words);
    }

    private static bool IsCjk(char character) =>
        character
            is >= '\u3040'
                and <= '\u309F'
                or >= '\u30A0'
                and <= '\u30FF'
                or >= '\u4E00'
                and <= '\u9FFF'
                or >= '\u3400'
                and <= '\u4DBF'
                or >= '\uF900'
                and <= '\uFAFF'
                or >= '\uAC00'
                and <= '\uD7AF';

    private static string DescribeTextUnits(int cjkCharacters, int words)
    {
        if (cjkCharacters > 0 && words > 0)
            return $"{cjkCharacters} CJK characters and {words} words";
        if (cjkCharacters > 0)
            return $"{cjkCharacters} CJK characters";
        if (words > 0)
            return $"{words} words";
        return "no characters";
    }

    private static string Describe(TextBlock textBlock) =>
        string.IsNullOrWhiteSpace(textBlock.Name.Value) ? nameof(TextBlock) : $"TextBlock '{textBlock.Name.Value}'";

    private static string Describe(Element element) =>
        string.IsNullOrWhiteSpace(element.Name.Value) ? "the element" : $"element '{element.Name.Value}'";

    private static string Describe(MeasuredText text) =>
        string.IsNullOrWhiteSpace(text.ObjectName) ? nameof(TextBlock) : $"TextBlock '{text.ObjectName}'";

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length] + "...";

    private static bool HasArea(Rect bounds) =>
        float.IsFinite(bounds.X)
        && float.IsFinite(bounds.Y)
        && float.IsFinite(bounds.Width)
        && float.IsFinite(bounds.Height)
        && bounds.Width > 0
        && bounds.Height > 0;

    private static double Overflow(Rect bounds, double left, double top, double right, double bottom) =>
        Math.Max(Math.Max(left - bounds.X, top - bounds.Y), Math.Max(bounds.Right - right, bounds.Bottom - bottom));

    private static ObjectBoundsRect ToObjectBoundsRect(Rect bounds) =>
        new(
            Round(bounds.X),
            Round(bounds.Y),
            Round(bounds.Right),
            Round(bounds.Bottom),
            Round(bounds.Width),
            Round(bounds.Height)
        );

    private static string FormatRect(Rect bounds) =>
        $"({N(bounds.X)}, {N(bounds.Y)})-({N(bounds.Right)}, {N(bounds.Bottom)})";

    private static string FormatRect(double left, double top, double width, double height) =>
        $"({N(left)}, {N(top)})-({N(left + width)}, {N(top + height)})";

    private static string FormatPercent(double ratio) =>
        (ratio * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";

    private static string FormatRatio(double ratio) => ratio.ToString("0.####", CultureInfo.InvariantCulture);

    private static string FormatPeak(double amplitude) =>
        amplitude <= 0 ? "-inf dBFS" : N(20 * Math.Log10(amplitude)) + " dBFS";

    private static string N(double value) => Round(value).ToString("0.###", CultureInfo.InvariantCulture);

    private static double Round(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);

    private readonly record struct TextKey(string ElementId, string ObjectId);

    private sealed record MeasuredText(TextKey Key, string ObjectName, Rect Bounds);

    private readonly record struct FrameCoverage(int ForegroundPixels);

    private sealed record SamplePlan(IReadOnlyList<MediaTime> Times, double EffectiveInterval);

    private sealed class SweepResult
    {
        public List<IReadOnlyList<MeasuredText>> Measurements { get; } = [];

        public List<FrameCoverage> Coverage { get; } = [];

        public List<double> ChangedRatios { get; } = [];

        public List<double> DetailRatios { get; } = [];

        public HashSet<TextKey> VisibleTexts { get; } = [];

        public List<SceneCheckUnmeasuredObject> Unmeasured { get; } = [];

        public List<string> Warnings { get; } = [];
    }

    private sealed class BoundsRun(
        (TextKey Key, string Code) key,
        int firstSample,
        Rect firstBounds,
        double firstOverflow
    )
    {
        public (TextKey Key, string Code) Key { get; } = key;

        public TextKey TextKey => Key.Key;

        public string Code => Key.Code;

        public int FirstSample { get; } = firstSample;

        public int LastSample { get; private set; } = firstSample;

        public int SampleCount { get; private set; } = 1;

        public Rect WorstBounds { get; private set; } = firstBounds;

        public double WorstOverflow { get; private set; } = firstOverflow;

        public void Add(int sampleIndex, Rect bounds, double overflow)
        {
            LastSample = sampleIndex;
            SampleCount++;
            if (overflow > WorstOverflow)
            {
                WorstOverflow = overflow;
                WorstBounds = bounds;
            }
        }
    }

    private sealed class OverlapRun(
        (TextKey First, TextKey Second) key,
        int firstSample,
        Rect firstBounds,
        MeasuredText first,
        MeasuredText second
    )
    {
        public (TextKey First, TextKey Second) Key { get; } = key;

        public TextKey First => Key.First;

        public TextKey Second => Key.Second;

        public int FirstSample { get; } = firstSample;

        public int LastSample { get; private set; } = firstSample;

        public int SampleCount { get; private set; } = 1;

        public Rect PeakBounds { get; private set; } = firstBounds;

        public MeasuredText FirstText { get; private set; } = first;

        public MeasuredText SecondText { get; private set; } = second;

        public void Add(int sampleIndex, Rect bounds, MeasuredText firstText, MeasuredText secondText)
        {
            LastSample = sampleIndex;
            SampleCount++;
            FirstText = firstText;
            SecondText = secondText;
            if (bounds.Width * bounds.Height > PeakBounds.Width * PeakBounds.Height)
            {
                PeakBounds = bounds;
            }
        }
    }
}
