using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Dock.Avalonia.Controls;

namespace Beutl.Views.Dock;

// Where the pointer has to be for one of the drop zones. Dock asks for the zone as soon as the pointer enters a pane, when its
// target still has the size of the pane before. It makes the areas opaque right before that, so they are laid out then.
internal sealed class DropArea : Panel
{
    // How far an area at an edge of the window reaches into the panes. It starts at the edge, on this side of the names of the
    // tools that hide there, where nothing can be dropped. NaN for the areas in a pane.
    public double Depth { get; set; } = double.NaN;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != OpacityProperty || Opacity == 0 || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        if (!double.IsNaN(Depth))
            ReachIntoPanes();
        topLevel.UpdateLayout();
    }

    private void ReachIntoPanes()
    {
        if (
            TemplatedParent is not Visual target
            || AdornerLayer.GetAdornedElement(target) is not { } dock
            || dock.FindDescendantOfType<PinnedDockHostPanel>() is not { } panes
            || panes.TranslatePoint(default, dock) is not { } at
        )
        {
            return;
        }

        if (HorizontalAlignment == HorizontalAlignment.Left)
            Width = at.X + Depth;
        else if (HorizontalAlignment == HorizontalAlignment.Right)
            Width = dock.Bounds.Width - at.X - panes.Bounds.Width + Depth;
        else if (VerticalAlignment == VerticalAlignment.Top)
            Height = at.Y + Depth;
        else if (VerticalAlignment == VerticalAlignment.Bottom)
            Height = dock.Bounds.Height - at.Y - panes.Bounds.Height + Depth;
    }
}
