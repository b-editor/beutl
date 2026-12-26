using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Dock.Model.Controls;
using Dock.Model.Core;
using PaneStack = Dock.Controls.ProportionalStackPanel.ProportionalStackPanel;

namespace Beutl.Views.Dock;

// What a split holds: a pane, a splitter between two, or another split. The split puts it where the layout has it, and a pane
// goes there over time when one has come or gone in the dock. Otherwise it follows its split at once, as while a splitter is
// dragged or the window is resized. A split in a split takes its new size at once, and only the panes in it move.
//
// What a pane holds is laid out at the size it has on the way, like on the drag of a splitter. Only a pane that opens is laid
// out once, at the size it will have, and uncovered: a timeline that grew from no height at all would make its clips on the
// way.
internal sealed class DockPane(DockPanesControl split) : ContentPresenter, IDockPictureKeeper
{
    private PanePlace? _place;

    protected override Type StyleKeyOverride => typeof(ContentPresenter);

    public DockPanesControl Split => split;

    // The split in it, if that is what it holds.
    public DockPanesControl? Inner { get; set; }

    public IDockable? Model { get; private set; }

    public bool IsSplitter => Model is IProportionalDockSplitter;

    // Whether it gets a share of its split.
    public bool TakesRoom => Model is not null && !IsSplitter && IsVisible && !PaneStack.GetIsCollapsed(this);

    // Where the layout has it, in the coordinates of the outermost split.
    public Rect Goal { get; private set; }

    public bool IsMoving => _place is { IsMoving: true };

    // The only pane has none beside it to take its room, as in a floating window that closes with it.
    public bool WantsPicture =>
        _place is not null && split.Motion is { CanMove: true } motion && motion.HasOthers(_place);

    public void KeepPicture(RenderTargetBitmap picture, Point at)
    {
        if (_place is null || split.Motion is not { } motion)
        {
            picture.Dispose();
            return;
        }

        _place.Keep(picture, at);
        motion.ExpectPass();
    }

    // Lets the panes of the split in it show outside of it on their way.
    public void LetOut(bool moves)
    {
        if (moves)
            ClipToBounds = false;
        else
            ClearValue(ClipToBoundsProperty);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == ContentProperty)
        {
            // The container goes to waste, though what it held may be put in another one.
            LeavePlace();
            Model = change.NewValue as IDockable;
        }
        else if (
            (change.Property == PaneStack.IsCollapsedProperty || change.Property == IsVisibleProperty) && !TakesRoom
        )
        {
            LeavePlace();
        }

        base.OnPropertyChanged(change);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        LeavePlace();
    }

    protected override Size MeasureCore(Size availableSize)
    {
        if (split.Motion is not { } motion || !TakesRoom || Model is IProportionalDock)
            return base.MeasureCore(availableSize);

        motion.ExpectPass();
        if (!motion.Glides || motion.Find(Model!) is not { Opens: false, Closes: false } place)
            return base.MeasureCore(availableSize);

        base.MeasureCore(LayoutHelper.RoundLayoutSizeUp(place.Edges.Rect.Size, LayoutHelper.GetLayoutScale(this)));
        // The split has no use for the size on the way and would lay itself out anew for each.
        return availableSize;
    }

    protected override void ArrangeCore(Rect finalRect)
    {
        bool hasRoom = IsSplitter ? split.Separates(this) : TakesRoom;
        // Dock puts the splitter beside an empty pane at the end of a split outside of it.
        if (IsSplitter && !hasRoom)
            finalRect = default;

        Rect goal = finalRect.Translate((Vector)split.Origin);
        bool shifts = goal.Position != Goal.Position;
        Goal = goal;
        if (split.Motion is not { } motion || !hasRoom || Model is IProportionalDock)
        {
            // The panes in it are shown where they are in the dock, wherever the split goes.
            if (shifts)
                Inner?.InvalidatePanes();
            LeavePlace();
            base.ArrangeCore(finalRect);
            return;
        }

        _place = motion.Put(this, goal);
        if (!_place.IsMoving)
        {
            base.ArrangeCore(finalRect);
            return;
        }

        // Its least size would keep a pane that opens from being smaller.
        Rect shown = _place.Edges.ToPixels(LayoutHelper.GetLayoutScale(this)).Translate(-(Vector)split.Origin);
        ArrangeOverride(shown.Size);
        Bounds = shown;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_place is not { Opens: true, IsMoving: true } place || Child is not { } child)
            return base.ArrangeOverride(finalSize);

        // It comes in with the edge that moves: from the left for one whose left edge is where it stays.
        double x = IsThere(place.Edges.Rect.Left, Goal.Left) ? finalSize.Width - Goal.Width : 0;
        double y = IsThere(place.Edges.Rect.Top, Goal.Top) ? finalSize.Height - Goal.Height : 0;
        child.Arrange(new Rect(new Point(x, y), Goal.Size));
        return finalSize;
    }

    private static bool IsThere(double value, double goal) => Math.Abs(value - goal) < 0.3;

    // Gives up the place, which the motion keeps until the layout pass has ended, for another control of what this one held.
    private void LeavePlace()
    {
        if (_place is null)
            return;

        split.Motion?.Leave(_place, this);
        _place = null;
    }
}
