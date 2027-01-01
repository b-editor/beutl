using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed partial class ElementResizeService : IElementResizeService
{
    private readonly HistoryManager _historyManager;
    private readonly DecoderRegistry _decoders;
    private readonly EditorConfig _configuration;

    public ElementResizeService(HistoryManager historyManager, EditorConfig configuration, DecoderRegistry decoders)
    {
        _configuration = configuration;
        _decoders = decoders;
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    public void Resize(Scene scene, IReadOnlyList<ElementResizeRequest> requests, bool ripple = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(requests);

        if (ApplyResize(scene, requests, ripple))
        {
            _historyManager.CommitUnlessJoined(CommandNames.MoveElement);
        }
    }

    public bool ResizeToOriginalDuration(Scene scene, Element element, bool ripple = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(element);
        return ResizeToOriginalDuration(scene, [element], ripple);
    }

    public bool ResizeToOriginalDuration(Scene scene, IReadOnlyList<Element> elements, bool ripple = false)
    {
        Element[] ordered = OrderForOriginalDuration(scene, elements);

        // Each request is made just before it is applied, so it starts where an earlier ripple left the
        // clip, and one commit records every element, as Resize does for its requests.
        bool resized = false;
        foreach (Element element in ordered)
        {
            if (CreateOriginalDurationRequest(scene, element, ripple) is { } request)
            {
                resized |= ApplyResize(scene, [request], ripple);
            }
        }

        if (resized)
        {
            _historyManager.CommitUnlessJoined(CommandNames.MoveElement);
        }

        return resized;
    }

    // Latest first: growing a clip never moves the selected clips before it, and with ripple an earlier
    // clip's growth then shifts the later ones, which already have their new length.
    private static Element[] OrderForOriginalDuration(Scene scene, IReadOnlyList<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        foreach (Element element in elements)
        {
            ArgumentNullException.ThrowIfNull(element, nameof(elements));
        }

        return [.. elements.Distinct().OrderByDescending(element => element.Start.Value)];
    }

    private ElementResizeRequest? CreateOriginalDurationRequest(Scene scene, Element element, bool ripple)
    {
        if (scene.IsElementLocked(element)
            || SlippableMedia.GetOriginalDuration(element, _decoders) is not { } originalDuration)
        {
            return null;
        }

        MediaTime duration = originalDuration.RoundToFrame(scene.GetFrameRate(), MidpointRounding.ToNegativeInfinity);
        if (!ripple && element.GetAfter(element.ZIndex.Value, element.Range.End) is { } after)
        {
            MediaTime delta = after.Start.Value - element.Start.Value;
            if (delta < duration)
            {
                duration = delta;
            }
        }

        return new ElementResizeRequest(element, element.Start.Value, duration, element.ZIndex.Value) { ClampToSource = true };
    }

    private bool ApplyResize(Scene scene, IReadOnlyList<ElementResizeRequest> requests, bool ripple)
    {
        var (prepared, rippleRanges) = PrepareResize(scene, requests, ripple);
        if (prepared.Length == 0) return false;

        GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, prepared.Select(request => request.Element));
        if (rippleRanges != null)
        {
            ResizeWithRipple(scene, prepared, rippleRanges);
        }
        else
        {
            foreach (ElementResizeRequest req in prepared)
            {
                scene.MoveChild(req.ZIndex, req.NewStart, req.NewLength, req.Element, _configuration.AutoAdjustSceneDuration.Value);
            }
        }

        boxes?.Apply();
        return true;
    }

    // Roll and slide move the cut while keeping the source in place. A resize moves the source with the edge.
    private void KeepPictures(Element element, MediaTime delta, BackMedia media)
    {
        SlippableMedia.KeepPlayingOn(media.Targets.Concat(media.Followers), delta);
        if (element.UncutLength.Value > MediaTime.Zero) element.UncutOffset.Value += delta;
        AdjustHistoryAtCut(element, delta, media);
    }

    private void AdjustHistoryAtCut(Element element, MediaTime delta, BackMedia before)
    {
        var owned = ElementStructureService.OwnedSplittables(element, withSceneInputs: true);
        // The uncut end stays in place on the element's clock, on which the start moved by delta.
        foreach (var effect in owned.OfType<IUncutEndInput>()) effect.MoveStartKeepingUncutEnd(delta);
        var remaining = owned.OfType<IContinuedInput>().Where(e => e.ContinuedDuration.Value != MediaTime.Zero).ToHashSet();
        if (remaining.Count == 0) return;

        var after = ElementStructureService.CollectSplitTargets(element, owned, null, _decoders);
        foreach (var target in before.Targets.Concat(before.Followers))
        {
            if (target.Offset.GetOwnerObject() is not ISplittable source) continue;
            // The sound that a visualizer holds plays on the visualizer's clock.
            Drawable? drawable = source is Sound sound ? sound.FindHierarchicalParent<AudioVisualizerDrawable>() : source as Drawable;
            if (drawable != null && after.TryGetValue(source, out var current) && target.IsMappingSupported && current.IsMappingSupported
                && target.AtMoment(delta) is { } cut && current.AtMoment(MediaTime.Zero) is { } start)
            {
                MediaTime shift = cut.ContextTime(delta) - start.ContextTime(MediaTime.Zero);
                if (drawable is IContinuedInput input && remaining.Remove(input)) input.MoveCut(shift);
                Adjust(drawable.FilterEffect.Value, shift);
            }
        }

        foreach (var effect in remaining) effect.MoveCut(delta);

        void Adjust(FilterEffect? effect, MediaTime shift)
        {
            if (effect is IContinuedInput input && remaining.Remove(input)) input.MoveCut(shift);
            if (effect != null)
                foreach (var child in effect.GetNestedEffects()) Adjust(child, shift);
        }
    }

    internal (TimeRange Range, int Layer) PreviewResize(Scene scene, IReadOnlyList<ElementResizeRequest> requests,
        bool ripple, Element element, IReadOnlyDictionary<Element, SlippableMedia.ResizeConstraints>? cachedConstraints = null)
    {
        var (prepared, rippleRanges) = PrepareResize(scene, requests, ripple, cachedConstraints);
        var result = (element.Range, element.ZIndex.Value);
        if (rippleRanges != null)
        {
            return rippleRanges.TryGetValue(element, out TimeRange range)
                ? (range, prepared.Last(req => req.Element == element).ZIndex)
                : result;
        }

        // Ordinary resizes run in request order, so later requests see the earlier placements.
        Dictionary<Element, (TimeRange Range, int Layer)>? priorPlacements = prepared.Length > 1 ? [] : null;
        foreach (ElementResizeRequest req in prepared)
        {
            if (Scene.ResolveChildMoveStart(req.ZIndex, req.NewStart, req.NewLength, req.Element, priorPlacements) is not { } start)
                continue;

            var placement = (new TimeRange(start, req.NewLength), req.ZIndex);
            if (priorPlacements != null) priorPlacements[req.Element] = placement;
            if (req.Element == element) result = placement;
        }

        return result;
    }

    private (ElementResizeRequest[] Requests, Dictionary<Element, TimeRange>? RippleRanges) PrepareResize(
        Scene scene, IReadOnlyList<ElementResizeRequest> requests, bool ripple,
        IReadOnlyDictionary<Element, SlippableMedia.ResizeConstraints>? cachedConstraints = null)
    {
        if (requests.Count == 0) return ([], null);

        // Drop locked targets here, at the single mutation boundary the UI submits to: a clip or its
        // layer may have been locked mid-drag, after the press-time guard already staged the request.
        requests = requests.Where(r => !scene.IsElementLocked(r.Element)).ToArray();
        if (requests.Count == 0) return ([], null);

        // Sub-frame original durations and pixel rounding can submit zero length from async UI handlers.
        MediaTime minLength = GetMinimumLength(scene);
        requests = NormalizeRequests(requests, ripple, minLength);
        ResizePeerGroup[] peerGroups = CreatePeerGroups(requests);
        var mediaConstraints = new Dictionary<Element, SlippableMedia.ResizeConstraints>();
        requests = ClampToMedia(requests, peerGroups, mediaConstraints, minLength, cachedConstraints);
        ElementResizeRequest[] prepared = ClampSharedResizeEdges(scene, requests, peerGroups, mediaConstraints);
        return (prepared, ripple ? ResolveRippleRanges(scene, prepared, peerGroups, mediaConstraints, minLength) : null);
    }

    // One frame, but never empty: at a rate of more than a frame a flick, a frame rounds to zero.
    private static MediaTime GetMinimumLength(Scene scene)
    {
        MediaTime frame = MediaTime.FromFrames(1, scene.GetFrameRate());
        return frame > MediaTime.Zero ? frame : new MediaTime(1);
    }

    private static ResizePeerGroup[] CreatePeerGroups(IReadOnlyList<ElementResizeRequest> requests)
        => requests.Select(req => (Request: req, Edge: GetResizeEdge(req)))
            .Where(entry => entry.Edge.HasValue)
            .GroupBy(entry => entry.Edge!.Value)
            .Select(group => new ResizePeerGroup(group.Key.LeftEdge, group.Select(entry => entry.Request.Element).ToHashSet()))
            .ToArray();

    private ElementResizeRequest[] ClampToMedia(IReadOnlyList<ElementResizeRequest> requests,
        ResizePeerGroup[] peerGroups, Dictionary<Element, SlippableMedia.ResizeConstraints> mediaConstraints,
        MediaTime minLength, IReadOnlyDictionary<Element, SlippableMedia.ResizeConstraints>? cachedConstraints)
        => requests.Select(req =>
        {
            if (req.ClampToSource || req.NewLength != req.Element.Length.Value
                && _configuration.ClampResizeToOriginalLength.Value)
            {
                var peers = peerGroups.FirstOrDefault(group => group.Elements.Contains(req.Element))?.Elements;
                var constraints = cachedConstraints != null && peers?.SetEquals(cachedConstraints.Keys) == true
                    ? cachedConstraints[req.Element]
                    : SlippableMedia.CreateResizeConstraints(req.Element, _decoders, peers);
                mediaConstraints[req.Element] = constraints;
                return ClampMedia(req, constraints, minLength);
            }
            return req;
        }).ToArray();

    private static Dictionary<Element, TimeRange> ResolveRippleRanges(Scene scene, IReadOnlyList<ElementResizeRequest> requests,
        ResizePeerGroup[] peerGroups, Dictionary<Element, SlippableMedia.ResizeConstraints> mediaConstraints,
        MediaTime minLength)
    {
        var clamped = new Dictionary<Element, TimeRange>(requests.Count);
        var resizedSet = new HashSet<Element>(requests.Select(r => r.Element));
        foreach (ElementResizeRequest req in requests)
        {
            // Clamp computed against pre-mutation state so the write loop applies a floor-safe start.
            (MediaTime start, MediaTime length) = ClampRippleStart(scene, req, resizedSet, minLength);
            length = ClampRippleEnd(scene, req, start, length, resizedSet);
            if (mediaConstraints.TryGetValue(req.Element, out var constraints))
            {
                // Barrier clamping can select an unsafe intermediate loop period.
                // Recheck the final geometry, moving towards the original edge so
                // source clamping cannot cross the locked barrier again.
                ElementResizeRequest final = ClampMedia(req with { NewStart = start, NewLength = length }, constraints, minLength);
                start = final.NewStart;
                length = final.NewLength;
            }
            clamped[req.Element] = new TimeRange(start, length);
        }
        var finalRequests = requests.Select(req => req with
        {
            NewStart = clamped[req.Element].Start,
            NewLength = clamped[req.Element].Duration
        }).ToArray();
        foreach (ElementResizeRequest req in ClampSharedResizeEdges(scene, finalRequests, peerGroups, mediaConstraints))
            clamped[req.Element] = new TimeRange(req.NewStart, req.NewLength);

        return clamped;
    }

    private void ResizeWithRipple(Scene scene, IReadOnlyList<ElementResizeRequest> requests,
        Dictionary<Element, TimeRange> clamped)
    {
        bool autoAdjustSceneDuration = _configuration.AutoAdjustSceneDuration.Value;
        var oldBounds = new Dictionary<Element, (int ZIndex, MediaTime Start, MediaTime End)>(requests.Count);
        foreach (ElementResizeRequest req in requests)
            oldBounds[req.Element] = (req.Element.ZIndex.Value, req.Element.Start.Value, req.Element.Range.End);

        // MoveChild reverts on follower overlap; ripple needs that overlap, and direct
        // writes are still CoreObjectOperationObserver-recorded for undo.
        foreach (ElementResizeRequest req in requests)
        {
            TimeRange range = clamped[req.Element];
            req.Element.ZIndex.Value = req.ZIndex;
            req.Element.Start.Value = range.Start;
            req.Element.Length.Value = range.Duration;
        }

        // When overlapping clips share an edge on a layer, the outermost new edge determines
        // how far to shift neighbours, including when the clips clamp to different positions.
        var rippleEnds = new Dictionary<(int Layer, MediaTime Edge), MediaTime>();
        var rippleStarts = new Dictionary<(int Layer, MediaTime Edge), MediaTime>();
        foreach (ElementResizeRequest req in requests)
        {
            (int oldZ, MediaTime oldStart, MediaTime oldEnd) = oldBounds[req.Element];
            if (req.Element.ZIndex.Value != oldZ) continue;

            TimeRange range = req.Element.Range;
            foreach (int layer in RippleHelper.GetLayers(scene, req.Element))
            {
                // What is in the part cut off a group stays, so nothing closes up over it on its layer.
                bool endIsFree = layer == oldZ || range.End >= oldEnd
                                 || !scene.ElementIndex.Intersects(layer, TimeRange.FromRange(range.End, oldEnd));
                bool startIsFree = layer == oldZ || range.Start <= oldStart
                                   || !scene.ElementIndex.Intersects(layer, TimeRange.FromRange(oldStart, range.Start));
                if (endIsFree && (!rippleEnds.TryGetValue((layer, oldEnd), out MediaTime end) || range.End > end))
                    rippleEnds[(layer, oldEnd)] = range.End;
                if (startIsFree && (!rippleStarts.TryGetValue((layer, oldStart), out MediaTime start) || range.Start < start))
                    rippleStarts[(layer, oldStart)] = range.Start;
            }
        }

        Element[] resized = requests.Select(r => r.Element).ToArray();
        foreach (ElementResizeRequest req in requests)
        {
            (int oldZ, MediaTime oldStart, MediaTime oldEnd) = oldBounds[req.Element];
            if (req.Element.ZIndex.Value != oldZ) continue;

            // Consume each shared edge once while keeping the request order for distinct edges.
            int[] layers = [.. RippleHelper.GetLayers(scene, req.Element)];
            // A group's edge is on all of its layers, which shift together.
            foreach (var step in layers.GroupBy(layer => rippleEnds.Remove((layer, oldEnd), out MediaTime end) ? end : oldEnd))
                RippleHelper.ShiftAfter(scene, step, oldEnd, step.Key - oldEnd, resized);
            foreach (var step in layers.GroupBy(layer => rippleStarts.Remove((layer, oldStart), out MediaTime start) ? start : oldStart))
                RippleHelper.ShiftBefore(scene, step, oldStart, step.Key - oldStart, resized);
        }

        if (autoAdjustSceneDuration)
        {
            ExtendSceneDurationToIncludeChildren(scene);
        }
    }

    private sealed record ResizePeerGroup(bool LeftEdge, HashSet<Element> Elements);

    private static bool IsLeftEdgeResize(ElementResizeRequest request)
        => request.NewStart != request.Element.Start.Value && request.NewStart + request.NewLength == request.Element.Range.End;

    private static (bool LeftEdge, MediaTime Before, MediaTime After)? GetResizeEdge(ElementResizeRequest request)
    {
        Element element = request.Element;
        if (IsLeftEdgeResize(request))
            return (true, element.Start.Value, request.NewStart);
        if (request.NewStart == element.Start.Value && request.NewLength != element.Length.Value)
            return (false, element.Range.End, request.NewStart + request.NewLength);
        return null;
    }

    private static ElementResizeRequest[] ClampSharedResizeEdges(Scene scene, IReadOnlyList<ElementResizeRequest> requests,
        IReadOnlyList<ResizePeerGroup> groups, Dictionary<Element, SlippableMedia.ResizeConstraints> constraints)
    {
        ElementResizeRequest[] result = requests.ToArray();
        foreach (ResizePeerGroup group in groups)
        {
            bool sharesClock = group.Elements.Any(element => constraints.GetValueOrDefault(element)?.HasSharedClock == true);
            foreach (HashSet<Element> joined in TrimGroupCollector.CollectJoined(scene, group.Elements, sharesClock))
            {
                var limits = joined.Select(element => constraints.GetValueOrDefault(element))
                    .OfType<SlippableMedia.ResizeConstraints>().ToArray();
                int[] indices = Enumerable.Range(0, result.Length).Where(i => joined.Contains(result[i].Element)).ToArray();
                MediaTime delta = indices.Select(i => group.LeftEdge
                        ? result[i].NewStart - result[i].Element.Start.Value
                        : result[i].NewLength - result[i].Element.Length.Value)
                    .MinBy(value => Math.Abs(value.Flicks));
                delta = SlippableMedia.ClampSharedResizeDelta(limits, delta, group.LeftEdge);
                foreach (int i in indices)
                {
                    Element element = result[i].Element;
                    result[i] = group.LeftEdge
                        ? result[i] with { NewStart = element.Start.Value + delta, NewLength = element.Length.Value - delta }
                        : result[i] with { NewLength = element.Length.Value + delta };
                }
            }
        }

        return result;
    }

    private static void ExtendSceneDurationToIncludeChildren(Scene scene)
    {
        MediaTime sceneEnd = scene.Start.Value + scene.Duration.Value;
        foreach (Element child in scene.Children)
        {
            if (sceneEnd < child.Range.End)
            {
                sceneEnd = child.Range.End;
            }
        }

        scene.Duration.Value = sceneEnd - scene.Start.Value;
    }

    private static ElementResizeRequest ClampMedia(ElementResizeRequest req,
        SlippableMedia.ResizeConstraints constraints, MediaTime minLength)
    {
        if (IsLeftEdgeResize(req))
        {
            MediaTime start = constraints.ClampStart(req.NewStart);
            return req with { NewStart = start, NewLength = req.Element.Range.End - start };
        }
        MediaTime length = constraints.ClampLength(req.NewLength, req.NewStart);
        return req with { NewLength = length < minLength ? minLength : length };
    }

    private static ElementResizeRequest[] NormalizeRequests(IReadOnlyList<ElementResizeRequest> requests, bool ripple, MediaTime minLength)
    {
        var normalized = new ElementResizeRequest[requests.Count];
        for (int i = 0; i < requests.Count; i++)
        {
            ElementResizeRequest req = requests[i];
            MediaTime start = req.NewStart < MediaTime.Zero ? MediaTime.Zero : req.NewStart;
            MediaTime length = req.NewLength;
            if (ripple && req.NewStart < MediaTime.Zero && length > MediaTime.Zero)
            {
                // Preserve the requested end so clamping a left-edge drag does not ripple followers.
                length += req.NewStart;
            }

            if (length < minLength)
            {
                // A changed start with the original end identifies a fixed-right-edge resize.
                MediaTime end = req.Element.Range.End;
                if (req.NewStart >= MediaTime.Zero && req.NewStart != req.Element.Start.Value
                    && req.NewLength == end - req.NewStart)
                {
                    start = end > minLength ? end - minLength : MediaTime.Zero;
                }

                length = minLength;
            }
            normalized[i] = req with { NewStart = start, NewLength = length };
        }

        return normalized;
    }

    // Limits a same-layer left-edge grow so the rigid ripple shift cannot push any upstream element
    // below zero or onto a locked clip, keeping the requested end. Clamps rather than throws: UI
    // callers run on an async-void pointer path, and frame rounding at submission can dip below the
    // preview floor.
    private static (MediaTime Start, MediaTime Length) ClampRippleStart(
        Scene scene, ElementResizeRequest req, IReadOnlyCollection<Element> resized, MediaTime minLength)
    {
        if (req.ZIndex != req.Element.ZIndex.Value) return (req.NewStart, req.NewLength);

        MediaTime startDelta = req.NewStart - req.Element.Start.Value;
        if (startDelta >= MediaTime.Zero) return (req.NewStart, req.NewLength);

        // Collect the locked-element ends of each layer that shifts once and sort them; a locked element is an
        // immovable barrier the upstream shift cannot cross, so each element's floor is one binary search.
        Dictionary<int, List<MediaTime>> lockedEnds =
            RippleHelper.GetLayers(scene, req.Element).ToDictionary(layer => layer, _ => new List<MediaTime>());
        foreach (Element e in scene.Children)
        {
            if (lockedEnds.TryGetValue(e.ZIndex.Value, out List<MediaTime>? ends) && scene.IsElementLocked(e)) ends.Add(e.Range.End);
        }

        foreach (List<MediaTime> ends in lockedEnds.Values)
            ends.Sort();

        // Every upstream clip shifts left by the same delta, so the grow is bounded by the tightest
        // room: each clip can move left only to the timeline start or the end of the nearest locked
        // clip in front of it (locked clips are immovable and must not be overlapped). Seed the bound
        // with the resized clip's own room so its left edge is clamped even with no free upstream clip.
        MediaTime maxGrow = req.Element.Start.Value
                            - NearestLockedEndAtOrBefore(lockedEnds[req.Element.ZIndex.Value], req.Element.Start.Value);
        foreach (Element e in scene.Children)
        {
            if (!lockedEnds.TryGetValue(e.ZIndex.Value, out List<MediaTime>? ends) || resized.Contains(e)
                || scene.IsElementLocked(e) || e.Range.End > req.Element.Start.Value)
            {
                continue;
            }

            MediaTime room = e.Start.Value - NearestLockedEndAtOrBefore(ends, e.Start.Value);
            if (room < maxGrow) maxGrow = room;
        }

        if (startDelta >= -maxGrow)
        {
            return (req.NewStart, req.NewLength);
        }

        MediaTime clampedStart = req.Element.Start.Value - maxGrow;
        MediaTime clampedLength = req.NewStart + req.NewLength - clampedStart;
        // If the requested end is too close to or before the barrier, keep a positive minimum.
        if (clampedLength < minLength) clampedLength = minLength;

        return (clampedStart, clampedLength);
    }

    // Largest end in the sorted list that is at or before start, or zero (the timeline floor) when
    // none qualifies.
    private static MediaTime NearestLockedEndAtOrBefore(List<MediaTime> sortedEnds, MediaTime start)
    {
        int lo = 0, hi = sortedEnds.Count - 1;
        MediaTime floor = MediaTime.Zero;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if (sortedEnds[mid] <= start)
            {
                floor = sortedEnds[mid];
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return floor;
    }

    // Limits a same-layer right-edge grow so the ripple shift cannot push any follower onto a
    // locked follower, which stays anchored. The rightmost non-locked follower before the lock
    // hits it first, so the growing run may only advance until that element touches the lock. On its
    // own layer the element itself can touch it too; on the layers a group holds, only followers can.
    private static MediaTime ClampRippleEnd(
        Scene scene, ElementResizeRequest req, MediaTime start, MediaTime length, IReadOnlyCollection<Element> resized)
    {
        if (req.ZIndex != req.Element.ZIndex.Value) return length;

        MediaTime oldEnd = req.Element.Range.End;
        MediaTime newEnd = start + length;
        if (newEnd <= oldEnd) return length;

        HashSet<int> layers = [.. RippleHelper.GetLayers(scene, req.Element)];
        var lockStarts = new Dictionary<int, MediaTime>();
        foreach (Element e in scene.Children)
        {
            if (!layers.Contains(e.ZIndex.Value) || e.Start.Value < oldEnd || !scene.IsElementLocked(e)) continue;
            if (!lockStarts.TryGetValue(e.ZIndex.Value, out MediaTime cur) || e.Start.Value < cur)
                lockStarts[e.ZIndex.Value] = e.Start.Value;
        }

        if (lockStarts.Count == 0) return length;

        var blockingEnds = new Dictionary<int, MediaTime> { [req.Element.ZIndex.Value] = oldEnd };
        foreach (Element e in scene.Children)
        {
            if (lockStarts.TryGetValue(e.ZIndex.Value, out MediaTime lockStart) && !scene.IsElementLocked(e) && !resized.Contains(e)
                && e.Start.Value >= oldEnd && e.Start.Value < lockStart
                && (!blockingEnds.TryGetValue(e.ZIndex.Value, out MediaTime blockingEnd) || e.Range.End > blockingEnd))
            {
                blockingEnds[e.ZIndex.Value] = e.Range.End;
            }
        }

        MediaTime maxEnd = newEnd;
        foreach ((int layer, MediaTime lockStart) in lockStarts)
        {
            if (blockingEnds.TryGetValue(layer, out MediaTime blockingEnd) && oldEnd + (lockStart - blockingEnd) is var end && end < maxEnd)
                maxEnd = end;
        }

        if (newEnd <= maxEnd) return length;

        MediaTime clampedEnd = maxEnd > oldEnd ? maxEnd : oldEnd;
        // A start past the clamp point (e.g. the element also moved right onto the lock) would make
        // the clamped length non-positive and corrupt the range; leave the length to the caller's
        // move validation instead of forcing a bad value here.
        MediaTime clampedLength = clampedEnd - start;
        return clampedLength > MediaTime.Zero ? clampedLength : length;
    }
}
