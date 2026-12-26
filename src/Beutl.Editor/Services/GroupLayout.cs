using Beutl.Collections.Pooled;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>What the timeline shows of a group.</summary>
/// <param name="Layer">The row of the group itself.</param>
/// <param name="Rows">The rows its box covers below it. An empty group shows one to drop on, where that is free.</param>
/// <param name="ContentRows">The rows from the group to the last one with something in it.</param>
/// <param name="Count">The elements in it, down through the groups in it, which do not count themselves.</param>
/// <param name="IsEmpty">Whether nothing at all is in it.</param>
/// <param name="HasSpareRows">Whether rows are left below its content that it can do without.</param>
internal readonly record struct GroupBoxLayout(int Layer, int Rows, int ContentRows, int Count, bool IsEmpty, bool HasSpareRows)
{
    /// <summary>Whether the group has a row to drop on, instead of content.</summary>
    public bool ShowsDropRow => IsEmpty && Rows > 0;
}

/// <summary>The groups of a scene as the timeline shows them, now or as a drag would leave them.</summary>
internal sealed class GroupLayout
{
    public static readonly GroupLayout None = new([], []);

    private GroupLayout(
        Dictionary<Element, GroupBoxLayout> boxes, Dictionary<Element, (double Start, double End)[]> timeOutside)
    {
        Boxes = boxes;
        TimeOutside = timeOutside;
    }

    public IReadOnlyDictionary<Element, GroupBoxLayout> Boxes { get; }

    /// <summary>
    /// The parts of an element's time, from 0 at its start to 1 at its end, that none of the groups holding it covers.
    /// Elements that are not in a group, or are in it for all of their time, are left out.
    /// </summary>
    public IReadOnlyDictionary<Element, (double Start, double End)[]> TimeOutside { get; }

    /// <summary>
    /// Whether an edit that the scene reports can change its groups: an element that moves, or comes or goes, a portal, or
    /// what the object of a group holds itself. Other edits of what an element shows leave the groups as they are.
    /// </summary>
    public static bool IsAffectedBy(object? sender)
        => sender is Element or Scene
           || (sender is IProperty property
               && (property.GetOwnerObject() is PortalObject
                   || (property is IListProperty && property.GetOwnerObject() is IFlowInputOperator)));

    public static GroupLayout Create(Scene scene, GroupDrag? drag = null)
    {
        if (scene.GroupElements.Count == 0) return None;

        GroupSpan[] spans = [.. scene.GroupElements.Select(group => drag?.GetSpan(group) ?? group.Span)];
        Dictionary<Element, List<Element>> members = spans.ToDictionary(
            span => span.Group.Element, span => GetMembers(scene, span, drag));
        var boxes = new Dictionary<Element, GroupBoxLayout>();
        foreach (GroupSpan span in spans)
        {
            Element element = span.Group.Element;
            bool isEmpty = members[element].Count == 0 && !span.Group.HasContentOfItsOwn;
            long rows = span.LastLayer - span.Layer;
            if (rows == 0 && isEmpty && !scene.ElementIndex.Intersects(span.Layer + 1, span.Range, drag?.Elements)) rows = 1;
            // An empty group shows one row in any case.
            bool hasSpareRows = drag is null && span.Group.CanResize && !span.Group.Fits(members[element]) && !(isEmpty && rows == 1);
            boxes[element] = new GroupBoxLayout(
                span.Layer, (int)Math.Min(rows, int.MaxValue), (int)(span.Group.GetContentEnd(members[element]) - span.Group.Layer),
                CountContent(element, members), isEmpty, hasSpareRows);
        }

        return new GroupLayout(boxes, GetTimeOutside(spans, members, drag));
    }

    private static List<Element> GetMembers(Scene scene, GroupSpan span, GroupDrag? drag)
    {
        using var candidates = new PooledList<Element>();
        scene.ElementIndex.Query(span.Range.Start, span.Range.End, candidates);
        List<Element> members =
        [
            .. candidates.Where(candidate => drag?.Elements.Contains(candidate) != true
                                             && span.Holds(candidate, candidate.ZIndex.Value, candidate.Range))
        ];
        if (drag is not null)
        {
            members.AddRange(drag.Elements.Where(element =>
                element != span.Group.Element && drag.GetPlace(element) is var place
                && (drag.Target == span.Group.Element || span.Holds(element, place.Layer, place.Range))));
        }

        return members;
    }

    private static int CountContent(Element group, Dictionary<Element, List<Element>> members)
    {
        var counted = new HashSet<Element>();
        var open = new Queue<Element>([group]);
        int count = 0;
        while (open.TryDequeue(out Element? element))
        {
            foreach (Element member in members[element])
            {
                if (!counted.Add(member)) continue;
                if (members.ContainsKey(member)) open.Enqueue(member);
                else count++;
            }
        }

        return count;
    }

    private static Dictionary<Element, (double Start, double End)[]> GetTimeOutside(
        GroupSpan[] spans, Dictionary<Element, List<Element>> members, GroupDrag? drag)
    {
        var holders = new Dictionary<Element, List<GroupSpan>>();
        foreach (GroupSpan span in spans)
        {
            foreach (Element member in members[span.Group.Element])
            {
                if (!holders.TryGetValue(member, out List<GroupSpan>? list)) holders.Add(member, list = []);
                list.Add(span);
            }
        }

        var outside = new Dictionary<Element, (double Start, double End)[]>();
        foreach ((Element element, List<GroupSpan> groups) in holders)
        {
            // For something in a group in a group, the inner one counts. That can reach out of the outer one itself.
            TimeRange range = drag?.GetShownRange(element) ?? element.Range;
            IEnumerable<TimeRange> covered = groups
                .Where(group => !groups.Any(inner => members[group.Group.Element].Contains(inner.Group.Element)))
                .Select(group => drag?.GetShownRange(group.Group.Element) ?? group.Range);
            if (Subtract(range, covered) is { Length: > 0 } parts) outside.Add(element, parts);
        }

        return outside;
    }

    // The parts of the range that nothing covers, from 0 at its start to 1 at its end.
    internal static (double Start, double End)[] Subtract(TimeRange range, IEnumerable<TimeRange> covered)
    {
        var parts = new List<(double Start, double End)>();
        MediaTime time = range.Start;
        foreach (TimeRange cover in covered.OrderBy(cover => cover.Start))
        {
            if (cover.Start >= range.End) break;
            if (cover.Start > time) Add(time, cover.Start);
            if (cover.End > time) time = cover.End;
        }

        if (time < range.End) Add(time, range.End);
        return [.. parts];

        void Add(MediaTime start, MediaTime end)
        {
            double length = range.Duration.Flicks;
            parts.Add(((start - range.Start).Flicks / length, (end - range.Start).Flicks / length));
        }
    }
}
