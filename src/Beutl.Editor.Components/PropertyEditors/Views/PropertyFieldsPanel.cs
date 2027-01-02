using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// What a field needs to share a row with another: its whole name and, beside it, ValueWidth. StartsPair is true for the first
// of the properties that belong together, such as a width and a height, which share a row of their own.
public sealed record SharedRowField(string? Name, double ValueWidth, bool StartsPair = false)
{
    // What stands behind the value. ValueWidth has room for a short one.
    internal string? Unit { get; init; }
}

// A field with several numbers and what they are called. Three and more make a row of a table. HasButton is whether it has the
// button for keyframes.
internal sealed record NumbersRowField(string? Name, string Letters, int Count, bool HasButton)
{
    public bool IsTable => Count > 2;
}

// Lays out the fields of a section of the element panel. Two that can share a row do, in the order they come; any other takes
// a row of its own, as does one whose name is too long for half a row or that has no other to share with.
public sealed partial class PropertyFieldsPanel : Panel
{
    internal const double Gap = PropertyFieldPanel.ColumnGap;
    // Between the rows of a node.
    internal const double NodeGap = 4;
    internal const double MinTwoColumnsWidth = 300;
    private const double ShortUnitWidth = 7.5;

    internal static readonly ITemplate<Panel?> Template = new FuncTemplate<Panel?>(() => new PropertyFieldsPanel());

    private readonly Dictionary<string, double> _nameWidths = [];
    // Of the fields with two numbers that end in the middle of the panel, and of those that end at its edge.
    private readonly NumberColumns _middleColumns = new();
    private readonly NumberColumns _edgeColumns = new();
    private Control? _between;

    // Lays control over the gap between the first two fields that share a row, without taking room from them. The control
    // has a fixed width and height.
    internal void AddBetween(Control control)
    {
        _between = control;
        control.ZIndex = 1;
        // The gap takes the pointer too, so that the control over it stays while the pointer goes there.
        Background = Avalonia.Media.Brushes.Transparent;
        LogicalChildren.Add(control);
        VisualChildren.Add(control);
        InvalidateMeasure();
    }

    static PropertyFieldsPanel()
    {
        AffectsMeasure<PropertyFieldsPanel>(PropertyFieldPanel.IndentProperty, SharesNarrowRowsProperty, RowStartsProperty, IsInNodeProperty);
        SharedRowProperty.Changed.AddClassHandler<Control>((control, _) => Invalidate(control));
        NumbersRowProperty.Changed.AddClassHandler<Control>((control, _) => Invalidate(control));

        static void Invalidate(Control control) => control.FindAncestorOfType<PropertyFieldsPanel>()?.InvalidateMeasure();
    }

    // What the control needs to share a row, or null for one that takes a row of its own.
    [GeneratedAttachedProperty]
    public static partial SharedRowField? GetSharedRow(Control control);

    [GeneratedAttachedProperty]
    internal static partial NumbersRowField? GetNumbersRow(Control control);

    // Whether the fields in control belong to a node. Each has a row of its own there however wide the node is, as its port is at
    // the edge beside it, and the rows are closer together.
    [GeneratedAttachedProperty(Inherits = true)]
    internal static partial bool GetIsInNode(Control control);

    // Whether two fields that can share a row do so however narrow it is, as the first and the last value of a movement.
    [GeneratedStyledProperty]
    public partial bool SharesNarrowRows { get; set; }

    // The items whose fields never follow another in its row, as what they belong to starts there.
    [GeneratedStyledProperty]
    internal partial IReadOnlyCollection<object>? RowStarts { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextElement.FontFamilyProperty || change.Property == TextElement.FontSizeProperty)
        {
            _nameWidths.Clear();
            InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        PlaceNumbers(availableSize.Width);
        _between?.Measure(Size.Infinity);
        // One that has never been measured does not tell the panel when its field shows.
        foreach (Control hidden in Children.Where(child => !IsShown(child)))
            hidden.Measure(availableSize);
        double height = 0;
        double width = 0;
        foreach (Row row in Rows(availableSize.Width))
        {
            double rowHeight = 0;
            foreach (Cell cell in row.Cells)
            {
                cell.Control.Measure(new Size(cell.Width, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, cell.Control.DesiredSize.Height);
                width = Math.Max(width, cell.Control.DesiredSize.Width);
            }

            height += (height > 0 ? GapAbove(row) : 0) + rowHeight;
        }

        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        Rect? gap = null;
        foreach (Row row in Rows(finalSize.Width))
        {
            if (y > 0) y += GapAbove(row);
            double rowHeight = row.Cells.Max(cell => cell.Control.DesiredSize.Height);
            foreach (Cell cell in row.Cells)
                cell.Control.Arrange(new Rect(cell.X, y, cell.Width, rowHeight));
            if (_between is not null && gap is null && row.Cells is [var left, var right])
            {
                double middle = (left.X + left.Width + right.X) / 2;
                gap = new Rect(
                    Math.Round(middle - _between.Width / 2), Math.Round(y + (rowHeight - _between.Height) / 2), _between.Width, _between.Height);
            }

            y += rowHeight;
        }

        if (_between is not null)
        {
            _between.IsVisible = gap is not null;
            if (gap is { } place) _between.Arrange(place);
        }

        return finalSize;
    }

    private IEnumerable<Row> Rows(double width)
    {
        double indent = PropertyFieldPanel.GetIndent(this);
        bool twoColumns = double.IsFinite(width) && !GetIsInNode(this) && (SharesNarrowRows || width + indent >= MinTwoColumnsWidth);
        double second = (width + indent - Gap) / 2;
        double first = second - indent;
        Control? waiting = null;
        foreach (Control child in Children)
        {
            if (!IsShown(child)) continue;

            SharedRowField? field = twoColumns ? SharedRowOf(Content(child)) : null;
            double needed = field is null ? double.PositiveInfinity
                : SharesNarrowRows ? 0
                : MeasureName(field.Name) + field.ValueWidth + MeasureLongUnit(field.Unit);
            if (waiting is not null && needed <= second && !field!.StartsPair && !StartsRow(child))
            {
                yield return new Row([new Cell(waiting, 0, first), new Cell(child, first + Gap, second)]);
                waiting = null;
                continue;
            }

            if (waiting is not null)
                yield return new Row([new Cell(waiting, 0, width)]);
            waiting = needed <= first ? child : null;
            if (waiting is null)
                yield return new Row([new Cell(child, 0, width)]);
        }

        if (waiting is not null)
            yield return new Row([new Cell(waiting, 0, width)]);
    }

    // Numbers stand under each other: those of all tables with as many columns, and those of all fields with two that end at the
    // same edge. Rows of a table that follow each other with the same letters are one table.
    private void PlaceNumbers(double width)
    {
        if (!double.IsFinite(width)) return;

        (Control Control, NumbersRowField? Field)[] rows =
            [.. Children.Where(IsShown).Select(Content).Select(control => (control, GetNumbersRow(control)))];
        Dictionary<int, TableRow> tables = rows.Where(row => row.Field is { IsTable: true })
            .GroupBy(row => row.Field!.Count, row => row.Field!)
            .ToDictionary(fields => fields.Key, fields => VectorFieldPanel.FindTable(
                fields.Key, width, fields.Max(field => MeasureName(field.Name)), fields.Any(field => field.HasButton)));
        for (int i = 0; i < rows.Length; i++)
        {
            VectorFieldPanel.SetTableRow(rows[i].Control, rows[i].Field is { IsTable: true } field
                ? tables[field.Count] with { JoinsAbove = Joins(i - 1, i), JoinsBelow = Joins(i, i + 1) }
                : null);
        }

        foreach (Control hidden in Children.Where(child => !IsShown(child)))
            VectorFieldPanel.SetColumns((hidden as ContentPresenter)?.Child ?? hidden, null);
        foreach (Cell cell in Rows(width).SelectMany(row => row.Cells))
        {
            Control control = Content(cell.Control);
            VectorFieldPanel.SetColumns(control, GetNumbersRow(control) is { IsTable: false }
                ? cell.X + cell.Width < width ? _middleColumns : _edgeColumns
                : null);
        }

        bool Joins(int above, int below)
            => above >= 0 && below < rows.Length
               && rows[above].Field is { IsTable: true } field && !tables[field.Count].IsNarrow
               && field.Letters == rows[below].Field?.Letters;
    }

    private double GapAbove(Row row)
        => VectorFieldPanel.GetTableRow(Content(row.Cells[0].Control)) is { JoinsAbove: true } ? VectorFieldPanel.RowGap : GapIn(this);

    // Between the rows of fields in control.
    internal static double GapIn(Control control) => GetIsInNode(control) ? NodeGap : Gap;

    // What editor needs to share a row, or null for one that takes a row of its own.
    internal static SharedRowField? CreateSharedRow(PropertyEditor editor, bool startsPair = false)
        => editor.SharedValueWidth is { } width
            ? new SharedRowField(editor.FieldName, width, startsPair)
            : null;

    // An editor that a view has in its markup says for itself what it needs. Those that the registry makes are told.
    private static SharedRowField? SharedRowOf(Control control)
        => GetSharedRow(control) ?? (control is PropertyEditor editor ? CreateSharedRow(editor) : null);

    private double MeasureName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return 0;
        if (_nameWidths.TryGetValue(name, out double width)) return width;

        return _nameWidths[name] = PropertyFieldPanel.MeasureName(this, name);
    }

    // What a unit takes beyond the room that the usual width of a number has for one, which a degree sign fits in.
    private double MeasureLongUnit(string? unit)
        => string.IsNullOrEmpty(unit) ? 0 : Math.Max(MeasureName(unit) - PropertyFieldPanel.NameMargin - ShortUnitWidth, 0);

    private bool StartsRow(Control child) => child.DataContext is { } item && RowStarts?.Contains(item) == true;

    // A field with nothing to show hides itself, and not what is around it.
    private static bool IsShown(Control child)
        => child.IsVisible && Content(child) is { IsVisible: true } content
            && content is not PropertyLinkRow { PresentedControl.IsVisible: false };

    // The items control puts each field in a presenter, which makes it the first time it is measured.
    private static Control Content(Control child)
    {
        if (child is not ContentPresenter presenter) return child;

        presenter.ApplyTemplate();
        return presenter.Child ?? child;
    }

    private readonly record struct Cell(Control Control, double X, double Width);

    private readonly record struct Row(Cell[] Cells);
}
