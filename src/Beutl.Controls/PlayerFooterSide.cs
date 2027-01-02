using Avalonia;
using Avalonia.Controls;

namespace Beutl.Controls;

// A row of controls at the trailing end of the player's footer. The first of them is left out where the footer would otherwise
// take a second row, which makes the frame smaller.
internal sealed class PlayerFooterSide : Panel
{
    public const double Spacing = 8;

    public bool LeavesOutFirst { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0, height = 0, first = 0;
        int count = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            Control child = Children[i];
            child.Measure(Size.Infinity);
            if (!child.IsVisible) continue;

            width += child.DesiredSize.Width + (count++ > 0 ? Spacing : 0);
            height = Math.Max(height, child.DesiredSize.Height);
            if (i == 0) first = child.DesiredSize.Width + Spacing;
        }

        LeavesOutFirst = first > 0 && width > availableSize.Width;
        return new Size(LeavesOutFirst ? width - first : width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            Control child = Children[i];
            if (!child.IsVisible) continue;

            bool isLeftOut = i == 0 && LeavesOutFirst;
            if (i == 0) child.Opacity = isLeftOut ? 0 : 1;
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, finalSize.Height));
            if (!isLeftOut) x += child.DesiredSize.Width + Spacing;
        }

        return finalSize;
    }
}
