namespace Beutl.Controls;

// How a menu is laid out around its row of icons, which stays beside the pointer. The groups of its items come with the
// nearest to the row first. The heights are those of the padding at either end, the row, a separator, and each group.
internal sealed record IconRowMenuLayout(double Edge, double Row, double Separator, IReadOnlyList<double> Groups)
{
    // How far the menu reaches above the pointer and below it. With groups above the row, the pointer is at its lower edge.
    public (double Above, double Below) GetExtent(int groupsAbove)
    {
        double above = Edge + Groups.Take(groupsAbove).Sum(group => group + Separator);
        double below = Groups.Skip(groupsAbove).Sum(group => Separator + group) + Edge;
        return groupsAbove == 0 ? (0, above + Row + below)
            : groupsAbove == Groups.Count ? (above + Row + below, 0)
            : (above + Row, below);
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

    // The items from top to bottom. The groups above the row turn around, so that the nearest stays the nearest.
    public static List<T> Arrange<T>(T row, IReadOnlyList<IReadOnlyList<T>> groups, int groupsAbove, Func<T> createSeparator)
    {
        var items = new List<T>();
        for (int i = groupsAbove - 1; i >= 0; i--)
        {
            items.AddRange(groups[i]);
            items.Add(createSeparator());
        }

        items.Add(row);
        for (int i = groupsAbove; i < groups.Count; i++)
        {
            items.Add(createSeparator());
            items.AddRange(groups[i]);
        }

        return items;
    }
}
