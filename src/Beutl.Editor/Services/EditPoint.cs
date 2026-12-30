using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal enum EditPointSide
{
    // The cut between two elements, which moves both.
    Both,
    // Where the element ends.
    End,
    // Where the element starts.
    Start
}

internal enum EditPointStop
{
    None,
    MediaStart,
    MediaEnd,
    TooShort,
    Neighbor,
    SceneStart,
    LinkedLocked,
    NeighborLocked
}

// Where an element ends or starts, chosen on the timeline to be moved. It follows the element's edge, so it stays chosen after a
// move and after an undo. For a cut the element is the one before it. Alone leaves out what is linked with the element.
internal sealed record EditPoint(Element Element, EditPointSide Side, bool IsAlone)
{
    public MediaTime Time => Side == EditPointSide.Start ? Element.Start.Value : Element.Range.End;

    // The point at an edge of the element, or null where a cut is asked for and nothing touches that edge.
    public static EditPoint? Find(Scene scene, Element element, bool atStart, bool isCut, bool isAlone = false)
    {
        if (!isCut) return new EditPoint(element, atStart ? EditPointSide.Start : EditPointSide.End, isAlone);

        Element? front = atStart
            ? TrimGroupCollector.FindEndingAt(scene, element.ZIndex.Value, element.Start.Value, element)
            : element;
        return front is not null && TrimGroupCollector.FindStartingAt(scene, front.ZIndex.Value, front.Range.End, front) is not null
            ? new EditPoint(front, EditPointSide.Both, isAlone)
            : null;
    }

    // What moves with the point: the element and, unless it is alone, what is linked with it and has an edge at the same time.
    // Null when the point is gone, as its element or the one behind the cut left.
    public EditPointParts? Resolve(Scene scene)
    {
        if (!scene.Children.Contains(Element)) return null;

        MediaTime time = Time;
        if (Side != EditPointSide.Both)
        {
            bool atStart = Side == EditPointSide.Start;
            Element[] edges = [.. TrimGroupCollector.CollectResizeMembers(GetMembers(scene, Element), Element, atStart)];
            return new EditPointParts([], edges, edges.FirstOrDefault(scene.IsElementLocked));
        }

        if (TrimGroupCollector.FindStartingAt(scene, Element.ZIndex.Value, time, Element) is not { } behind) return null;

        List<ElementTrimPair> pairs = [new(Element, behind)];
        HashSet<Element> used = [Element, behind];
        foreach (Element member in GetMembers(scene, Element).Concat(GetMembers(scene, behind)))
        {
            if (used.Contains(member)) continue;

            Element? front = member.Range.End == time ? member : null;
            Element? back = front is null && member.Start.Value == time ? member : null;
            front ??= back is null ? null : TrimGroupCollector.FindEndingAt(scene, member.ZIndex.Value, time, member);
            back ??= front is null ? null : TrimGroupCollector.FindStartingAt(scene, member.ZIndex.Value, time, member);
            // Without an element on the other side its edge is no cut, and what it shows stays where it is.
            if (front is null || back is null || used.Contains(front) || used.Contains(back)) continue;

            pairs.Add(new(front, back));
            used.Add(front);
            used.Add(back);
        }

        return new EditPointParts(pairs, [], used.FirstOrDefault(scene.IsElementLocked));
    }

    private IEnumerable<Element> GetMembers(Scene scene, Element element)
        => IsAlone ? [element] : DuplicateHelper.FindWithGroupSiblings(scene, [], element.Id.Value).Prepend(element).Distinct();

    // The next point of the same kind on the element's layer.
    public EditPoint? FindNext(Scene scene, bool forward)
    {
        MediaTime time = Time;
        EditPoint? nearest = null;
        foreach (Element element in scene.Children)
        {
            if (element.ZIndex.Value != Element.ZIndex.Value || scene.IsElementLocked(element)) continue;
            if (Find(scene, element, Side == EditPointSide.Start, Side == EditPointSide.Both, IsAlone) is not { } point) continue;
            if (forward ? point.Time <= time : point.Time >= time) continue;
            if (nearest is null || (forward ? point.Time < nearest.Time : point.Time > nearest.Time)) nearest = point;
        }

        return nearest;
    }
}

// Pairs for a cut, Edges for the ends or the starts of elements. One of them is empty. Locked is the first that cannot move.
internal sealed record EditPointParts(IReadOnlyList<ElementTrimPair> Pairs, IReadOnlyList<Element> Edges, Element? Locked)
{
    public bool Contains(Element element)
        => Edges.Contains(element) || Pairs.Any(pair => pair.Front == element || pair.Back == element);
}
