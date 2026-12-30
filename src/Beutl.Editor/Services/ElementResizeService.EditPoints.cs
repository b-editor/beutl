using Beutl.Configuration;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed partial class ElementResizeService
{
    // Moves an edit point as far as its media and the elements beside it allow, without a commit of its own, so that several
    // moves can become one step of the history. Returns how far it went.
    internal MediaTime ApplyEditPointMove(Scene scene, EditPoint point, EditPointParts parts, MediaTime delta, bool ripple)
    {
        if (parts.Locked is not null || delta == MediaTime.Zero) return MediaTime.Zero;
        if (point.Side == EditPointSide.Both) return ApplyRoll(scene, parts.Pairs, delta);
        if (IsStartTrimInPlace(point)) return ApplyStartTrim(scene, point.Element, delta);

        // What is linked with it does not come along, and would no longer fit what ripple moves.
        ripple &= !point.IsAlone;
        bool atStart = point.Side == EditPointSide.Start;
        if (!ripple)
        {
            foreach (Element edge in parts.Edges)
                delta = ClampToNeighbor(edge, atStart, delta);
        }

        delta = ClampToFrame(scene, parts.Edges, atStart, delta);
        delta = ClampTogether(scene, parts.Edges, atStart, delta, ripple);
        if (delta == MediaTime.Zero) return MediaTime.Zero;

        MediaTime before = point.Time;
        ApplyResize(scene, CreateEdgeRequests(parts.Edges, atStart, delta), ripple);
        return point.Time - before;
    }

    private static ElementResizeRequest[] CreateEdgeRequests(IReadOnlyList<Element> edges, bool atStart, MediaTime delta)
        => [.. edges.Select(edge => atStart
            ? new ElementResizeRequest(edge, edge.Start.Value + delta, edge.Length.Value - delta, edge.ZIndex.Value)
            : new ElementResizeRequest(edge, edge.Start.Value, edge.Length.Value + delta, edge.ZIndex.Value))];

    // A resize stops each element where its own media end. Linked edges go as far as the first that stops, or they would no longer
    // be at one time, which is what makes them one point.
    private MediaTime ClampTogether(Scene scene, IReadOnlyList<Element> edges, bool atStart, MediaTime delta, bool ripple)
    {
        // Where media loop, less can be too much for another element, so it takes more than one look.
        for (int i = 0; edges.Count > 1 && delta != MediaTime.Zero; i++)
        {
            var (prepared, rippleRanges) = PrepareResize(scene, CreateEdgeRequests(edges, atStart, delta), ripple);
            MediaTime reached = prepared.Select(request =>
                {
                    TimeRange range = rippleRanges?[request.Element] ?? new TimeRange(request.NewStart, request.NewLength);
                    return atStart ? range.Start - request.Element.Start.Value : range.End - request.Element.Range.End;
                })
                .MinBy(moved => Math.Abs(moved.Flicks));
            if (reached == delta) break;

            delta = i < 8 ? reached : MediaTime.Zero;
        }

        return delta;
    }

    // The start of an element whose linked elements stay moves like the cut of a roll, with its media in place. The media would
    // otherwise move with the edge, and the sound would no longer fit the picture.
    internal static bool IsStartTrimInPlace(EditPoint point) => point is { Side: EditPointSide.Start, IsAlone: true };

    internal bool TrimStart(Scene scene, Element element, MediaTime delta)
    {
        if (ApplyStartTrim(scene, element, delta) == MediaTime.Zero) return false;

        _historyManager.CommitUnlessJoined(CommandNames.MoveElement);
        return true;
    }

    private MediaTime ApplyStartTrim(Scene scene, Element element, MediaTime delta)
    {
        if (scene.IsElementLocked(element) || !scene.Children.Contains(element)) return MediaTime.Zero;

        TrimConstraints constraints = CreateStartTrimConstraints(scene, element, _configuration, _decoders);
        MediaTime clamped = constraints.Clamp(delta);
        if (clamped == MediaTime.Zero || !constraints.TryGetOffsetChanges(clamped, out var changes)) return MediaTime.Zero;

        element.Start.Value += clamped;
        element.Length.Value -= clamped;
        SlippableMedia.ApplyOffsetChanges(changes);
        AdjustHistoryAtCut(element, clamped, constraints.TargetsByBack[element]);
        return clamped;
    }

    internal static TrimConstraints CreateStartTrimConstraints(
        Scene scene, Element element, EditorConfig configuration, DecoderRegistry decoders)
    {
        var roles = new Dictionary<Element, MediaTimeMapping.TrimRole> { [element] = MediaTimeMapping.TrimRole.Back };
        List<SlippableMedia.Target> targets = SlippableMedia.Collect(element, decoders, new HashSet<Element> { element }, timingRoles: roles);
        bool clampEnd = configuration.ClampResizeToOriginalLength.Value;
        MediaTime min = ClampToNeighbor(element, atStart: true, MediaTime.MinValue);
        MediaTime max = ClampToFrame(scene, [element], atStart: true, MediaTime.MaxValue);
        if (targets.All(target => !target.HasVariableDuration))
        {
            min = SlippableMedia.ClampInPointDelta(targets, min, clampEnd);
            max = SlippableMedia.ClampInPointDelta(targets, max, clampEnd);
        }

        if (min > MediaTime.Zero) min = MediaTime.Zero;
        if (max < MediaTime.Zero) max = MediaTime.Zero;
        return new TrimConstraints(min, max, [], targets, [], [], clampEnd)
        {
            TargetsByBack = new Dictionary<Element, IReadOnlyList<SlippableMedia.Target>> { [element] = targets }
        };
    }

    private static MediaTime ClampToNeighbor(Element element, bool atStart, MediaTime delta)
    {
        if (atStart)
        {
            MediaTime floor = element.GetBefore(element.ZIndex.Value, element.Start.Value)?.Range.End ?? MediaTime.Zero;
            MediaTime before = floor < element.Start.Value ? floor - element.Start.Value : MediaTime.Zero;
            return delta < before ? before : delta;
        }

        if (element.GetAfter(element.ZIndex.Value, element.Range.End) is not { } next) return delta;

        MediaTime after = next.Start.Value > element.Range.End ? next.Start.Value - element.Range.End : MediaTime.Zero;
        return delta > after ? after : delta;
    }

    // Leaves every element a frame.
    private static MediaTime ClampToFrame(Scene scene, IReadOnlyList<Element> edges, bool atStart, MediaTime delta)
    {
        MediaTime frame = GetMinimumLength(scene);
        foreach (Element edge in edges)
        {
            MediaTime room = edge.Length.Value > frame ? edge.Length.Value - frame : MediaTime.Zero;
            if (atStart && delta > room) delta = room;
            if (!atStart && delta < -room) delta = -room;
        }

        return delta;
    }

    // Why a point that was asked to go by requested cannot go on after it went by moved. The elements still have the times they
    // had before, as during a drag, or already the new ones.
    internal static EditPointStop FindStop(
        Scene scene, EditPoint point, EditPointParts parts, MediaTime requested, MediaTime moved, bool ripple, bool isApplied)
    {
        if (parts.Locked is { } locked)
            return locked.ZIndex.Value == point.Element.ZIndex.Value ? EditPointStop.NeighborLocked : EditPointStop.LinkedLocked;
        if (requested == moved || requested == MediaTime.Zero) return EditPointStop.None;

        bool forward = requested > MediaTime.Zero;
        MediaTime change = isApplied ? MediaTime.Zero : moved;
        MediaTime frame = GetMinimumLength(scene);
        bool IsShort(MediaTime length) => length < frame + frame;

        if (point.Side == EditPointSide.Both)
        {
            return parts.Pairs.Any(pair => IsShort(forward ? pair.Back.Length.Value - change : pair.Front.Length.Value + change))
                ? EditPointStop.TooShort
                : forward ? EditPointStop.MediaEnd : EditPointStop.MediaStart;
        }

        bool atStart = point.Side == EditPointSide.Start;
        if (forward == atStart) return EditPointStop.TooShort;
        if (!ripple || point.IsAlone)
        {
            foreach (Element edge in parts.Edges)
            {
                if (ClampToNeighbor(edge, atStart, change + requested - moved) != change) continue;

                return atStart && edge.GetBefore(edge.ZIndex.Value, edge.Start.Value) is null
                    ? EditPointStop.SceneStart
                    : EditPointStop.Neighbor;
            }
        }
        else if (FindRippleStop(scene, parts.Edges, atStart, requested - moved) is var stop and not EditPointStop.None)
        {
            return stop;
        }

        return IsStartTrimInPlace(point) ? EditPointStop.MediaStart : EditPointStop.MediaEnd;
    }

    // What ripple moves along can stop the edge as well: a locked element in its way, or the start of the scene.
    private static EditPointStop FindRippleStop(Scene scene, IReadOnlyList<Element> edges, bool atStart, MediaTime rest)
    {
        MediaTime frame = GetMinimumLength(scene);
        foreach (ElementResizeRequest request in CreateEdgeRequests(edges, atStart, rest))
        {
            Element edge = request.Element;
            if (atStart)
            {
                if (ClampRippleStart(scene, request, edges, frame).Start != edge.Start.Value) continue;

                return scene.Children.Any(other => other.ZIndex.Value == edge.ZIndex.Value && other.Range.End <= edge.Start.Value
                                                   && scene.IsElementLocked(other))
                    ? EditPointStop.NeighborLocked
                    : EditPointStop.SceneStart;
            }

            if (ClampRippleEnd(scene, request, request.NewStart, request.NewLength, edges) == edge.Length.Value)
                return EditPointStop.NeighborLocked;
        }

        return EditPointStop.None;
    }
}
