namespace Beutl.Controls;

// How a menu is laid out around the pointer. The groups of its items come with the nearest one first. The heights are those
// of the padding at either end, a separator, and each group.
internal sealed record NearestFirstMenuLayout(double Edge, double Separator, IReadOnlyList<double> Groups)
{
    // How far the menu reaches above the pointer and below it. Between groups, the pointer is on the middle of the separator.
    public (double Above, double Below) GetExtent(int groupsAbove)
    {
        return (Reach([.. Groups.Take(groupsAbove)]), Reach([.. Groups.Skip(groupsAbove)]));

        double Reach(double[] groups) => groups.Length == 0
            ? 0
            : Edge + groups.Sum() + (Separator * (groups.Length - 1)) + (groups.Length == Groups.Count ? Edge : Separator / 2);
    }

    // None while the whole menu fits below the pointer, all of them when it fits above, and otherwise as many as fit there
    // while the rest fits below.
    public int CountGroupsAbove(PointerRoom room)
    {
        if (Fits(0)) return 0;

        for (int count = Groups.Count; count > 0; count--)
        {
            if (Fits(count)) return count;
        }

        return room.Above > room.Below ? Groups.Count : 0;

        bool Fits(int count)
        {
            (double above, double below) = GetExtent(count);
            return above <= room.Above && below <= room.Below;
        }
    }

    // The items from top to bottom. The groups above the pointer turn around, so that the nearest one stays the nearest.
    public static List<T> Arrange<T>(IReadOnlyList<IReadOnlyList<T>> groups, int groupsAbove, Func<T> createSeparator)
    {
        var items = new List<T>();
        foreach (IReadOnlyList<T> group in groups.Take(groupsAbove).Reverse().Concat(groups.Skip(groupsAbove)))
        {
            if (items.Count > 0) items.Add(createSeparator());
            items.AddRange(group);
        }

        return items;
    }
}
