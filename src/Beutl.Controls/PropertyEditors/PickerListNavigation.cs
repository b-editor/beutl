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
                listBox.SelectedIndex = listBox.SelectedIndex <= 0 ? 0 : listBox.SelectedIndex - 1;
                ScrollSelectedIntoView(listBox);
                e.Handled = true;
                break;
            case Key.Down:
                listBox.SelectedIndex =
                    listBox.SelectedIndex >= listBox.ItemCount - 1 ? listBox.ItemCount - 1 : listBox.SelectedIndex + 1;
                ScrollSelectedIntoView(listBox);
                e.Handled = true;
                break;
        }
    }

    // Left and Right move to the previous and next tile, Up and Down a row of `columns` tiles.
    public static void MoveSelectionInGrid(ListBox listBox, KeyEventArgs e, int columns)
    {
        int step = e.Key switch
        {
            Key.Left => -1,
            Key.Right => 1,
            Key.Up => -columns,
            Key.Down => columns,
            _ => 0,
        };
        if (step == 0 || listBox.ItemCount == 0)
            return;

        int current = listBox.SelectedIndex;
        int next = current < 0 ? 0 : current + step;
        // A row up from the first row, or down from the last, stays where it is.
        if (next < 0 || next >= listBox.ItemCount)
            next = Math.Abs(step) > 1 ? Math.Max(current, 0) : Math.Clamp(next, 0, listBox.ItemCount - 1);

        listBox.SelectedIndex = next;
        ScrollSelectedIntoView(listBox);
        e.Handled = true;
    }

    // Only a click or Enter confirms an item, so the arrow keys move just the highlight; a focused item would take Enter first.
    public static void ConfirmOnClickOrEnter(ListBox listBox, Action<object> confirm)
    {
        listBox.Tapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: { } item })
                confirm(item);
        };
        listBox.AddHandler(
            InputElement.KeyDownEvent,
            (_, e) =>
            {
                if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.None } && listBox.SelectedItem is { } item)
                {
                    e.Handled = true;
                    confirm(item);
                }
            },
            RoutingStrategies.Tunnel
        );
    }

    public static void FocusList(ListBox? target)
    {
        if (target is null)
            return;
        if (target.SelectedIndex < 0 && target.ItemCount > 0)
            target.SelectedIndex = 0;

        target.Focus();
    }

    private static void ScrollSelectedIntoView(ListBox listBox)
    {
        if (listBox.SelectedItem is { } item)
        {
            listBox.ScrollIntoView(item);
        }
    }
}
