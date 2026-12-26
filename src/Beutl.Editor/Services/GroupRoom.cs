using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>Makes room in a group for something new, right below what is in it.</summary>
internal static class GroupRoom
{
    public static bool CanMake(Scene scene, GroupElement group)
        => !scene.IsElementLocked(group.Element) && Plan(scene, group, 1) is not null;

    /// <summary>
    /// Gives the group free rows below its content, for all of its time. Other elements there move down.
    /// </summary>
    /// <returns>The first of the rows, or null when there can be none.</returns>
    public static int? Make(Scene scene, GroupElement group, int rows)
    {
        if (scene.IsElementLocked(group.Element) || Plan(scene, group, rows) is not { } plan) return null;

        plan.Insertion?.Apply();
        foreach (GroupElement holder in plan.Growing)
            holder.Portal.Count.Value = plan.Row + rows - 1 - holder.Layer;
        return plan.Row;
    }

    // The group and those around it grow where they end above the rows. The rows are new ones when another element would
    // end up in one of these groups with them, or when they are locked.
    private static (int Row, SceneRowInsertion? Insertion, List<GroupElement> Growing)? Plan(Scene scene, GroupElement group, int rows)
    {
        long end = group.GetContentEnd(group.GetMembers(scene));
        if (end + rows >= int.MaxValue) return null;

        int row = (int)end + 1;
        List<GroupElement> growing = [];
        Collect(group);
        if (!growing.TrueForAll(holder => holder.CanResize)) return null;

        IEnumerable<GroupElement> holders = growing.Append(group);
        bool isFree = Enumerable.Range(row, rows).All(layer =>
            !scene.IsLayerLocked(layer) && holders.All(holder => !scene.ElementIndex.Intersects(layer, holder.Element.Range)));
        if (isFree) return (row, null, growing);

        var insertion = new SceneRowInsertion(scene, row, rows, new HashSet<Element>());
        return insertion.CanApply ? (row, insertion, growing) : null;

        void Collect(GroupElement holder)
        {
            if (holder.LastLayer >= row + rows - 1 || growing.Contains(holder)) return;

            growing.Add(holder);
            foreach (GroupElement outer in scene.GroupElements)
            {
                if (outer.Holds(holder.Element)) Collect(outer);
            }
        }
    }
}
