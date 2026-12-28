using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using FluentAvalonia.UI.Controls;

namespace Beutl.Controls;

// A context menu whose row of icons is always beside the pointer, at the lower end of a menu that opens above it and at the
// upper end of one that opens below. In the markup the row comes first, then the groups of items between separators, with
// what is wanted most often first. With too little room on either side, the groups are shared out between both.
// What is not visible is left out of the menu, and so is a group without anything visible.
public class IconRowMenuFlyout : FAMenuFlyout
{
    private MenuIconRow? _row;
    private List<Control[]> _groups = [];
    private bool _isAtPointer;
    private bool _usesOverlay;

    protected override bool ShowAtCore(Control placementTarget, bool showAtPointer = false)
    {
        _isAtPointer = showAtPointer;
        return base.ShowAtCore(placementTarget, showAtPointer);
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        ReadItems();
        base.OnOpening(args);
        if (!args.Cancel) Place();
    }

    protected override void OnOpened()
    {
        // Only an open popup tells whether it has a window of its own or lies in that of its target, which leaves it less room.
        if (_usesOverlay != Popup.IsUsingOverlayLayer)
        {
            _usesOverlay = Popup.IsUsingOverlayLayer;
            Place();
            Popup.VerticalOffset = VerticalOffset;
        }

        base.OnOpened();
    }

    // Takes over what the markup put in, before the first opening changes it.
    private void ReadItems()
    {
        if (_row is not null) return;

        var group = new List<Control>();
        foreach (object? item in Items)
        {
            if (item is FAMenuFlyoutSeparator)
            {
                if (group.Count > 0) _groups.Add([.. group]);
                group.Clear();
            }
            else if (item is MenuIconRow row)
            {
                _row = row;
            }
            else if (item is Control control)
            {
                group.Add(control);
            }
        }

        if (group.Count > 0) _groups.Add([.. group]);
        if (_row is null) throw new InvalidOperationException("The menu has no row of icons.");
    }

    private void Place()
    {
        Control[][] groups = [.. _groups.Select(group => group.Where(item => item.IsVisible).ToArray()).Where(group => group.Length > 0)];
        Show(groups, 0);
        VerticalOffset = 0;
        if (!_isAtPointer || Target is null || PointerRoom.Find(Target, _usesOverlay) is not { } room) return;

        IconRowMenuLayout layout = Measure(groups);
        int groupsAbove = layout.CountGroupsAbove(room);
        if (groupsAbove > 0)
        {
            Show(groups, groupsAbove);
            VerticalOffset = -layout.GetExtent(groupsAbove).Above;
        }
    }

    private void Show(Control[][] groups, int groupsAbove)
    {
        List<object> items = IconRowMenuLayout.Arrange<object>(_row!, groups, groupsAbove, () => new FAMenuFlyoutSeparator());
        Items.Clear();
        foreach (object item in items)
            Items.Add(item);
    }

    // Measured before the popup opens, so that it does not move once it is seen.
    private IconRowMenuLayout Measure(Control[][] groups)
    {
        var presenter = (FAMenuFlyoutPresenter)Popup.Child!;
        presenter.InvalidateMeasure();
        presenter.Measure(Size.Infinity);
        // Off the screen a measure stops short of making the containers.
        presenter.Presenter?.ApplyTemplate();
        Control[] items = [.. presenter.GetRealizedContainers()];
        foreach (Control item in items)
            item.Measure(Size.Infinity);

        return new IconRowMenuLayout(
            presenter.BorderThickness.Top + presenter.Padding.Top,
            _row!.DesiredSize.Height,
            items.OfType<FAMenuFlyoutSeparator>().FirstOrDefault()?.DesiredSize.Height ?? 0,
            [.. groups.Select(group => group.Sum(item => item.DesiredSize.Height))]);
    }
}
