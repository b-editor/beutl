using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Dock.Model.Core;
using Orientation = Avalonia.Layout.Orientation;
using PaneStack = Dock.Controls.ProportionalStackPanel.ProportionalStackPanel;

namespace Beutl.Views.Dock;

// The panes of one split, in place of the ItemsControl in Dock's own template. The panel that lays them out stays Dock's and
// puts each pane where it goes at once. It is the pane that takes its time, so only what moves is laid out on a frame.
internal sealed class DockPanesControl : ItemsControl
{
    // What had a share of the split at the end of the last layout pass.
    private IDockable[] _settled = [];

    protected override Type StyleKeyOverride => typeof(ItemsControl);

    // What the split is in, or null for the outermost one.
    public DockPane? Pane { get; private set; }

    public DockPaneMotion? Motion { get; private set; }

    public IDockable? Model => DataContext as IDockable;

    public IEnumerable<DockPane> Panes => ItemsPanelRoot?.Children.OfType<DockPane>() ?? [];

    public bool IsSideways => ItemsPanelRoot is PaneStack { Orientation: Orientation.Horizontal };

    // How many splits it is in.
    public int Depth => Pane is { } outer ? outer.Split.Depth + 1 : 0;

    // Where the layout has the split, in the coordinates of the outermost one.
    public Point Origin => Pane?.Goal.Position ?? default;

    // Whether a pane has come, gone or changed places since the last layout pass.
    public bool IsRearranged => !_settled.SequenceEqual(Shares);

    private IEnumerable<IDockable> Shares => Panes.Where(pane => pane.TakesRoom).Select(pane => pane.Model!);

    // Whether the splitter has a pane on both sides.
    public bool Separates(DockPane splitter)
    {
        bool isPast = false;
        bool hasBefore = false;
        foreach (DockPane pane in Panes)
        {
            if (pane == splitter)
                isPast = true;
            else if (pane.TakesRoom && isPast)
                return hasBefore;
            else
                hasBefore |= pane.TakesRoom;
        }

        return false;
    }

    public void InvalidatePanes()
    {
        foreach (DockPane pane in Panes)
            pane.InvalidateArrange();
    }

    // The layout pass has ended.
    public void EndPass() => _settled = [.. Shares];

    // Draws the layer over the panes, or no longer.
    public void ShowLayer(Control layer)
    {
        VisualChildren.Add(layer);
        InvalidateMeasure();
    }

    public void HideLayer(Control layer) => VisualChildren.Remove(layer);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Pane is null)
            Motion?.Resize(availableSize);
        return base.MeasureOverride(availableSize);
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) =>
        new DockPane(this);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Pane = this.FindAncestorOfType<DockPane>();
        if (Pane is not null)
            Pane.Inner = this;
        // The panes in it are shown outside of it on the way, and only the dock cuts them off.
        ClipToBounds = Pane is null;
        Motion = DockPaneMotion.For(this);
        Motion?.Attach(this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Pane?.Inner == this)
            Pane.Inner = null;
        Motion?.Detach(this);
        _settled = [];
    }
}
