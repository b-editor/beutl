using Avalonia;
using Avalonia.Controls;

namespace Beutl.Views;

// One line of text in three parts, whose middle one is cut off where there is no room for all of it. The parts stand on one line also
// when their characters come from different fonts.
internal sealed class CutTextPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        double room = availableSize.Width, above = 0, below = 0;
        foreach (TextBlock part in new[] { Children[0], Children[2], Children[1] }.Cast<TextBlock>())
        {
            part.Measure(new Size(Math.Max(0, room), availableSize.Height));
            room -= part.DesiredSize.Width;
            above = Math.Max(above, part.TextLayout.Baseline);
            below = Math.Max(below, part.DesiredSize.Height - part.TextLayout.Baseline);
        }

        return new Size(Children.Sum(part => part.DesiredSize.Width), above + below);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, baseline = Children.Cast<TextBlock>().Max(part => part.TextLayout.Baseline);
        foreach (TextBlock part in Children.Cast<TextBlock>())
        {
            part.Arrange(new Rect(new Point(x, baseline - part.TextLayout.Baseline), part.DesiredSize));
            x += part.DesiredSize.Width;
        }

        return finalSize;
    }
}
