using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>Makes room in a group for something new, or for what comes into it.</summary>
internal static class GroupRoom
{
    public static bool CanMake(
        Scene scene,
        GroupElement group,
        int rows = 1,
        IReadOnlySet<Element>? arriving = null,
        IReadOnlyCollection<(int Row, TimeRange Range)>? times = null
    ) => !scene.IsElementLocked(group.Element) && Plan(scene, group, rows, arriving, times) is not null;

    /// <summary>
    /// Gives the group free rows below its content, for all of its time. Other elements there move down.
    /// </summary>
    /// <param name="arriving">Elements of the scene that are for the rows, which leave where they are.</param>
    /// <param name="times">
    /// The times on the rows, counted from the first, that are needed too. What goes into a group can last longer than the
    /// group.
    /// </param>
    /// <returns>The first of the rows, or null when there can be none.</returns>
    public static int? Make(
        Scene scene,
        GroupElement group,
        int rows,
        IReadOnlySet<Element>? arriving = null,
        IReadOnlyCollection<(int Row, TimeRange Range)>? times = null
    )
    {
        if (scene.IsElementLocked(group.Element) || Plan(scene, group, rows, arriving, times) is not { } plan)
            return null;

        plan.Insertion?.Apply();
        foreach (GroupElement holder in plan.Growing)
            holder.Portal.Count.Value = plan.Row + rows - 1 - holder.Layer;
        return plan.Row;
    }

    /// <summary>
    /// Whether rows can be put into the group there for the elements, so that what is on the row and below it moves down.
    /// </summary>
    public static bool CanInsert(Scene scene, GroupElement group, int row, int rows, IReadOnlySet<Element> arriving)
    {
        if (
            scene.IsElementLocked(group.Element)
            || (long)row + rows >= int.MaxValue
            || !new SceneRowInsertion(scene, row, rows, arriving).CanApply
        )
            return false;

        // The groups that end right above the rows have to grow.
        List<GroupElement> holders = [group];
        for (int i = 0; i < holders.Count; i++)
        {
            if (!holders[i].CanResize && holders[i].LastLayer < row)
                return false;
            holders.AddRange(
                scene.GroupElements.Where(outer => outer.Holds(holders[i].Element) && !holders.Contains(outer))
            );
        }

        return true;
    }

    /// <summary>
    /// The rows that the elements take, in order. A group among them takes all of its rows, as far as the scene goes.
    /// </summary>
    public static int[] GetRows(Scene scene, IReadOnlyCollection<Element> elements)
    {
        int lastRow = scene.GetFirstFreeLayer() - 1;
        var rows = new SortedSet<int>(elements.Select(element => element.ZIndex.Value));
        foreach (Element element in elements)
        {
            if (GroupElement.Of(element) is not { } group)
                continue;
            for (int row = group.Layer; row <= Math.Min(group.LastLayer, lastRow); row++)
                rows.Add(row);
        }

        return [.. rows];
    }

    /// <summary>
    /// Ends the groups among the elements that were moved with the last of their rows. One can hold rows past the last one
    /// there was, where other elements may be now.
    /// </summary>
    public static void CutSpareRows(IEnumerable<Element> elements, int last)
    {
        foreach (Element element in elements)
        {
            if (GroupElement.Of(element) is { CanResize: true } group && group.LastLayer > last)
                group.Portal.Count.Value = last - group.Layer;
        }
    }

    // The group and those around it grow where they end above the rows. The rows are new ones when another element would
    // end up in one of these groups with them, or is there at one of the times, or when they are locked.
    private static (int Row, SceneRowInsertion? Insertion, List<GroupElement> Growing)? Plan(
        Scene scene,
        GroupElement group,
        int rows,
        IReadOnlySet<Element>? arriving,
        IReadOnlyCollection<(int Row, TimeRange Range)>? times
    )
    {
        long end = group.GetContentEnd(group.GetMembers(scene).Where(member => arriving?.Contains(member) != true));
        if (end + rows >= int.MaxValue)
            return null;

        int row = (int)end + 1;
        // What goes in can last into a locked group that comes after this one on the same rows.
        if (times?.Any(time => scene.IsInLockedGroup(row + time.Row, time.Range)) == true)
            return null;

        List<GroupElement> growing = [];
        Collect(group);
        if (!growing.TrueForAll(holder => holder.CanResize))
            return null;

        IEnumerable<GroupElement> holders = growing.Append(group);
        bool isFree =
            Enumerable
                .Range(row, rows)
                .All(layer =>
                    !scene.IsLayerLocked(layer)
                    && holders.All(holder => !scene.ElementIndex.Intersects(layer, holder.Element.Range, arriving))
                )
            && times?.Any(time => scene.ElementIndex.Intersects(row + time.Row, time.Range, arriving)) != true;
        if (isFree)
            return (row, null, growing);

        var insertion = new SceneRowInsertion(scene, row, rows, arriving ?? new HashSet<Element>());
        return insertion.CanApply ? (row, insertion, growing) : null;

        void Collect(GroupElement holder)
        {
            if (holder.LastLayer >= row + rows - 1 || growing.Contains(holder))
                return;

            growing.Add(holder);
            foreach (GroupElement outer in scene.GroupElements)
            {
                if (outer.Holds(holder.Element))
                    Collect(outer);
            }
        }
    }
}
