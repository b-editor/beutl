using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using FluentAvalonia.UI.Controls;

namespace Beutl.Controls;

// A context menu whose first group is always the nearest to the pointer. In the markup the groups come between separators,
// with what is wanted most often first. They are in that order in a menu that opens below the pointer, and in the opposite
// order in one that opens above it. With too little room on either side, they are shared out between both.
// What is not visible is left out of the menu, and so is a group without anything visible.
public class NearestFirstMenuFlyout : FAMenuFlyout
{
    private List<Control[]>? _groups;
    private bool _isAtPointer;
    private bool _usesOverlay;

    // What the menu holds since it opened last, with the nearest group first.
    internal IReadOnlyList<IReadOnlyList<Control>> VisibleGroups { get; private set; } = [];

    protected override bool ShowAtCore(Control placementTarget, bool showAtPointer = false)
    {
        _isAtPointer = showAtPointer;
        return base.ShowAtCore(placementTarget, showAtPointer);
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        _groups ??= ReadGroups();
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
    private List<Control[]> ReadGroups()
    {
        var groups = new List<Control[]>();
        var group = new List<Control>();
        foreach (Control item in Items.OfType<Control>().Append(new FAMenuFlyoutSeparator()))
        {
            if (item is not FAMenuFlyoutSeparator)
            {
                group.Add(item);
            }
            else if (group.Count > 0)
            {
                groups.Add([.. group]);
                group.Clear();
            }
        }

        return groups;
    }

    private void Place()
    {
        VisibleGroups = [.. _groups!.Select(group => group.Where(item => item.IsVisible).ToArray()).Where(group => group.Length > 0)];
        Show(0);
        VerticalOffset = 0;
        if (!_isAtPointer || Target is null || PointerRoom.Find(Target, _usesOverlay) is not { } room) return;

        NearestFirstMenuLayout layout = Measure();
        int groupsAbove = layout.CountGroupsAbove(room);
        if (groupsAbove > 0)
        {
            Show(groupsAbove);
            VerticalOffset = -layout.GetExtent(groupsAbove).Above;
        }
    }

    private void Show(int groupsAbove)
    {
        List<Control> items = NearestFirstMenuLayout.Arrange(VisibleGroups, groupsAbove, () => new FAMenuFlyoutSeparator());
        Items.Clear();
        foreach (Control item in items)
            Items.Add(item);
    }

    // Measured before the popup opens, so that it does not move once it is seen.
    private NearestFirstMenuLayout Measure()
    {
        var presenter = (FAMenuFlyoutPresenter)Popup.Child!;
        presenter.InvalidateMeasure();
        presenter.Measure(Size.Infinity);
        // Off the screen a measure stops short of making the containers.
        presenter.Presenter?.ApplyTemplate();
        Control[] items = [.. presenter.GetRealizedContainers()];
        foreach (Control item in items)
            item.Measure(Size.Infinity);

        return new NearestFirstMenuLayout(
            presenter.BorderThickness.Top + presenter.Padding.Top,
            items.OfType<FAMenuFlyoutSeparator>().FirstOrDefault()?.DesiredSize.Height ?? 0,
            [.. VisibleGroups.Select(group => group.Sum(item => item.DesiredSize.Height))]);
    }
}
