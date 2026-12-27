using Avalonia;
using Avalonia.Controls;

namespace Beutl.Controls.PropertyEditors;

// The choices of a segmented switch over the whole width it has: each gets what its text needs and an equal part of the rest.
// Where that is too much, the widest are cut short first.
internal sealed class SegmentsPanel : Panel
{
    private double[] _needs = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        Control[] segments = Segments();
        foreach (Control segment in segments)
            segment.Measure(availableSize.WithWidth(double.PositiveInfinity));

        _needs = [.. segments.Select(segment => segment.DesiredSize.Width)];
        double needed = _needs.Sum();
        if (needed > availableSize.Width)
        {
            foreach ((Control segment, double width) in segments.Zip(Share(availableSize.Width)))
                segment.Measure(availableSize.WithWidth(width));
        }

        return new Size(
            double.IsFinite(availableSize.Width) ? availableSize.Width : needed,
            segments.Select(segment => segment.DesiredSize.Height).DefaultIfEmpty().Max());
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        foreach ((Control segment, double width) in Segments().Zip(Share(finalSize.Width)))
        {
            segment.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }

        return finalSize;
    }

    private Control[] Segments() => [.. Children.Where(child => child.IsVisible)];

    private IEnumerable<double> Share(double width)
    {
        double rest = width - _needs.Sum();
        if (rest >= 0) return _needs.Select(need => need + (rest / _needs.Length));

        // None gets more than this, so that together they take the width there is.
        double limit = 0;
        double left = width;
        double[] sorted = [.. _needs.Order()];
        for (int i = 0; i < sorted.Length; i++)
        {
            limit = left / (sorted.Length - i);
            if (sorted[i] >= limit) break;
            left -= sorted[i];
        }

        return _needs.Select(need => Math.Min(need, limit));
    }
}
