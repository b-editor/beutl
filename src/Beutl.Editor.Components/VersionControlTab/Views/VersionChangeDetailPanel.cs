using Avalonia;
using Avalonia.Controls;

namespace Beutl.Editor.Components.VersionControlTab.Views;

// Lays out a change's path and its old and new values in one line: the first child is the path, the others the values,
// which keep to the right. The path gives up its width first; values that still do not fit trim their text alike.
internal sealed class VersionChangeDetailPanel : Panel
{
    public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<
        VersionChangeDetailPanel,
        double
    >(nameof(Spacing), 4);

    public static readonly StyledProperty<double> PathSpacingProperty = AvaloniaProperty.Register<
        VersionChangeDetailPanel,
        double
    >(nameof(PathSpacing), 12);

    static VersionChangeDetailPanel()
    {
        AffectsMeasure<VersionChangeDetailPanel>(SpacingProperty, PathSpacingProperty);
    }

    // Between two values, and between a swatch and its value.
    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    public double PathSpacing
    {
        get => GetValue(PathSpacingProperty);
        set => SetValue(PathSpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double available = availableSize.Width;
        var unbounded = new Size(double.PositiveInfinity, availableSize.Height);
        double valuesWidth = 0;
        double height = 0;
        int visibleValues = 0;
        for (int i = 1; i < Children.Count; i++)
        {
            Control child = Children[i];
            if (!child.IsVisible)
            {
                continue;
            }

            child.Measure(unbounded);
            valuesWidth += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
            visibleValues++;
        }

        double spacing = Math.Max(0, visibleValues - 1) * Spacing;
        valuesWidth += spacing;
        Control? path = Children.Count > 0 && Children[0].IsVisible ? Children[0] : null;
        double gap = path is not null && visibleValues > 0 ? PathSpacing : 0;
        if (valuesWidth + gap <= available)
        {
            if (path is null)
            {
                return new Size(valuesWidth, height);
            }

            path.Measure(new Size(available - valuesWidth - gap, availableSize.Height));
            return new Size(path.DesiredSize.Width + gap + valuesWidth, Math.Max(height, path.DesiredSize.Height));
        }

        path?.Measure(new Size(0, availableSize.Height));
        // Only values that do not fit need their texts and the width of the rest, as measured above.
        var texts = new List<Control>();
        double fixedWidth = 0;
        for (int i = 1; i < Children.Count; i++)
        {
            Control child = Children[i];
            if (!child.IsVisible)
            {
                continue;
            }

            if (child is TextBlock)
            {
                texts.Add(child);
            }
            else
            {
                fixedWidth += child.DesiredSize.Width;
            }
        }

        TrimTexts(texts, Math.Max(0, available - fixedWidth - spacing), availableSize.Height);
        return new Size(available, height);
    }

    // The narrowest texts keep their width, and the others share what is left equally.
    private static void TrimTexts(List<Control> texts, double budget, double height)
    {
        texts.Sort(static (x, y) => x.DesiredSize.Width.CompareTo(y.DesiredSize.Width));
        for (int i = 0; i < texts.Count; i++)
        {
            Control text = texts[i];
            double width = Math.Min(text.DesiredSize.Width, budget / (texts.Count - i));
            text.Measure(new Size(width, height));
            budget -= text.DesiredSize.Width;
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Control? path = Children.Count > 0 && Children[0].IsVisible ? Children[0] : null;
        double valuesWidth = 0;
        int visibleValues = 0;
        for (int i = 1; i < Children.Count; i++)
        {
            if (Children[i].IsVisible)
            {
                valuesWidth += Children[i].DesiredSize.Width;
                visibleValues++;
            }
        }

        valuesWidth += Math.Max(0, visibleValues - 1) * Spacing;
        path?.Arrange(Center(path, 0, finalSize.Height));
        double x = Math.Max(path?.DesiredSize.Width ?? 0, finalSize.Width - valuesWidth);
        bool first = true;
        for (int i = 1; i < Children.Count; i++)
        {
            Control child = Children[i];
            if (!child.IsVisible)
            {
                continue;
            }

            if (!first)
            {
                x += Spacing;
            }

            child.Arrange(Center(child, x, finalSize.Height));
            x += child.DesiredSize.Width;
            first = false;
        }

        return finalSize;
    }

    private static Rect Center(Control child, double x, double height) =>
        new(x, Math.Max(0, (height - child.DesiredSize.Height) / 2), child.DesiredSize.Width, child.DesiredSize.Height);
}
