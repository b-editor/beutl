using System.Collections.Immutable;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal readonly record struct CutSplitRequest(Element Element, IReadOnlyList<MediaTime> Cuts);

// Candidate times come from source frames, so trimming and speed move them with the clip.
internal sealed class CutDetectionService(
    HistoryManager history,
    EditorConfig configuration,
    DecoderRegistry decoders)
{
    internal static bool CanAnalyze(Scene scene, Element element)
        => scene.Children.Contains(element)
           && !scene.IsElementLocked(element)
           && element.Length.Value > MediaTime.Zero
           && FindVideo(element) is not null;

    // Detect only constant mappings. Animated speed, source switches and time controllers would
    // need a scene-time evaluation on the document thread, which the background decode must not do.
    internal static SourceVideo? FindVideo(Element element)
    {
        if (HasEnabledTimeController(element)) return null;
        // A disabled video is hidden, so its cuts would not match what the element shows.
        return element.Objects.OfType<SourceVideo>().FirstOrDefault(video =>
            video.IsEnabled.Value
            && video.Source.Value is { HasUri: true } source
            && source.Uri.IsFile
            && video.Speed.Value > 0
            && IsConstant(video.Source)
            && IsConstant(video.Speed)
            && IsConstant(video.OffsetPosition)
            && IsConstant(video.IsLoop));
    }

    // Any enabled controller in the element can retime the video, including one nested in a group.
    internal static bool HasEnabledTimeController(Element element)
        => element.Objects.Any(ContainsEnabledTimeController);

    private static bool ContainsEnabledTimeController(EngineObject obj)
    {
        if (!obj.IsEnabled.Value) return false;
        return obj switch
        {
            DrawableTimeController => true,
            INestedInputs container => container.NestedInputs.Any(ContainsEnabledTimeController),
            _ => false,
        };
    }

    internal static bool IsConstant(IProperty property)
        => property is not IExpressionProperty { HasExpression: true }
           && property.GetKeyFrameAnimation() is not { KeyFrames.Count: > 0 };

    internal async Task<CutDetectionResult> AnalyzeAsync(Scene scene, Element element, CancellationToken cancellationToken,
        IProgress<int>? progress = null, TimeRange? window = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VideoCapture capture = Capture(scene, element, window) ?? throw new InvalidOperationException(Strings.CutDetection_NoVideo);
        return await new CutAnalyzer(decoders).AnalyzeClipAsync(capture, cancellationToken, progress)
            .ConfigureAwait(false);
    }

    // Scene lookups and property reads happen on the calling thread; only decoding reads the file.
    internal static VideoCapture? Capture(Scene scene, Element element, TimeRange? window = null)
    {
        SourceVideo? video = FindVideo(element);
        if (video?.Source.Value is not { HasUri: true } source || !source.Uri.IsFile)
            return null;

        TimeRange range = element.Range;
        MediaTime offset = video.OffsetPosition.Value;
        if (window is { } requested)
        {
            TimeRange overlap = range.Intersect(requested);
            if (overlap.Duration <= MediaTime.Zero) return null;
            // Detection needs a whole frame on each side of a cut, so a window edge inside a frame takes in that frame.
            Rational rate = scene.GetFrameRate();
            range = range.Intersect(TimeRange.FromRange(
                overlap.Start.RoundToFrame(rate, MidpointRounding.ToNegativeInfinity),
                overlap.End.RoundToFrame(rate, MidpointRounding.ToPositiveInfinity)));
            double speed = video.Speed.Value / 100f;
            MediaTime shift = new((long)Math.Round((range.Start - element.Start.Value).Flicks * speed,
                MidpointRounding.AwayFromZero));
            offset += shift;
        }
        if (range.Duration <= MediaTime.Zero) return null;
        return new VideoCapture(
            source.Uri.LocalPath,
            range,
            offset,
            video.Speed.Value / 100f,
            video.IsLoop.Value,
            video.GetDeinterlaceOptions(),
            scene.GetFrameRate());
    }

    // The caller owns the document thread. Returns false when there is nothing to cut.
    internal bool ApplySplit(Scene scene, Element element, IReadOnlyList<MediaTime> cuts, bool includeLinked,
        CancellationToken cancellationToken = default)
        => ApplySplit(scene, [new CutSplitRequest(element, cuts)], includeLinked, cancellationToken);

    // All requests are one step of the history. Linked elements are cut together, at what was found in each of them.
    internal bool ApplySplit(Scene scene, IReadOnlyList<CutSplitRequest> requests, bool includeLinked,
        CancellationToken cancellationToken = default)
    {
        var plans = new List<(Element[] Originals, MediaTime[] Cuts)>();
        foreach (var linked in requests.GroupBy(request =>
            includeLinked && scene.FindGroup(request.Element.Id.Value) is { } group ? group : (object)request.Element))
        {
            if (!TryResolveTargets(scene, linked.First().Element, includeLinked, out Element[] originals)) continue;
            if (originals.Any(scene.IsElementLocked)) throw new InvalidOperationException(Strings.CutDetection_LockedLinked);

            MediaTime[] applicable = linked.SelectMany(static request => request.Cuts)
                .Where(cut => originals.Any(target => ElementStructureService.LeavesAFrameOnEachSide(scene, target, cut)))
                .Distinct()
                .OrderDescending()
                .ToArray();
            if (applicable.Length > 0) plans.Add((originals, applicable));
        }

        if (plans.Count == 0) return false;

        bool changed = false;
        history.ExecuteInTransaction(() =>
        {
            foreach ((Element[] originals, MediaTime[] applicable) in plans)
            {
                foreach (MediaTime cut in applicable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Descending cuts only touch the original left pieces, never the added right pieces.
                    Element[] targets = originals.Where(target => target.Start.Value < cut && cut < target.Range.End)
                        .ToArray();
                    if (targets.Length == 0) continue;
                    var split = ElementStructureService.SplitCore(scene, targets, cut, decoders,
                        autoAdjustDuration: configuration.AutoAdjustSceneDuration.Value);
                    if (split.Count != targets.Length) throw new InvalidOperationException(Strings.CutDetection_ShortSegment);
                    changed = true;
                }
            }
        }, CommandNames.AutoSplitByCuts, cancellationToken: cancellationToken);
        return changed;
    }

    internal int AddMarkers(Scene scene, IReadOnlyList<MediaTime> cuts, CancellationToken cancellationToken = default)
    {
        Rational rate = scene.GetFrameRate();
        // A marker pinned to a point on the picture is a note, not a cut, so a cut on its frame still gets one.
        var existing = scene.Markers.Where(marker => !marker.IsPinned)
            .Select(marker => marker.Time.Value.RoundToFrame(rate, MidpointRounding.AwayFromZero))
            .ToHashSet();
        MediaTime[] markers = cuts
            .Select(cut => cut.RoundToFrame(rate, MidpointRounding.AwayFromZero))
            .Where(time => existing.Add(time))
            .Order()
            .ToArray();
        if (markers.Length == 0) return 0;

        // One history entry for all markers, so one undo removes the whole detection pass.
        history.ExecuteInTransaction(() =>
        {
            foreach (MediaTime time in markers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scene.Markers.Add(new SceneMarker(time, Strings.CutDetection_MarkerName));
            }
        }, CommandNames.AddMarker, cancellationToken: cancellationToken);
        return markers.Length;
    }

    private static bool TryResolveTargets(Scene scene, Element element, bool includeLinked, out Element[] originals)
    {
        originals = [];
        if (!scene.Children.Contains(element) || scene.Uri == null) return false;

        ImmutableHashSet<Guid>? linked = includeLinked ? scene.FindGroup(element.Id.Value) : null;
        originals = linked == null ? [element] : scene.Children.Where(e => linked.Contains(e.Id.Value)).ToArray();
        return true;
    }
}

internal sealed class CutDetectionResult(
    IReadOnlyList<CutFrameScore> frames,
    TimeRange clipRange,
    Rational sceneFrameRate)
{
    public IReadOnlyList<CutFrameScore> Frames { get; } = frames;
    public TimeRange ClipRange { get; } = clipRange;
    public Rational SceneFrameRate { get; } = sceneFrameRate;
    public Rational SourceFrameRate { get; init; }
    public MediaTime SourceDuration { get; init; }
    public int SampleStride { get; init; } = 1;

    // Re-filters the stored scores, so changing a slider never decodes the clip again.
    // The stretches between the analyzed range's ends and the cuts.
    public IReadOnlyList<TimeRange> GetShots(double threshold, MediaTime minimumInterval)
    {
        IReadOnlyList<MediaTime> cuts = GetCuts(threshold, minimumInterval);
        var shots = new List<TimeRange>(cuts.Count + 1);
        MediaTime start = ClipRange.Start;
        foreach (MediaTime cut in cuts)
        {
            shots.Add(TimeRange.FromRange(start, cut));
            start = cut;
        }

        shots.Add(TimeRange.FromRange(start, ClipRange.End));
        return shots;
    }

    public IReadOnlyList<MediaTime> GetCuts(double threshold, MediaTime minimumInterval)
        => CutDetector.Detect(Frames, ClipRange, SceneFrameRate, threshold, minimumInterval);

    public IReadOnlyList<CutFrameScore> GetScoredCuts(double threshold, MediaTime minimumInterval)
        => CutDetector.DetectScored(Frames, ClipRange, SceneFrameRate, threshold, minimumInterval);
}
