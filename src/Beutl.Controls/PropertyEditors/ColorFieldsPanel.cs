using Avalonia;
using Avalonia.Controls;

namespace Beutl.Controls.PropertyEditors;

// The row of fields below a color picker: a field before the color, the color, a field after it and the opacity, of which those
// that are not there are hidden. The color and the field after it have half of the row each, as other fields that share one.
internal sealed class ColorFieldsPanel : Panel
{
    private const double Gap = PropertyFieldPanel.ColumnGap;
    // Of a name and a percentage, and of a percentage alone.
    private const double LeadingWidth = 96;
    private const double OpacityWidth = 76;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 0;
        double height = 0;
        foreach ((Control field, Rect place) in Places(width))
        {
            field.Measure(new Size(place.Width, availableSize.Height));
            height = Math.Max(height, field.DesiredSize.Height);
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach ((Control field, Rect place) in Places(finalSize.Width))
            field.Arrange(place.WithHeight(finalSize.Height));

        return finalSize;
    }

    private IEnumerable<(Control Field, Rect Place)> Places(double width)
    {
        if (Children is not [{ } leading, { } color, { } trailing, { } opacity]) yield break;

        double start = leading.IsVisible ? LeadingWidth + Gap : 0;
        double end = trailing.IsVisible ? (width - start + Gap) / 2 : opacity.IsVisible ? OpacityWidth + Gap : 0;
        if (leading.IsVisible) yield return (leading, new Rect(0, 0, LeadingWidth, 0));
        yield return (color, new Rect(start, 0, Math.Max(width - start - end, 0), 0));
        if (trailing.IsVisible) yield return (trailing, new Rect(width - end + Gap, 0, Math.Max(end - Gap, 0), 0));
        else if (opacity.IsVisible) yield return (opacity, new Rect(width - end + Gap, 0, OpacityWidth, 0));
    }
}
