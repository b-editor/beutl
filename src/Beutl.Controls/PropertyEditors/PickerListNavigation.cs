using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Beutl.Controls.PropertyEditors;

internal static class PickerListNavigation
{
    public static bool IsSearchShortcut(KeyEventArgs e)
    {
        return e is { Key: Key.F, KeyModifiers: KeyModifiers.Control or KeyModifiers.Meta };
    }

    public static bool IsTabSwitch(KeyEventArgs e)
    {
        return e is { Key: Key.Tab, KeyModifiers: KeyModifiers.None or KeyModifiers.Shift };
    }

    public static void MoveSelection(ListBox listBox, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up:
                listBox.SelectedIndex = listBox.SelectedIndex <= 0
                    ? 0
                    : listBox.SelectedIndex - 1;
                ScrollSelectedIntoView(listBox);
                e.Handled = true;
                break;
            case Key.Down:
                listBox.SelectedIndex = listBox.SelectedIndex >= listBox.ItemCount - 1
                    ? listBox.ItemCount - 1
                    : listBox.SelectedIndex + 1;
                ScrollSelectedIntoView(listBox);
                e.Handled = true;
                break;
        }
    }

    // Moves by tile and by row through the items of a PickerItemsPanel.
    public static void MoveSelectionInGrid(ListBox listBox, KeyEventArgs e, int columns, IReadOnlyList<PickerItemGroup>? groups)
    {
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down) || listBox.ItemCount == 0) return;

        listBox.SelectedIndex = GetNextInGrid(e.Key, listBox.SelectedIndex, listBox.ItemCount, columns, groups);
        ScrollSelectedIntoView(listBox);
        e.Handled = true;
    }

    // The item that an arrow key goes to from the one at current. Each group starts a row of its own, and a row that is too
    // short for the column has its last item instead.
    internal static int GetNextInGrid(Key key, int current, int count, int columns, IReadOnlyList<PickerItemGroup>? groups)
    {
        if (current < 0) return 0;
        if (key == Key.Left) return Math.Max(current - 1, 0);
        if (key == Key.Right) return Math.Min(current + 1, count - 1);

        (int start, int end) = GetGroup(current);
        int column = (current - start) % columns;
        int rowStart = current - column;
        if (key == Key.Down)
        {
            if (rowStart + columns < end)
                return Math.Min(current + columns, end - 1);

            return end < count ? Math.Min(end + column, GetGroup(end).End - 1) : current;
        }

        if (rowStart > start) return current - columns;
        if (start == 0) return current;

        int above = GetGroup(start - 1).Start;
        int lastRowStart = above + ((start - 1 - above) / columns * columns);
        return Math.Min(lastRowStart + column, start - 1);

        (int Start, int End) GetGroup(int index)
            => groups?.FirstOrDefault(group => index < group.End) is { } group ? (group.Start, group.End) : (0, count);
    }

    // Only a click or Enter confirms an item, so the arrow keys move just the highlight; a focused item would take Enter first.
    public static void ConfirmOnClickOrEnter(ListBox listBox, Action<object> confirm)
    {
        listBox.Tapped += (_, e) =>
        {
            if (FindTappedItem(e) is { } item)
                confirm(item);
        };
        listBox.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.None } && listBox.SelectedItem is { } item)
            {
                e.Handled = true;
                confirm(item);
            }
        }, RoutingStrategies.Tunnel);
    }

    // The item that a click was on, unless it was for a button in the item.
    public static object? FindTappedItem(TappedEventArgs e)
    {
        for (var visual = e.Source as Visual; visual != null; visual = visual.GetVisualParent())
        {
            if (visual is Button) return null;
            if (visual is ListBoxItem item) return item.DataContext;
        }

        return null;
    }

    private static void ScrollSelectedIntoView(ListBox listBox)
    {
        if (listBox.SelectedIndex >= 0)
        {
            listBox.ScrollIntoView(listBox.SelectedIndex);
        }
    }
}
