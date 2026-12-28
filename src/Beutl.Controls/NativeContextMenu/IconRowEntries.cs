namespace Beutl.Controls.NativeContextMenu;

// The entries of a menu that lies around a row of icons, with the groups that are the nearest to the row first.
internal sealed record IconRowEntries(ContextMenuEntry Row, IReadOnlyList<IReadOnlyList<ContextMenuEntry>> Groups)
{
    // Null for a menu without such a row. The unseen Avalonia menu has laid its items out for its own height and room.
    public static IconRowEntries? TryRead(IReadOnlyList<ContextMenuEntry> entries)
    {
        ContextMenuEntry? row = null;
        var groups = new List<IReadOnlyList<ContextMenuEntry>>();
        var group = new List<ContextMenuEntry>();
        foreach (ContextMenuEntry entry in entries)
        {
            if (entry.Kind == ContextMenuEntryKind.IconRow)
            {
                row = entry;
                groups.Reverse();
            }
            else if (entry.Kind != ContextMenuEntryKind.Separator)
            {
                group.Add(entry);
                continue;
            }

            if (group.Count > 0)
            {
                groups.Add(group);
                group = [];
            }
        }

        if (group.Count > 0) groups.Add(group);
        return row is null ? null : new IconRowEntries(row, groups);
    }

    // The entries around the pointer, and how far they reach above it.
    public (IReadOnlyList<ContextMenuEntry> Entries, double Above) Arrange(PointerRoom room, NativeMenuMetrics metrics)
    {
        var layout = new IconRowMenuLayout(
            metrics.Edge, metrics.IconRow, metrics.Separator, [.. Groups.Select(group => group.Count * metrics.Item)]);
        int groupsAbove = layout.CountGroupsAbove(room);
        return (
            IconRowMenuLayout.Arrange(Row, Groups, groupsAbove, ContextMenuEntry.CreateSeparator),
            layout.GetExtent(groupsAbove).Above);
    }
}

// How high the parts of a native menu are.
internal readonly record struct NativeMenuMetrics(double Edge, double Item, double Separator, double IconRow);
