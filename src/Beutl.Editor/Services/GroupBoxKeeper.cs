using Beutl.Collections.Pooled;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>Where an element is on the timeline, or where a drag would put it.</summary>
internal readonly record struct ElementPlace(int Layer, TimeRange Range);

/// <summary>
/// Keeps the boxes of groups around their content while an edit moves, adds or removes elements. It is taken before the
/// edit and applied after it, in the same history transaction; a drag asks it which rows the boxes would have.
/// </summary>
/// <remarks>
/// Only a box that ends with its content keeps to it. One with rows to spare, as older projects have, keeps its rows.
/// </remarks>
internal sealed class GroupBoxKeeper
{
    private readonly record struct Box(GroupElement Group, HashSet<Element> Members);

    private readonly Scene _scene;

    // The edited elements and the rows they come from; null for one that is not on the timeline yet.
    private readonly Dictionary<Element, int?> _edited;

    // The edited elements in an edited group. They go where their group goes and join nothing by themselves.
    private readonly HashSet<Element> _carried;

    // From the last row up, so that a box comes after the boxes in it.
    private readonly Box[] _boxes;

    private GroupBoxKeeper(Scene scene, Dictionary<Element, int?> edited, HashSet<Element> carried, Box[] boxes)
    {
        _scene = scene;
        _edited = edited;
        _carried = carried;
        _boxes = boxes;
    }

    // Null when there is no box to keep. The box of an edited group goes along as it is.
    public static GroupBoxKeeper? Capture(Scene scene, IEnumerable<Element> edited)
    {
        if (scene.GroupElements.Count == 0)
            return null;

        var from = new Dictionary<Element, int?>();
        foreach (Element element in edited)
            from[element] = ReferenceEquals(element.HierarchicalParent, scene) ? element.ZIndex.Value : null;

        var boxes = new List<Box>();
        var carried = new HashSet<Element>();
        Element[] arriving = [.. from.Where(item => item.Value is null).Select(item => item.Key)];
        foreach (GroupElement group in scene.GroupElements)
        {
            if (from.ContainsKey(group.Element))
            {
                carried.UnionWith(group.GetMembers(scene).Where(from.ContainsKey));
                carried.UnionWith(arriving.Where(group.Holds));
            }
            else if (
                group.CanResize
                && !scene.IsElementLocked(group.Element)
                && group.GetMembers(scene) is var members
                && group.Fits(members)
            )
            {
                boxes.Add(new Box(group, [.. members]));
            }
        }

        return boxes.Count == 0
            ? null
            : new GroupBoxKeeper(scene, from, carried, [.. boxes.OrderByDescending(box => box.Group.Layer)]);
    }

    // Gives the boxes their new rows, now that the edit has been made.
    public void Apply()
    {
        foreach (
            (GroupElement group, int rows) in GetNewRows(element =>
                ReferenceEquals(element.HierarchicalParent, _scene)
                    ? new ElementPlace(element.ZIndex.Value, element.Range)
                    : null
            )
        )
        {
            group.Portal.Count.Value = rows;
        }
    }

    // Lets a group that holds no rows yet take in what is on the row right below it. A group there comes with its rows.
    public static void TakeInNextRow(Scene scene, Element element)
    {
        if (GroupElement.Of(element) is not { CanResize: true } group || group.LastLayer > group.Layer)
            return;

        GroupSpan span = group.Span with { LastLayer = group.Layer + 1 };
        using var found = new PooledList<Element>();
        scene.ElementIndex.Query(span.Range.Start, span.Range.End, found, group.Layer + 1);
        group.Portal.Count.Value = (int)
            Math.Min(
                group.GetContentEnd(found.Where(other => span.Holds(other, other.ZIndex.Value, other.Range)))
                    - group.Layer,
                int.MaxValue
            );
    }

    // The boxes that would change, with the rows they would hold once the edited elements are where getPlace says. It
    // gives null for an element that is gone.
    public Dictionary<GroupElement, int> GetNewRows(Func<Element, ElementPlace?> getPlace)
    {
        var changed = new Dictionary<GroupElement, int>();
        foreach ((GroupElement group, HashSet<Element> members) in _boxes)
        {
            long end = group.Layer;
            foreach (Element member in members)
            {
                // A ripple can take an element out of the group's time without its being edited.
                if (
                    !_edited.ContainsKey(member)
                    && getPlace(member) is { } place
                    && group.Span.TakesIn(member, place.Range)
                )
                    end = Math.Max(end, GetLastLayer(member, place.Layer));
            }

            var arriving = new List<(Element Element, int Layer)>();
            foreach ((Element element, int? from) in _edited)
            {
                if (
                    getPlace(element) is not { } place
                    || place.Layer <= group.Layer
                    || !group.Span.TakesIn(element, place.Range)
                )
                    continue;

                if (place.Layer == from && members.Contains(element))
                    end = Math.Max(end, GetLastLayer(element, place.Layer));
                else
                    arriving.Add((element, place.Layer));
            }

            foreach ((Element element, int layer) in arriving.OrderBy(item => item.Layer))
            {
                // The row right below the content takes in what is moved to it from another row, but not what was there
                // already and only moves in time.
                bool isIn =
                    layer <= end || (layer == end + 1 && _edited[element] != layer && !_carried.Contains(element));
                long last = GetLastLayer(element, layer);
                if (isIn && last > end && !HasOthers(group, members, end + 1, last))
                    end = last;
            }

            int rows = (int)Math.Min(end - group.Layer, int.MaxValue);
            if (rows != Math.Max(group.Portal.Count.Value, 0))
                changed.Add(group, rows);
        }

        return changed;

        long GetLastLayer(Element element, int layer) =>
            GroupElement.Of(element) is { } inner
                ? layer + (changed.TryGetValue(inner, out int rows) ? rows : inner.LastLayer - inner.Layer)
                : layer;
    }

    // Whether the group would also take in elements that are on those rows now and are not in it.
    private bool HasOthers(GroupElement group, HashSet<Element> members, long first, long last)
    {
        using var found = new PooledList<Element>();
        _scene.ElementIndex.Query(group.Element.Start.Value, group.Element.Range.End, found);
        foreach (Element element in found)
        {
            if (
                element.ZIndex.Value >= first
                && element.ZIndex.Value <= last
                && group.Span.TakesIn(element, element.Range)
                && !_edited.ContainsKey(element)
                && !members.Contains(element)
            )
                return true;
        }

        return false;
    }
}
