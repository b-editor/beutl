using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.LogicalTree;

namespace Beutl.Controls.PropertyEditors;

// The row of fields below a color picker: a field before the color, the color, a field after it and the opacity, of which those
// that are not there are hidden. The color and the field after it have half of the row each, as other fields that share one, or a
// row each where the name of that field needs more.
internal sealed class ColorFieldsPanel : Panel
{
    private const double Gap = PropertyFieldPanel.ColumnGap;
    // Of a name and a percentage, and of a percentage alone.
    private const double LeadingWidth = 96;
    private const double OpacityWidth = 76;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 0;
        Cell[] cells = [.. Cells(width)];
        foreach (Cell cell in cells)
            cell.Field.Measure(new Size(cell.Width, double.PositiveInfinity));

        int rows = RowsOf(cells);
        return new Size(width, (rows * cells.Select(cell => cell.Field.DesiredSize.Height).DefaultIfEmpty().Max()) + ((rows - 1) * Gap));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Cell[] cells = [.. Cells(finalSize.Width)];
        int rows = RowsOf(cells);
        double height = Math.Max((finalSize.Height - ((rows - 1) * Gap)) / rows, 0);
        foreach (Cell cell in cells)
            cell.Field.Arrange(new Rect(cell.X, cell.Row * (height + Gap), cell.Width, height));

        return finalSize;
    }

    private static int RowsOf(Cell[] cells) => cells.Select(cell => cell.Row).DefaultIfEmpty().Max() + 1;

    private IEnumerable<Cell> Cells(double width)
    {
        if (Children is not [{ } leading, { } color, { } trailing, { } opacity]) yield break;

        double start = leading.IsVisible ? LeadingWidth + Gap : 0;
        double half = (width - start - Gap) / 2;
        bool isBelow = trailing.IsVisible && !FitsIn(trailing, half);
        double end = trailing.IsVisible ? isBelow ? 0 : half + Gap : opacity.IsVisible ? OpacityWidth + Gap : 0;
        if (leading.IsVisible) yield return new Cell(leading, 0, 0, LeadingWidth);
        yield return new Cell(color, 0, start, Math.Max(width - start - end, 0));
        if (isBelow) yield return new Cell(trailing, 1, 0, width);
        else if (trailing.IsVisible) yield return new Cell(trailing, 0, width - half, Math.Max(half, 0));
        else if (opacity.IsVisible) yield return new Cell(opacity, 0, width - OpacityWidth, OpacityWidth);
    }

    private static bool FitsIn(Control field, double width)
        => (field as ContentPresenter)?.Content is not Control content
           || content.GetSelfAndLogicalDescendants().OfType<PropertyEditor>().FirstOrDefault() is not { SharedValueWidth: { } value } editor
           || PropertyFieldPanel.MeasureName(editor, editor.FieldName) + value <= width;

    private readonly record struct Cell(Control Field, int Row, double X, double Width);
}
