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
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Threading;

namespace Beutl.AgentToolkit.Rendering;

// Sweeps a scene for objective layout, timing, and audio measurements. Findings are questions for the agent to
// judge, not rules: no score and no pass/fail verdict is produced.
public sealed class SceneCheckAnalyzer(DecoderRegistry decoders)
{
    private const double FrameTolerancePixels = 0.5;
    private const double OverlapTolerancePixels = 1.0;
    private const double Epsilon = 0.001;
    private const int MaxGapSamples = 32;

    private const string UnmeasuredReason =
        "The text bounds could not be measured at any rendered sample.";
    private const string GpuUnavailableReason =
        "The scene contains 3D content, but no GPU context with 3D rendering support is available, so text bounds could not be measured.";

    private static readonly string[] s_renderChecks =
    [
        SceneCheckCategories.TextBounds,
        SceneCheckCategories.TextOverlap,
        SceneCheckCategories.BlankFrames,
        SceneCheckCategories.StaticStretches
    ];

    public async ValueTask<CheckSceneResponse> AnalyzeAsync(
        Scene scene,
        SceneCheckOptions options,
        FontManager fonts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(fonts);

        PixelSize frameSize = scene.FrameSize.Value;
        IReadOnlyList<string> checks = ResolveChecks(options.Checks);
        var enabledChecks = new HashSet<string>(checks, StringComparer.Ordinal);
        IReadOnlySet<Guid> ignoreIds = options.IgnoreIds ?? new HashSet<Guid>();

        double sampleInterval = double.IsFinite(options.SampleIntervalSeconds) && options.SampleIntervalSeconds > 0
            ? options.SampleIntervalSeconds
            : 0.25;
        double sceneDuration = Math.Max(0, scene.Duration.Value.ToSeconds());
        double windowStart = double.IsFinite(options.StartSeconds) ? Math.Max(0, options.StartSeconds) : 0;
        double windowEnd = options.DurationSeconds is { } requestedDuration
                           && double.IsFinite(requestedDuration)
                           && requestedDuration > 0
            ? Math.Min(sceneDuration, windowStart + requestedDuration)
            : sceneDuration;
        if (windowEnd < windowStart) windowEnd = windowStart;

        double titleSafeScale = double.IsFinite(options.TitleSafeScale) && options.TitleSafeScale > 0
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
            Round(safeHeight));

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
                ["Scene has zero duration."]);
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
            scene.Duration.Value);

        var findings = new List<SceneCheckFinding>();
        var unmeasured = new List<SceneCheckUnmeasuredObject>();
        var warnings = new List<string>();

        bool wantsTextBounds = enabledChecks.Contains(SceneCheckCategories.TextBounds);
        bool wantsTextOverlap = enabledChecks.Contains(SceneCheckCategories.TextOverlap);
        bool wantsBlankFrames = enabledChecks.Contains(SceneCheckCategories.BlankFrames);
        bool wantsStaticStretches = enabledChecks.Contains(SceneCheckCategories.StaticStretches);
        bool needsRenderSweep = s_renderChecks.Any(enabledChecks.Contains) && samplePlan.Times.Count > 0;
        int renderedSampleCount = 0;

        var visibleTexts = new Dictionary<TextKey, VisibleText>();
        var measurements = new List<IReadOnlyList<MeasuredText>>();
        var coverage = new List<FrameCoverage>();
        var changedRatios = new List<double>();

        if (needsRenderSweep)
        {
            bool gpuOnlyContent = StillRenderer.ContainsGpuOnlyContent(scene, null);
            if (gpuOnlyContent && !await StillRenderer.Has3DGraphicsContextAsync(cancellationToken).ConfigureAwait(false))
            {
                warnings.Add(GpuUnavailableReason);
                if (wantsTextBounds || wantsTextOverlap)
                {
                    CollectVisibleTexts(scene, windowStart, windowEnd, fonts, ignoreIds, visibleTexts);
                    foreach (VisibleText text in visibleTexts.Values)
                    {
                        unmeasured.Add(new SceneCheckUnmeasuredObject(
                            text.ElementId, text.ObjectId, nameof(TextBlock), GpuUnavailableReason));
                    }
                }
            }
            else
            {
                renderedSampleCount = samplePlan.Times.Count;
                SweepResult sweep = await SweepAsync(
                    scene,
                    samplePlan.Times,
                    options,
                    fonts,
                    ignoreIds,
                    wantsTextBounds || wantsTextOverlap,
                    wantsBlankFrames || wantsStaticStretches,
                    wantsStaticStretches,
                    cancellationToken).ConfigureAwait(false);

                measurements = sweep.Measurements;
                coverage = sweep.Coverage;
                changedRatios = sweep.ChangedRatios;
                warnings.AddRange(sweep.Warnings);
                foreach (VisibleText text in sweep.VisibleTexts.Values)
                {
                    visibleTexts[text.Key] = text;
                }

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
                        safeHeight);
                }

                if (wantsTextOverlap)
                {
                    AddTextOverlapFindings(findings, measurements, samplePlan.Times);
                }

                if (wantsTextBounds || wantsTextOverlap)
                {
                    var measuredKeys = measurements
                        .SelectMany(items => items)
                        .Select(item => item.Key)
                        .ToHashSet();
                    foreach (VisibleText text in visibleTexts.Values)
                    {
                        if (!measuredKeys.Contains(text.Key))
                        {
                            unmeasured.Add(new SceneCheckUnmeasuredObject(
                                text.ElementId, text.ObjectId, nameof(TextBlock), UnmeasuredReason));
                        }
                    }
                }
            }
        }

        if (enabledChecks.Contains(SceneCheckCategories.ReadingTime))
        {
            AddReadingTimeFindings(
                findings,
                scene,
                windowStart,
                windowEnd,
                sceneDuration,
                fonts,
                ignoreIds);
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
                options.StaticChangedPixelRatioThreshold);
        }

        if (enabledChecks.Contains(SceneCheckCategories.Audio))
        {
            (IReadOnlyList<SceneCheckFinding> audioFindings, IReadOnlyList<string> audioWarnings) =
                await AnalyzeAudioAsync(
                    scene,
                    windowStart,
                    windowEnd,
                    options,
                    fonts,
                    ignoreIds,
                    cancellationToken).ConfigureAwait(false);
            findings.AddRange(audioFindings);
            warnings.AddRange(audioWarnings);
        }

        SceneCheckFinding[] orderedFindings =
        [
            .. findings
                .OrderBy(item => item.TimeRange.StartSeconds)
                .ThenBy(item => item.Code, StringComparer.Ordinal)
                .ThenBy(item => item.ElementId, StringComparer.Ordinal)
        ];
        SceneCheckUnmeasuredObject[] orderedUnmeasured =
        [
            .. unmeasured
                .DistinctBy(item => (item.ElementId, item.ObjectId))
                .OrderBy(item => item.ElementId, StringComparer.Ordinal)
                .ThenBy(item => item.ObjectId, StringComparer.Ordinal)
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
            checks,
            orderedFindings,
            orderedUnmeasured,
            orderedWarnings);
    }

    private static IReadOnlyList<string> ResolveChecks(IReadOnlyList<string>? checks)
    {
        if (checks is not { Count: > 0 })
        {
            return SceneCheckCategories.All;
        }

        var requested = new HashSet<string>(checks, StringComparer.Ordinal);
        return [.. SceneCheckCategories.All.Where(requested.Contains)];
    }

    private static SamplePlan CreateSamplePlan(
        Scene scene,
        double windowStart,
        double windowEnd,
        double sampleIntervalSeconds,
        int maxSamples,
        bool includeGapSamples,
        MediaTime sceneDuration)
    {
        double windowDuration = Math.Max(0, windowEnd - windowStart);
        double effectiveInterval = Math.Max(
            sampleIntervalSeconds,
            windowDuration / Math.Max(1, maxSamples - 1));

        var times = new List<MediaTime>(maxSamples + MaxGapSamples);
        AddTime(windowStart);
        if (windowDuration > 0)
        {
            for (int index = 1; index < maxSamples; index++)
            {
                double seconds = windowStart + (index * effectiveInterval);
                if (seconds > windowEnd + 1e-9) break;
                AddTime(seconds);
            }
        }

        if (includeGapSamples)
        {
            foreach (double midpoint in FindTimelineGapMidpoints(scene, windowStart, windowEnd))
            {
                AddTime(midpoint);
                if (times.Count >= maxSamples + MaxGapSamples) break;
            }
        }

        MediaTime lastRenderable = sceneDuration - new MediaTime(1);
        MediaTime[] normalized =
        [
            .. times
                .Select(time => time > lastRenderable ? lastRenderable : time)
                .Distinct()
                .OrderBy(time => time)
        ];
        return new SamplePlan(normalized, effectiveInterval);

        void AddTime(double seconds)
        {
            MediaTime time = MediaTime.FromSeconds(seconds);
            if (!times.Contains(time)) times.Add(time);
        }
    }

    private static IEnumerable<double> FindTimelineGapMidpoints(Scene scene, double windowStart, double windowEnd)
    {
        var intervals = new List<(double Start, double End)>();
        foreach (Element element in scene.Children)
        {
            if (!element.IsEnabled.Value || !element.IsVisibleInOutput.Value) continue;
            double start = scene.ToWindowTime(element.Range.Start).ToSeconds();
            double end = scene.ToWindowTime(element.Range.End).ToSeconds();
            start = Math.Max(windowStart, start);
            end = Math.Min(windowEnd, end);
            if (end > start) intervals.Add((start, end));
        }

        intervals.Sort(static (left, right) =>
        {
            int byStart = left.Start.CompareTo(right.Start);
            return byStart != 0 ? byStart : left.End.CompareTo(right.End);
        });

        var merged = new List<(double Start, double End)>();
        foreach ((double start, double end) in intervals)
        {
            if (merged.Count > 0 && start <= merged[^1].End + Epsilon)
            {
                if (end > merged[^1].End) merged[^1] = (merged[^1].Start, end);
            }
            else
            {
                merged.Add((start, end));
            }
        }

        int emitted = 0;
        for (int index = 0; index + 1 < merged.Count && emitted < MaxGapSamples; index++)
        {
            double gapStart = merged[index].End;
            double gapEnd = merged[index + 1].Start;
            if (gapEnd - gapStart <= Epsilon) continue;
            yield return (gapStart + gapEnd) / 2;
            emitted++;
        }
    }

    private async ValueTask<SweepResult> SweepAsync(
        Scene scene,
        IReadOnlyList<MediaTime> sampleTimes,
        SceneCheckOptions options,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        bool collectText,
        bool collectCoverage,
        bool compareFrames,
        CancellationToken cancellationToken)
    {
        float renderScale = float.IsFinite(options.RenderScale) && options.RenderScale > 0
            ? options.RenderScale
            : 1f;
        int pixelDeltaThreshold = Math.Clamp(options.PixelDeltaThreshold, 1, 3 * byte.MaxValue);
        int foregroundLumaThreshold = Math.Clamp(options.ForegroundLumaThreshold, 0, byte.MaxValue);

        return await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            var result = new SweepResult();
            using var renderer = ExportRendererFactory.Create(scene, fonts, decoders, renderScale);
            Bitmap? previousBitmap = null;
            Bitmap? currentBitmap = null;
            MediaTime previousTime = default;

            try
            {
                for (int index = 0; index < sampleTimes.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MediaTime time = sampleTimes[index];
                    MediaTime absoluteTime = scene.Start.Value + time;

                    CompositionFrame frame = renderer.Compositor.EvaluateGraphics(absoluteTime);
                    renderer.Render(frame);

                    foreach (string failure in NodeGraphDiagnostics.CollectRenderFailures(scene))
                    {
                        if (!result.Warnings.Contains(failure)) result.Warnings.Add(failure);
                    }

                    if (collectCoverage || compareFrames)
                    {
                        currentBitmap = renderer.Snapshot();
                    }

                    if (collectText)
                    {
                        var context = new CompositionContext(absoluteTime)
                        {
                            Fonts = fonts,
                            Decoders = decoders
                        };
                        var sampleMeasurements = new List<MeasuredText>();
                        foreach (Element element in scene.Children)
                        {
                            if (!element.IsEnabled.Value
                                || !element.IsVisibleInOutput.Value
                                || !element.Range.Contains(absoluteTime)
                                || ignoreIds.Contains(element.Id.Value))
                            {
                                continue;
                            }

                            foreach (EngineObject obj in element.Objects)
                            {
                                foreach (TextBlock textBlock in EnumerateTextBlocks(obj, context, ignoreIds))
                                {
                                    string? text = textBlock.Text.Evaluate(context);
                                    if (string.IsNullOrWhiteSpace(text)) continue;

                                    var key = new TextKey(
                                        element.Id.Value.ToString(),
                                        textBlock.Id.Value.ToString());
                                    if (!result.VisibleTexts.ContainsKey(key))
                                    {
                                        result.VisibleTexts[key] = new VisibleText(
                                            key,
                                            element.Name.Value,
                                            textBlock.Name.Value,
                                            text);
                                    }

                                    if (renderer.GetBoundary(textBlock) is { } bounds
                                        && HasArea(bounds))
                                    {
                                        sampleMeasurements.Add(new MeasuredText(
                                            key,
                                            element.Name.Value,
                                            textBlock.Name.Value,
                                            bounds));
                                    }
                                }
                            }
                        }

                        result.Measurements.Add(sampleMeasurements);
                    }

                    if (collectCoverage && currentBitmap is not null)
                    {
                        StillRenderer.ForegroundCoverage measured = StillRenderer.MeasureForeground(
                            currentBitmap,
                            (r, g, b) => Math.Max(r, Math.Max(g, b)) > foregroundLumaThreshold);
                        result.Coverage.Add(new FrameCoverage(measured.ForegroundPixels, currentBitmap.Width * currentBitmap.Height));
                    }

                    if (compareFrames && previousBitmap is not null && currentBitmap is not null)
                    {
                        MotionVariationPair pair = FrameDifferenceAnalyzer.CompareBitmaps(
                            previousTime,
                            previousBitmap,
                            absoluteTime,
                            currentBitmap,
                            pixelDeltaThreshold);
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
            finally
            {
                currentBitmap?.Dispose();
                previousBitmap?.Dispose();
            }

            return result;
        }, ct: cancellationToken).ConfigureAwait(false);
    }

    private static IEnumerable<TextBlock> EnumerateTextBlocks(
        EngineObject obj,
        CompositionContext context,
        IReadOnlySet<Guid> ignoreIds,
        float parentOpacity = 1f)
    {
        if (!obj.IsEnabled.Value || ignoreIds.Contains(obj.Id.Value)) yield break;

        float opacity = parentOpacity;
        if (obj is Drawable drawable)
        {
            opacity *= drawable.Opacity.Evaluate(context) / 100f;
            if (opacity <= 0) yield break;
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
            _ => []
        };
        foreach (EngineObject child in children)
        {
            foreach (TextBlock nested in EnumerateTextBlocks(child, context, ignoreIds, opacity))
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
        Dictionary<TextKey, VisibleText> texts)
    {
        double midpoint = (windowStart + windowEnd) / 2;
        MediaTime absoluteMidpoint = scene.Start.Value + MediaTime.FromSeconds(midpoint);
        var context = new CompositionContext(absoluteMidpoint) { Fonts = fonts };
        foreach (Element element in scene.Children)
        {
            if (!element.IsEnabled.Value
                || !element.IsVisibleInOutput.Value
                || !OverlapsWindow(scene, element, windowStart, windowEnd)
                || ignoreIds.Contains(element.Id.Value))
            {
                continue;
            }

            foreach (EngineObject obj in element.Objects)
            {
                foreach (TextBlock textBlock in EnumerateTextBlocks(obj, context, ignoreIds))
                {
                    string? text = textBlock.Text.Evaluate(context);
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    var key = new TextKey(
                        element.Id.Value.ToString(),
                        textBlock.Id.Value.ToString());
                    texts.TryAdd(key, new VisibleText(
                        key,
                        element.Name.Value,
                        textBlock.Name.Value,
                        text));
                }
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
        double safeHeight)
    {
        var runs = new Dictionary<(TextKey Key, string Code), BoundsRun>();
        for (int index = 0; index < measurements.Count; index++)
        {
            var current = new Dictionary<(TextKey Key, string Code), (Rect Bounds, double Overflow)>();
            foreach (MeasuredText item in measurements[index])
            {
                Rect bounds = item.Bounds;
                bool outsideFrame = bounds.X < -FrameTolerancePixels
                                    || bounds.Y < -FrameTolerancePixels
                                    || bounds.Right > frameSize.Width + FrameTolerancePixels
                                    || bounds.Bottom > frameSize.Height + FrameTolerancePixels;
                bool outsideSafe = bounds.X < safeLeft - FrameTolerancePixels
                                   || bounds.Y < safeTop - FrameTolerancePixels
                                   || bounds.Right > safeLeft + safeWidth + FrameTolerancePixels
                                   || bounds.Bottom > safeTop + safeHeight + FrameTolerancePixels;

                if (!outsideFrame && !outsideSafe) continue;

                string code = outsideFrame
                    ? SceneCheckCodes.TextOutsideFrame
                    : SceneCheckCodes.TextOutsideTitleSafe;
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

        foreach (BoundsRun run in runs.Values) Add(run);
        return;

        void Add(BoundsRun run)
        {
            findings.Add(new SceneCheckFinding(
                run.Code,
                run.TextKey.ElementId,
                run.TextKey.ObjectId,
                null,
                null,
                new SceneCheckTimeRange(
                    Round(sampleTimes[run.FirstSample].ToSeconds()),
                    Round(sampleTimes[run.LastSample].ToSeconds())),
                run.Code == SceneCheckCodes.TextOutsideFrame
                    ? $"bounds {FormatRect(run.WorstBounds)} exceed the {frameSize.Width}x{frameSize.Height} frame"
                    : $"bounds {FormatRect(run.WorstBounds)} exceed the {FormatRect(safeLeft, safeTop, safeWidth, safeHeight)} title-safe area",
                run.Code == SceneCheckCodes.TextOutsideFrame
                    ? $"the whole {frameSize.Width}x{frameSize.Height} frame"
                    : $"the centered {FormatPercent(safeWidth / frameSize.Width)} title-safe area",
                ToObjectBoundsRect(run.WorstBounds),
                run.SampleCount,
                run.SampleCount == 1,
                $"'{run.TextKey.ObjectId}' on element '{run.TextKey.ElementId}' overflows by {N(run.WorstOverflow)} px."));
        }
    }

    private static void AddTextOverlapFindings(
        List<SceneCheckFinding> findings,
        IReadOnlyList<IReadOnlyList<MeasuredText>> measurements,
        IReadOnlyList<MediaTime> sampleTimes)
    {
        var runs = new Dictionary<(TextKey First, TextKey Second), OverlapRun>();
        for (int index = 0; index < measurements.Count; index++)
        {
            var current = new Dictionary<(TextKey First, TextKey Second), (Rect Bounds, MeasuredText First, MeasuredText Second)>();
            IReadOnlyList<MeasuredText> items = measurements[index];
            for (int leftIndex = 0; leftIndex < items.Count; leftIndex++)
            {
                for (int rightIndex = leftIndex + 1; rightIndex < items.Count; rightIndex++)
                {
                    MeasuredText left = items[leftIndex];
                    MeasuredText right = items[rightIndex];
                    if (left.Key == right.Key) continue;

                    Rect overlap = left.Bounds.Intersect(right.Bounds);
                    if (overlap.Width <= OverlapTolerancePixels || overlap.Height <= OverlapTolerancePixels)
                    {
                        continue;
                    }

                    (MeasuredText first, MeasuredText second) = CompareTextKeys(left.Key, right.Key) <= 0
                        ? (left, right)
                        : (right, left);
                    current[(first.Key, second.Key)] = (overlap, first, second);
                }
            }

            foreach ((TextKey First, TextKey Second) key in runs.Keys.Where(key => !current.ContainsKey(key)).ToArray())
            {
                Add(runs[key]);
                runs.Remove(key);
            }

            foreach (KeyValuePair<(TextKey First, TextKey Second), (Rect Bounds, MeasuredText First, MeasuredText Second)> pair in current)
            {
                if (runs.TryGetValue(pair.Key, out OverlapRun? run))
                {
                    run.Add(index, pair.Value.Bounds, pair.Value.First, pair.Value.Second);
                }
                else
                {
                    runs[pair.Key] = new OverlapRun(
                        pair.Key,
                        index,
                        pair.Value.Bounds,
                        pair.Value.First,
                        pair.Value.Second);
                }
            }
        }

        foreach (OverlapRun run in runs.Values) Add(run);
        return;

        void Add(OverlapRun run)
        {
            findings.Add(new SceneCheckFinding(
                SceneCheckCodes.TextOverlap,
                run.First.ElementId,
                run.First.ObjectId,
                run.Second.ElementId,
                run.Second.ObjectId,
                new SceneCheckTimeRange(
                    Round(sampleTimes[run.FirstSample].ToSeconds()),
                    Round(sampleTimes[run.LastSample].ToSeconds())),
                $"two visible text bounds overlap in {FormatRect(run.PeakBounds)} (more than {OverlapTolerancePixels}x{OverlapTolerancePixels} px)",
                "text bounds that do not overlap while both are visible",
                ToObjectBoundsRect(run.PeakBounds),
                run.SampleCount,
                run.SampleCount == 1,
                $"{Describe(run.FirstText)} overlaps {Describe(run.SecondText)}."));
        }

        static int CompareTextKeys(TextKey left, TextKey right)
        {
            int byElement = string.CompareOrdinal(left.ElementId, right.ElementId);
            return byElement != 0
                ? byElement
                : string.CompareOrdinal(left.ObjectId, right.ObjectId);
        }
    }

    private static void AddReadingTimeFindings(
        List<SceneCheckFinding> findings,
        Scene scene,
        double windowStart,
        double windowEnd,
        double sceneDuration,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds)
    {
        foreach (Element element in scene.Children)
        {
            if (!element.IsEnabled.Value
                || !element.IsVisibleInOutput.Value
                || ignoreIds.Contains(element.Id.Value)
                || !OverlapsWindow(scene, element, windowStart, windowEnd))
            {
                continue;
            }

            double elementStart = scene.ToWindowTime(element.Range.Start).ToSeconds();
            double elementEnd = scene.ToWindowTime(element.Range.End).ToSeconds();
            double clampedStart = Math.Max(0, elementStart);
            double clampedEnd = Math.Min(sceneDuration, elementEnd);
            double visibleDuration = Math.Max(0, clampedEnd - clampedStart);
            if (visibleDuration <= 0) continue;

            MediaTime midpoint = element.Start.Value
                                 + MediaTime.FromSeconds(element.Length.Value.ToSeconds() / 2);
            var context = new CompositionContext(midpoint) { Fonts = fonts };
            foreach (EngineObject obj in element.Objects)
            {
                foreach (TextBlock textBlock in EnumerateTextBlocks(obj, context, ignoreIds))
                {
                    string? text = textBlock.Text.Evaluate(context);
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    (int cjkCharacters, int words) = CountTextUnits(text);
                    double referenceSeconds = cjkCharacters > 0
                        ? Math.Max(0.5, (cjkCharacters / 4.0) + (words * 0.3))
                        : words > 0
                            ? 0.5 + (words * 0.3)
                            : 0.5;

                    if (visibleDuration >= referenceSeconds - Epsilon) continue;

                    findings.Add(new SceneCheckFinding(
                        SceneCheckCodes.TextReadingTime,
                        element.Id.Value.ToString(),
                        textBlock.Id.Value.ToString(),
                        null,
                        null,
                        new SceneCheckTimeRange(Round(clampedStart), Round(clampedEnd)),
                        $"visible {N(visibleDuration)} s for {DescribeTextUnits(cjkCharacters, words)}",
                        $"about {N(referenceSeconds)} s at 4 CJK characters per second plus 0.3 s per word",
                        null,
                        null,
                        false,
                        $"{Describe(textBlock)} reads '{Truncate(text, 80)}'."));
                }
            }
        }
    }

    private static void AddBlankFrameFindings(
        List<SceneCheckFinding> findings,
        IReadOnlyList<FrameCoverage> coverage,
        IReadOnlyList<MediaTime> sampleTimes,
        double windowStart)
    {
        if (coverage.Count == 0) return;

        if (windowStart == 0
            && sampleTimes[0] == MediaTime.Zero
            && coverage[0].ForegroundPixels == 0)
        {
            findings.Add(new SceneCheckFinding(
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
                true));
        }

        for (int index = 0; index < coverage.Count;)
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
            if (start == 0 || end == coverage.Count - 1) continue;

            findings.Add(new SceneCheckFinding(
                SceneCheckCodes.BlankSpan,
                null,
                null,
                null,
                null,
                new SceneCheckTimeRange(
                    Round(sampleTimes[start].ToSeconds()),
                    Round(sampleTimes[end].ToSeconds())),
                $"0 foreground pixels across {end - start + 1} consecutive samples",
                "foreground pixels in the samples before and after the gap",
                null,
                end - start + 1,
                start == end));
        }
    }

    private static void AddStaticStretchFindings(
        List<SceneCheckFinding> findings,
        IReadOnlyList<FrameCoverage> coverage,
        IReadOnlyList<double> changedRatios,
        IReadOnlyList<MediaTime> sampleTimes,
        double minimumSeconds,
        double changedRatioThreshold)
    {
        if (changedRatios.Count == 0
            || sampleTimes.Count != changedRatios.Count + 1
            || coverage.Count != sampleTimes.Count)
        {
            return;
        }

        double minimum = double.IsFinite(minimumSeconds) && minimumSeconds > 0 ? minimumSeconds : 3.0;
        double threshold = double.IsFinite(changedRatioThreshold)
                           && changedRatioThreshold is >= 0 and <= 1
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
                findings.Add(new SceneCheckFinding(
                    SceneCheckCodes.StaticStretch,
                    null,
                    null,
                    null,
                    null,
                    new SceneCheckTimeRange(
                        Round(sampleTimes[runStart].ToSeconds()),
                        Round(sampleTimes[runEnd].ToSeconds())),
                    $"no change above the pixel threshold for {N(duration)} s (max changed pixel ratio {FormatRatio(maxRatio)})",
                    $"a stretch shorter than {N(minimum)} s; static when the changed pixel ratio stays at or below {FormatRatio(threshold)}",
                    null,
                    runEnd - runStart + 1,
                    false));
            }

            pairIndex++;
        }

        bool IsStatic(int index)
            => changedRatios[index] <= threshold
               && (coverage[index].ForegroundPixels > 0 || coverage[index + 1].ForegroundPixels > 0);
    }

    private async ValueTask<(IReadOnlyList<SceneCheckFinding> Findings, IReadOnlyList<string> Warnings)> AnalyzeAudioAsync(
        Scene scene,
        double windowStart,
        double windowEnd,
        SceneCheckOptions options,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        CancellationToken cancellationToken)
    {
        var findings = new List<SceneCheckFinding>();
        var warnings = new List<string>();
        TimeRange absoluteWindow = TimeRange.FromRange(
            scene.Start.Value + MediaTime.FromSeconds(windowStart),
            scene.Start.Value + MediaTime.FromSeconds(windowEnd));

        double silenceThresholdDb = double.IsFinite(options.SilenceThresholdDb)
                                    && options.SilenceThresholdDb is >= -120 and <= 0
            ? options.SilenceThresholdDb
            : AudioLoudnessOptions.DefaultSilenceThresholdDb;
        double silenceMinDurationSeconds = double.IsFinite(options.SilenceMinDurationSeconds)
                                            && options.SilenceMinDurationSeconds > 0
            ? options.SilenceMinDurationSeconds
            : AudioLoudnessOptions.DefaultSilenceMinDurationSeconds;
        MediaTime silenceMinimum = MediaTime.FromSeconds(silenceMinDurationSeconds);
        double silenceAmplitude = Math.Pow(10, silenceThresholdDb / 20);

        var missingService = new MissingMediaService(fonts, decoders);
        IReadOnlyList<MissingMedia> missingMedia = await missingService
            .FindMissingAsync(scene, cancellationToken, revalidateExisting: true)
            .ConfigureAwait(false);

        var reportedMissing = new HashSet<(Guid ElementId, string? ObjectId, string Media)>();
        var audioFlaggedElements = new HashSet<(Guid ElementId, string? ObjectId)>();

        foreach (MissingMedia media in missingMedia)
        {
            bool audioMissing = media.Kind == MissingMediaKind.Sound
                                || (media.Kind == MissingMediaKind.Video
                                    && media.References.Any(reference =>
                                        reference.Element is { } element
                                        && SilenceWaveform.HasAnalyzableAudio(element)));
            if (!audioMissing)
            {
                warnings.Add(
                    $"Missing {media.Kind.ToString().ToLowerInvariant()} media '{media.Name}' is not part of the audio checks.");
                continue;
            }

            bool reported = false;
            foreach (MissingMediaReference reference in media.References)
            {
                if (reference.Element is not { } element) continue;
                if (!element.IsEnabled.Value
                    || ignoreIds.Contains(element.Id.Value)
                    || !element.Range.Intersects(absoluteWindow))
                {
                    continue;
                }

                EngineObject? audioObject = FindAudioObject(element, media.ExpectedUri);
                if (audioObject is not null && ignoreIds.Contains(audioObject.Id.Value)) continue;
                string? objectId = audioObject?.Id.Value.ToString();
                string mediaKey = media.ExpectedUri?.AbsoluteUri ?? media.Name;
                if (!reportedMissing.Add((element.Id.Value, objectId, mediaKey))) continue;

                audioFlaggedElements.Add((element.Id.Value, objectId));
                audioFlaggedElements.Add((element.Id.Value, null));
                reported = true;

                TimeRange range = element.Range.Intersect(absoluteWindow);
                findings.Add(new SceneCheckFinding(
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
                    media.ExpectedUri?.LocalPath));
            }

            if (!reported && media.References.All(reference => reference.Element is null))
            {
                warnings.Add($"Missing audio media '{media.Name}' is not referenced by an element.");
            }
        }

        foreach (Element element in scene.Children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!element.IsEnabled.Value
                || ignoreIds.Contains(element.Id.Value)
                || !element.Range.Intersects(absoluteWindow)
                || !SilenceWaveform.HasAnalyzableAudio(element))
            {
                continue;
            }

            EngineObject? audioObject = FindAudioObject(element, expectedUri: null);
            if (audioObject is not null && ignoreIds.Contains(audioObject.Id.Value)) continue;
            string? objectId = audioObject?.Id.Value.ToString();
            if (audioFlaggedElements.Contains((element.Id.Value, objectId))
                || audioFlaggedElements.Contains((element.Id.Value, null)))
            {
                continue;
            }

            int chunkCount = SilenceWaveform.GetChunkCount(element.Range.Duration);
            var chunks = new WaveformChunk[chunkCount];
            Array.Fill(chunks, new WaveformChunk(-1, float.NaN, float.NaN));
            bool receivedAnyChunk = false;
            try
            {
                await foreach (WaveformChunk chunk in SilenceWaveform.GetChunksAsync(
                    fonts,
                    scene,
                    element,
                    chunkCount,
                    cancellationToken,
                    decoders: decoders).ConfigureAwait(false))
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
                findings.Add(new SceneCheckFinding(
                    SceneCheckCodes.AudioMissingOrUnreadable,
                    element.Id.Value.ToString(),
                    objectId,
                    null,
                    null,
                    ToSceneRange(scene, element.Range.Intersect(absoluteWindow), windowStart, windowEnd),
                    "the element's audio could not be read",
                    "a readable audio source within the checked window",
                    null,
                    null,
                    false));
                continue;
            }

            if (!receivedAnyChunk) continue;

            IReadOnlyList<TimeRange> silentRanges = SilenceDetector.Detect(
                chunks,
                element.Range.Duration,
                silenceThresholdDb,
                silenceMinimum,
                padding: MediaTime.Zero);

            double elementStart = scene.ToWindowTime(element.Range.Start).ToSeconds();
            double elementEnd = elementStart + element.Range.Duration.ToSeconds();
            double playedStart = Math.Max(elementStart, windowStart);
            double playedEnd = Math.Min(elementEnd, windowEnd);
            double playedDuration = Math.Max(0, playedEnd - playedStart);
            if (playedDuration <= 0) continue;

            double silentDuration = 0;
            foreach (TimeRange silent in silentRanges)
            {
                double start = Math.Max(playedStart, elementStart + silent.Start.ToSeconds());
                double end = Math.Min(playedEnd, elementStart + silent.End.ToSeconds());
                if (end > start) silentDuration += end - start;
            }

            double binDuration = element.Range.Duration.ToSeconds() / chunks.Length;
            int validChunksInWindow = 0;
            double maxPeak = 0;
            foreach (WaveformChunk chunk in chunks)
            {
                if (!float.IsFinite(chunk.MinValue) || !float.IsFinite(chunk.MaxValue)) continue;
                double start = Math.Max(playedStart, elementStart + (chunk.Index * binDuration));
                double end = Math.Min(playedEnd, elementStart + ((chunk.Index + 1) * binDuration));
                if (end <= start) continue;
                validChunksInWindow++;
                maxPeak = Math.Max(maxPeak, Math.Max(Math.Abs(chunk.MinValue), Math.Abs(chunk.MaxValue)));
            }

            bool mostlySilent = silentDuration / playedDuration >= 0.95;
            bool belowThreshold = validChunksInWindow > 0 && maxPeak <= silenceAmplitude;
            if (playedDuration < silenceMinDurationSeconds - Epsilon || (!mostlySilent && !belowThreshold))
            {
                continue;
            }

            findings.Add(new SceneCheckFinding(
                SceneCheckCodes.AudioClipSilent,
                element.Id.Value.ToString(),
                objectId,
                null,
                null,
                new SceneCheckTimeRange(Round(playedStart), Round(playedEnd)),
                $"silent {N(silentDuration)} s of {N(playedDuration)} s played; peak {FormatPeak(maxPeak)}",
                $"silence at or below {N(silenceThresholdDb)} dBFS for at least {N(silenceMinDurationSeconds)} s",
                null,
                null,
                false,
                $"{Describe(element)} plays a silent part of its audio."));
        }

        return (findings, warnings);
    }

    private static EngineObject? FindAudioObject(Element element, Uri? expectedUri)
    {
        foreach (EngineObject obj in EnumerateAudioObjects(element.Objects))
        {
            if (expectedUri is null || ReferencesUri(obj, expectedUri)) return obj;
        }

        return null;
    }

    private static IEnumerable<EngineObject> EnumerateAudioObjects(IEnumerable<EngineObject> objects)
    {
        foreach (EngineObject obj in objects)
        {
            if (obj is SourceSound or SceneSound) yield return obj;
            IEnumerable<EngineObject> children = obj switch
            {
                SoundGroup group => group.Children,
                _ => []
            };
            foreach (EngineObject child in children)
            {
                foreach (EngineObject nested in EnumerateAudioObjects(new[] { child }))
                {
                    yield return nested;
                }
            }
        }
    }

    private static bool ReferencesUri(EngineObject obj, Uri expectedUri)
    {
        Uri? uri = obj switch
        {
            SourceSound sound => sound.Source.Value?.Uri,
            SceneSound sound => sound.ReferencedScene.Value?.Uri,
            _ => null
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
        if (end < start) end = start;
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

    private static bool IsCjk(char character)
        => character is >= '\u3040' and <= '\u309F'
            or >= '\u30A0' and <= '\u30FF'
            or >= '\u4E00' and <= '\u9FFF'
            or >= '\u3400' and <= '\u4DBF'
            or >= '\uF900' and <= '\uFAFF'
            or >= '\uAC00' and <= '\uD7AF';

    private static string DescribeTextUnits(int cjkCharacters, int words)
    {
        if (cjkCharacters > 0 && words > 0) return $"{cjkCharacters} CJK characters and {words} words";
        if (cjkCharacters > 0) return $"{cjkCharacters} CJK characters";
        if (words > 0) return $"{words} words";
        return "no characters";
    }

    private static string Describe(TextBlock textBlock)
        => string.IsNullOrWhiteSpace(textBlock.Name.Value)
            ? nameof(TextBlock)
            : $"TextBlock '{textBlock.Name.Value}'";

    private static string Describe(Element element)
        => string.IsNullOrWhiteSpace(element.Name.Value)
            ? "the element"
            : $"element '{element.Name.Value}'";

    private static string Describe(MeasuredText text)
        => string.IsNullOrWhiteSpace(text.ObjectName)
            ? nameof(TextBlock)
            : $"TextBlock '{text.ObjectName}'";

    private static string Truncate(string text, int length)
        => text.Length <= length ? text : text[..length] + "...";

    private static bool HasArea(Rect bounds)
        => float.IsFinite(bounds.X)
           && float.IsFinite(bounds.Y)
           && float.IsFinite(bounds.Width)
           && float.IsFinite(bounds.Height)
           && bounds.Width > 0
           && bounds.Height > 0;

    private static double Overflow(Rect bounds, double left, double top, double right, double bottom)
        => Math.Max(
            Math.Max(left - bounds.X, top - bounds.Y),
            Math.Max(bounds.Right - right, bounds.Bottom - bottom));

    private static ObjectBoundsRect ToObjectBoundsRect(Rect bounds)
        => new(
            Round(bounds.X),
            Round(bounds.Y),
            Round(bounds.Right),
            Round(bounds.Bottom),
            Round(bounds.Width),
            Round(bounds.Height));

    private static string FormatRect(Rect bounds)
        => $"({N(bounds.X)}, {N(bounds.Y)})-({N(bounds.Right)}, {N(bounds.Bottom)})";

    private static string FormatRect(double left, double top, double width, double height)
        => $"({N(left)}, {N(top)})-({N(left + width)}, {N(top + height)})";

    private static string FormatPercent(double ratio)
        => (ratio * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";

    private static string FormatRatio(double ratio)
        => ratio.ToString("0.####", CultureInfo.InvariantCulture);

    private static string FormatPeak(double amplitude)
        => amplitude <= 0
            ? "-inf dBFS"
            : N(20 * Math.Log10(amplitude)) + " dBFS";

    private static string N(double value)
        => Round(value).ToString("0.###", CultureInfo.InvariantCulture);

    private static double Round(double value)
        => Math.Round(value, 3, MidpointRounding.AwayFromZero);

    private readonly record struct TextKey(string ElementId, string ObjectId);

    private sealed record VisibleText(TextKey Key, string ElementName, string ObjectName, string Text)
    {
        public string ElementId => Key.ElementId;

        public string ObjectId => Key.ObjectId;
    }

    private sealed record MeasuredText(TextKey Key, string ElementName, string ObjectName, Rect Bounds);

    private readonly record struct FrameCoverage(int ForegroundPixels, int TotalPixels);

    private sealed record SamplePlan(IReadOnlyList<MediaTime> Times, double EffectiveInterval);

    private sealed class SweepResult
    {
        public List<IReadOnlyList<MeasuredText>> Measurements { get; } = [];

        public List<FrameCoverage> Coverage { get; } = [];

        public List<double> ChangedRatios { get; } = [];

        public Dictionary<TextKey, VisibleText> VisibleTexts { get; } = [];

        public List<string> Warnings { get; } = [];
    }

    private sealed class BoundsRun(
        (TextKey Key, string Code) key,
        int firstSample,
        Rect firstBounds,
        double firstOverflow)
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
        MeasuredText second)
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
