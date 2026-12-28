using Avalonia.Controls;

namespace Beutl.Controls.NativeContextMenu;

internal static class NearestFirstEntries
{
    // The entries of a menu whose groups are given with the nearest one first, laid out for a native menu, and how far they
    // reach above the pointer. The unseen Avalonia menu has laid them out for its own heights and room.
    public static (IReadOnlyList<ContextMenuEntry> Entries, double Above) Arrange(
        IReadOnlyList<ContextMenuEntry> entries, IReadOnlyList<IReadOnlyList<Control>> groups, PointerRoom room, NativeMenuMetrics metrics)
    {
        Dictionary<Control, ContextMenuEntry> bySource = entries.ToDictionary(entry => entry.Source);
        ContextMenuEntry[][] nearestFirst = [.. groups.Select(group => group.Select(item => bySource[item]).ToArray())];
        var layout = new NearestFirstMenuLayout(metrics.Edge, metrics.Separator, [.. groups.Select(group => group.Count * metrics.Item)]);
        int groupsAbove = layout.CountGroupsAbove(room);
        return (
            NearestFirstMenuLayout.Arrange(nearestFirst, groupsAbove, ContextMenuEntry.CreateSeparator),
            layout.GetExtent(groupsAbove).Above);
    }
}

// How high the parts of a native menu are.
internal readonly record struct NativeMenuMetrics(double Edge, double Item, double Separator);
