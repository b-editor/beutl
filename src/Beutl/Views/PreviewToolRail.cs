using Avalonia;
using Avalonia.Controls;

namespace Beutl.Views;

/// <summary>
/// The buttons at the edge of the preview, from top to bottom. What does not fit into the height goes on in a
/// further column, so that every button stays in reach in a low preview.
/// </summary>
/// <remarks>
/// The buttons of a <see cref="PreviewToolRailGroup"/> flow with the others. A child with the class
/// <c>separator</c> divides them into sections. A section stays in one column if a column has the room for it, and
/// its separator shows only below another section.
/// </remarks>
internal sealed class PreviewToolRail : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (Control child in Children)
            child.Measure(Size.Infinity);

        double width = 0, height = 0;
        foreach (List<Control> column in GetColumns(availableSize.Height))
        {
            width += column.Max(c => c.DesiredSize.Width);
            height = Math.Max(height, column.Sum(c => c.DesiredSize.Height));
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var places = new Dictionary<Control, Rect>();
        double x = 0;
        foreach (List<Control> column in GetColumns(finalSize.Height))
        {
            double y = 0, width = column.Max(c => c.DesiredSize.Width);
            foreach (Control child in column)
            {
                places.Add(child, new Rect(x, y, width, child.DesiredSize.Height));
                y += child.DesiredSize.Height;
            }

            x += width;
        }

        foreach (Control child in Children)
        {
            if (child is PreviewToolRailGroup group)
                group.ArrangeIn(finalSize, places);
            else
                child.Arrange(places.GetValueOrDefault(child));
        }

        return finalSize;
    }

    private List<List<Control>> GetColumns(double height)
    {
        List<List<Control>> columns = [];
        double bottom = 0;

        void StartColumn()
        {
            columns.Add([]);
            bottom = 0;
        }

        // The height comes rounded to whole device pixels.
        bool Fits(double added) => bottom + added <= height + 0.5;

        foreach ((Control? separator, List<Control> buttons) in GetSections())
        {
            double gap = separator?.DesiredSize.Height ?? 0;
            if (columns.Count == 0 || !Fits(gap + buttons.Sum(b => b.DesiredSize.Height)))
            {
                StartColumn();
            }
            else if (separator is not null)
            {
                columns[^1].Add(separator);
                bottom += gap;
            }

            foreach (Control button in buttons)
            {
                if (bottom > 0 && !Fits(button.DesiredSize.Height))
                    StartColumn();

                columns[^1].Add(button);
                bottom += button.DesiredSize.Height;
            }
        }

        return columns;
    }

    private List<(Control? Separator, List<Control> Buttons)> GetSections()
    {
        List<(Control? Separator, List<Control> Buttons)> sections = [(null, [])];
        foreach (Control child in Children.SelectMany(GetFlow))
        {
            if (child.Classes.Contains("separator"))
                sections.Add((child, []));
            else
                sections[^1].Buttons.Add(child);
        }

        sections.RemoveAll(s => s.Buttons.Count == 0);
        return sections;
    }

    private static IEnumerable<Control> GetFlow(Control child)
        => !child.IsVisible ? [] : child is PreviewToolRailGroup group ? group.Children.Where(c => c.IsVisible) : [child];
}

/// <summary>Buttons of a <see cref="PreviewToolRail"/> that come and go together. The rail places them.</summary>
internal sealed class PreviewToolRailGroup : Panel
{
    private Dictionary<Control, Rect> _places = [];

    internal void ArrangeIn(Size rail, Dictionary<Control, Rect> places)
    {
        _places = places;
        InvalidateArrange();
        Arrange(new Rect(rail));
    }

    // The size in one column, so that the rail hears of every change.
    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0, height = 0;
        foreach (Control child in Children)
        {
            child.Measure(Size.Infinity);
            width = Math.Max(width, child.DesiredSize.Width);
            height += child.DesiredSize.Height;
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (Control child in Children)
            child.Arrange(_places.GetValueOrDefault(child));

        return finalSize;
    }
}
