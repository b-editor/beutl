using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;

namespace Beutl.Controls.PropertyEditors;

// Where a field with three or four numbers stands in the table that it makes with the rows around it: how far apart the columns
// are and how far from the edge of the field the last one ends, whether the name lies above the numbers and the letters before
// them for want of room, and which of its neighbors belong to the same table.
internal sealed record TableRow(double Step, double End, bool IsNarrow = false, bool JoinsAbove = false, bool JoinsBelow = false);

// The inside of a field with several numbers: its name, the numbers at its end and the menu behind them. Two numbers follow
// each other, as in "0, 6"; three and four stand in the columns of a table, whose letters VectorLetters writes above its first
// row. The box of each number reaches back to the number before it, and that of the first to the name, so that a drag moves
// something wherever it begins.
internal sealed partial class VectorFieldPanel : Panel
{
    // Between two rows of a table.
    internal const double RowGap = 2;

    // Between the outer edge of a field and its text.
    private const double Inset = 12;
    private const double Border = 1;
    // Of the button that adds and removes keyframes.
    private const double MenuWidth = 22;
    // Between the end of a number and the next, where the separator is.
    private const double NumberGap = 9;
    // Of the place that each of two numbers has, so that a single digit is not hard to hit.
    private const double LeastCell = 28;
    private const double LeastEditedCell = 24;
    // How much of the room behind a name the numbers may take before the name is cut short.
    private const double NameMarginSlack = 4;
    private const double NameMargin = 8;
    private const double LabelGap = 6;
    private const double ColumnGap = 6;
    // The same in a narrow table, where a letter follows.
    private const double NarrowColumnGap = 10;
    // Between a letter and the light of the number after it.
    private const double LetterGap = 1;
    private const double LightPadding = 4;
    private const double LightHeight = 21;
    private const double LightRadius = 5;
    // Of four digits and a sign, or two decimals.
    private const double NumberWidth = 43;
    private const int MostWidths = 64;

    // How long after the last change the numbers give back room that they need no more.
    internal static int SettleMilliseconds = 1000;

    // Behind the numbers that light up and the one being edited.
    private readonly List<Border> _lights = [];
    private readonly List<TextBlock> _separators = [];
    private readonly List<TextBlock> _mixedTexts = [];
    // Of the last texts, as each layout asks for the same ones in both of its passes.
    private readonly Dictionary<(string Text, Typeface Typeface, double Size), double> _widths = [];
    private TextBlock? _label;
    private FieldAccessory? _accessory;
    private VectorLetters? _letters;
    private NumberPlace[] _places = [];
    // Where the text of the first number starts, which can be further in than its place.
    private double _firstNumber;
    // What the name needs with its margins, which it does not always get.
    private double _name;
    // What the numbers would take as they are, and what they have.
    private (double[] Cells, int Decimals) _natural = ([], 0);
    private (double[] Cells, int Decimals) _held = ([], 0);
    private (double Width, int EditedNumber) _fitted;
    private long _changedAt;
    private DispatcherTimer? _settle;

    static VectorFieldPanel()
    {
        AffectsMeasure<VectorFieldPanel>(
            TableRowProperty, ColumnsProperty, PropertyFieldPanel.MixedTextProperty, HighlightProperty, EditedBackgroundProperty, EditedBorderProperty);
        ColumnsProperty.Changed.AddClassHandler<VectorFieldPanel>((panel, change) =>
            (change.OldValue as NumberColumns)?.Remove(panel));
    }

    // The same for the rows of a table, or null for a field on its own, which is a table of one row.
    [GeneratedAttachedProperty(Inherits = true)]
    internal static partial TableRow? GetTableRow(Control control);

    // Shared by the fields with two numbers that stand under each other.
    [GeneratedAttachedProperty(Inherits = true)]
    internal static partial NumberColumns? GetColumns(Control control);

    // Behind the number that a press or a drag here would change.
    [GeneratedStyledProperty]
    public partial IBrush? Highlight { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? EditedBackground { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? EditedBorder { get; set; }

    private VectorEditorBase? Editor => TemplatedParent as VectorEditorBase;

    private int Count => Children.Count - 2;

    private bool IsTable => Count > 2;

    private Control NamePart => Children[0];

    private Control Menu => Children[^1];

    // A list separates its numbers by what cannot be the decimal separator of one.
    internal static string Separator
        => CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator == "," ? ";" : ",";

    // The columns of a table with count numbers in rows as wide as width, the longest name of which, with its margins, is name.
    // hasButton is whether any of the rows has one for keyframes.
    internal static TableRow FindTable(int count, double width, double name, bool hasButton)
    {
        double most = count > 3 ? 54 : 92;
        double least = count > 3 ? 42 : 50;
        double end = hasButton ? Inset + MenuWidth : Inset;
        double step = Math.Min(most, (width - end - NumberWidth - Border - name) / (count - 1));
        return step >= least
            ? new TableRow(step, end)
            : new TableRow((width - end - Inset + NarrowColumnGap) / count, end, IsNarrow: true);
    }

    // Where the numbers of a table row end, from the outer edge of a field that is as wide as width.
    internal static double[] Ends(double width, int count, TableRow row)
        => [.. Enumerable.Range(0, count).Select(i => width - row.End - (count - 1 - i) * row.Step)];

    // After the pointer, the focus or the values have changed which numbers light up or how they read.
    internal void UpdateNumbers() => InvalidateMeasure();

    internal void SetAccessory(Control? accessory)
    {
        if (ReferenceEquals(_accessory?.Child, accessory)) return;

        if (_accessory is not null)
        {
            _accessory.Child = null;
            LogicalChildren.Remove(_accessory);
            VisualChildren.Remove(_accessory);
        }

        _accessory = FieldAccessory.Hold(accessory);
        if (_accessory is not null)
        {
            LogicalChildren.Add(_accessory);
            VisualChildren.Add(_accessory);
        }

        InvalidateMeasure();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        GetColumns(this)?.Remove(this);
        _settle?.Stop();
        _held = _natural;
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size unbounded = availableSize.WithWidth(double.PositiveInfinity);
        NamePart.Measure(unbounded);
        _name = NamePart.DesiredSize.Width;
        Menu.Measure(unbounded);
        if (!double.IsFinite(availableSize.Width))
        {
            double[] cells = Cells();
            foreach (Control box in Children.Skip(1).Take(Count))
                box.Measure(unbounded);
            return new Size(
                _name + cells.Sum() + (Count - 1) * NumberGap + Inset + Menu.DesiredSize.Width,
                Children.Max(child => child.DesiredSize.Height));
        }

        PlaceNumbers(availableSize.Width);
        NamePart.Measure(availableSize.WithWidth(NameWidth()));
        double height = Math.Max(NamePart.DesiredSize.Height, Menu.DesiredSize.Height);
        for (int i = 0; i < Count; i++)
        {
            Box(i).Measure(availableSize.WithWidth(_places[i].Width));
            height = Math.Max(height, Box(i).DesiredSize.Height);
        }

        foreach (Control part in _separators.Concat<Control>(_mixedTexts).Concat(_lights))
            part.Measure(unbounded);
        _label?.Measure(unbounded);
        _accessory?.Measure(unbounded);
        return new Size(availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        PlaceNumbers(finalSize.Width);
        double height = finalSize.Height;
        double name = NameWidth();
        // In a narrow table the name is in the line of the letters, above the field, and they are before the numbers.
        double nameHeight = NamePart.DesiredSize.Height;
        NamePart.Arrange(IsNarrow
            ? new Rect(0, VectorLetters.CenterInLine(nameHeight) - VectorLetters.LineHeight - Border, name, nameHeight)
            : new Rect(0, 0, name, height));
        _letters?.Arrange(new Rect(finalSize));
        for (int i = 0; i < Count; i++)
        {
            NumberPlace place = _places[i];
            // A box being edited has no more than its light, so that a long text stays off the number before.
            double from = Editor?.EditedNumber == i ? Math.Max(place.Start, i > 0 ? place.From + NumberGap : place.From) : place.From;
            Box(i).Arrange(new Rect(from, 0, Math.Max(place.End - from, 0), height));
            if (i < _mixedTexts.Count)
                _mixedTexts[i].Arrange(new Rect(place.End - _mixedTexts[i].DesiredSize.Width, 0, _mixedTexts[i].DesiredSize.Width, height));
            if (i < _separators.Count)
                _separators[i].Arrange(new Rect(place.End, 0, _separators[i].DesiredSize.Width, height));
            if (i < _lights.Count)
            {
                double left = Math.Max(Math.Max(place.Start, from) - LightPadding, i == 0 && _label is { IsVisible: true } ? LabelEnd() : 0);
                _lights[i].Arrange(new Rect(
                    left, Math.Round((height - LightHeight) / 2), place.End + LightPadding - left, LightHeight));
            }
        }

        _label?.Arrange(new Rect(LabelStart(), 0, _label.DesiredSize.Width, height));
        _accessory?.Place(AccessoryEnd(), height, HasAccessoryRoom());
        double end = Menu.DesiredSize.Width;
        Menu.Arrange(new Rect(finalSize.Width - end, 0, end, height));
        return finalSize;
    }

    private bool IsNarrow => Editor?.FieldRow is { IsNarrow: true };

    // Where each number lies, and where its box starts.
    private void PlaceNumbers(double width)
    {
        if (IsTable)
            PlaceInTable(width);
        else
            PlaceInLine(width);

        UpdateTexts();
        UpdateLights();
    }

    private void PlaceInTable(double width)
    {
        bool hasButton = Menu.DesiredSize.Width > 0;
        // More than the button for keyframes can follow the numbers, which moves the letters above them as well.
        double more = Math.Max(Menu.DesiredSize.Width - MenuWidth, 0);
        TableRow row = GetTableRow(this) ?? FindTable(Count, width - more + 2 * Border, _name, hasButton);
        if (hasButton) row = row with { End = Math.Max(row.End, Inset + MenuWidth) + more };
        if (Editor is { } editor) editor.FieldRow = row;

        double[] ends = Ends(width + 2 * Border, Count, row);
        double column = row.Step - (row.IsNarrow ? NarrowColumnGap : ColumnGap);
        double[] letters = row.IsNarrow ? VectorLetters.Measure(Editor!) : [];
        double[] cells = Fit(width - more, cells => cells.Index().All(cell =>
            row.IsNarrow ? letters[cell.Index] + LetterGap + LightPadding + cell.Item <= column
            : cell.Index > 0 ? cell.Item <= column
            : cell.Item <= ends[0] - Border - _name + NameMarginSlack));
        var places = new NumberPlace[Count];
        for (int i = 0; i < Count; i++)
        {
            double end = ends[i] - Border;
            double from = i > 0 ? places[i - 1].End : row.IsNarrow ? 0 : Math.Min(_name, end - cells[0]);
            places[i] = new NumberPlace(Math.Max(from, 0), end - cells[i], end);
        }

        _places = places;
        _firstNumber = places[0].Start;
        // In a wide table they are in the line above it.
        if (_letters is not null) _letters.IsVisible = row.IsNarrow;
        if (!row.IsNarrow) return;

        _letters ??= Add(new VectorLetters
        {
            [!VectorLetters.ForegroundProperty] = new DynamicResourceExtension("TextFaintBrush"),
        });
        // A letter gives way to a number that needs its place.
        _letters.Starts = [.. letters.Select((letter, i) =>
            places[i].End - column + letter + LetterGap + LightPadding <= places[i].Start ? places[i].End - column : double.NaN)];
    }

    private void PlaceInLine(double width)
    {
        double end = width - (Inset - Border) - Menu.DesiredSize.Width;
        double room = end - _name + NameMarginSlack;
        double[] cells = Fit(width, cells => cells.Sum() + (Count - 1) * NumberGap <= room);
        double first = cells[0];
        double[] wide = [.. cells.Select(cell => Math.Max(cell, LeastCell))];
        if (GetColumns(this) is { } columns)
        {
            columns.Set(this, wide);
            double[] shared = [.. wide.Select((_, i) => columns[i])];
            if (shared.Sum() + (Count - 1) * NumberGap <= room)
                wide = shared;
        }

        if (wide.Sum() + (Count - 1) * NumberGap <= room)
            cells = wide;

        var places = new NumberPlace[Count];
        double right = end;
        for (int i = Count - 1; i >= 0; i--)
        {
            double from = i > 0 ? right - cells[i] - NumberGap : Math.Min(_name, right - cells[i]);
            places[i] = new NumberPlace(Math.Max(from, 0), right - cells[i], right);
            right -= cells[i] + NumberGap;
        }

        _places = places;
        _firstNumber = places[0].End - first;
    }

    // How wide the numbers are in a field that is as wide as width. While they do not fit, those at rest give up their decimals.
    // In a drag or a movement they take no less room and show no more decimals than a moment ago, so that nothing beside them
    // moves to and fro.
    private double[] Fit(double width, Func<double[], bool> fits)
    {
        if (Editor is not { } editor) return Cells();

        int decimals = NumberEditorHelper.ShortDecimals;
        double[] cells = Cells(decimals);
        while (decimals > 0 && !fits(cells))
            cells = Cells(--decimals);

        // A width is rounded between the two passes of the layout.
        if (Math.Abs(width - _fitted.Width) >= 1 || editor.EditedNumber != _fitted.EditedNumber)
        {
            _fitted = (width, editor.EditedNumber);
            _held = _natural = (cells, decimals);
        }
        else if (decimals != _natural.Decimals || !cells.AsSpan().SequenceEqual(_natural.Cells))
        {
            long now = Environment.TickCount64;
            double[] widest = [.. cells.Zip(_held.Cells, Math.Max)];
            bool isLive = now - _changedAt < SettleMilliseconds && fits(widest);
            _changedAt = now;
            _natural = (cells, decimals);
            _held = isLive ? (widest, Math.Min(decimals, _held.Decimals)) : _natural;
            _settle ??= new DispatcherTimer(TimeSpan.FromMilliseconds(SettleMilliseconds), DispatcherPriority.Background, Settle);
            _settle.Stop();
            if (isLive) _settle.Start();
        }

        editor.DecimalsAtRest = _held.Decimals;
        return _held.Cells;
    }

    private void Settle(object? sender, EventArgs e)
    {
        _settle!.Stop();
        _held = _natural;
        InvalidateMeasure();
    }

    private double[] Cells(int decimals = NumberEditorHelper.ShortDecimals)
    {
        var cells = new double[Count];
        string? mixed = Editor is { } owner ? PropertyFieldPanel.GetMixedText(owner) : null;
        for (int i = 0; i < Count; i++)
        {
            var box = (TextBox)Box(i);
            bool isEdited = box.IsKeyboardFocusWithin;
            string? text = isEdited || Editor is not { } editor ? box.Text
                : IsMixed(i) ? mixed
                : editor.TextAtRest(i, decimals);
            cells[i] = Math.Max(TextWidth(text, box), isEdited ? LeastEditedCell : 0);
        }

        return cells;
    }

    private double TextWidth(string? text, TextBox box)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var typeface = new Typeface(box.FontFamily, box.FontStyle, box.FontWeight);
        if (_widths.TryGetValue((text, typeface, box.FontSize), out double width)) return width;

        if (_widths.Count >= MostWidths) _widths.Clear();
        using var layout = new TextLayout(text, typeface, box.FontSize, null);
        width = Math.Ceiling(layout.Width);
        _widths.Add((text, typeface, box.FontSize), width);
        return width;
    }

    // The room that the numbers leave for the name.
    private double NameWidth()
        => IsNarrow
            ? _name
            : Math.Max(Math.Min(_name, _places[0].Start), 0);

    // The start of the place of the first number, whose light can begin before its text. It stays whether the light shows or not.
    private double AccessoryEnd() => _places[0].Start;

    private bool HasAccessoryRoom()
        => !IsNarrow && Editor is not { EditedNumber: >= 0 } && FieldAccessory.Fits(_name - NameMarginSlack, AccessoryEnd());

    private double LabelStart() => _name - NameMargin + LabelGap;

    private double LabelEnd() => LabelStart() + TextWidth(_label?.Text, (TextBox)Box(0)) + LabelGap;

    private bool IsMixed(int index)
        => Editor is { } editor && (editor.MixedNumbers & (1 << index)) != 0
           && PropertyFieldPanel.GetMixedText(editor) is { Length: > 0 } && !Box(index).IsKeyboardFocusWithin;

    private void UpdateLights()
    {
        for (int i = 0; i < Count; i++)
        {
            bool isEdited = Editor?.EditedNumber == i;
            bool isLit = isEdited || (Editor?.LitNumbers & (1 << i)) > 0;
            if (_lights.Count <= i)
            {
                if (!isLit) continue;
                while (_lights.Count <= i)
                    _lights.Add(Add(new Border { CornerRadius = new CornerRadius(LightRadius), ZIndex = -1 }));
            }

            _lights[i].IsVisible = isLit;
            _lights[i].Background = isEdited ? EditedBackground : Highlight;
            _lights[i].BorderBrush = EditedBorder;
            _lights[i].BorderThickness = new Thickness(isEdited ? 1 : 0);
        }
    }

    // The separators, what stands for numbers that differ, and the names of the numbers that light up.
    private void UpdateTexts()
    {
        for (int i = 0; !IsTable && i < Count - 1; i++)
        {
            if (_separators.Count == i) _separators.Add(AddText("TextFaintBrush"));
            _separators[i].Text = Separator;
            _separators[i].IsVisible = Editor is not { } editor || (editor.EditedNumber != i && (editor.LitNumbers & (1 << i)) == 0);
        }

        for (int i = 0; i < Count; i++)
        {
            bool isMixed = IsMixed(i);
            if (isMixed && _mixedTexts.Count <= i)
            {
                while (_mixedTexts.Count <= i)
                    _mixedTexts.Add(AddText("TextSecondaryBrush"));
            }

            Box(i).Opacity = isMixed ? 0 : 1;
            if (i >= _mixedTexts.Count) continue;

            _mixedTexts[i].IsVisible = isMixed;
            _mixedTexts[i].Text = isMixed ? PropertyFieldPanel.GetMixedText(Editor!) : null;
        }

        string? names = IsTable ? null : Editor?.LitNames;
        if (names is null && _label is null) return;

        _label ??= AddText("TextPrimaryBrush");
        _label.Text = names;
        // The button stays where it is, so that the pointer can reach it from the numbers.
        double limit = _accessory is not null && HasAccessoryRoom()
            ? FieldAccessory.Left(AccessoryEnd()) + LabelGap
            : _firstNumber - LightPadding;
        _label.IsVisible = names is not null && LabelEnd() <= limit;
    }

    private TextBlock AddText(string brush)
        => Add(new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension(brush),
        });

    // Lets the pointer through to the boxes.
    private T Add<T>(T part)
        where T : Control
    {
        part.IsHitTestVisible = false;
        LogicalChildren.Add(part);
        VisualChildren.Add(part);
        return part;
    }

    private Control Box(int index) => Children[1 + index];

    // From where the number's box starts, and from where to where the number lies.
    private readonly record struct NumberPlace(double From, double Start, double End)
    {
        public double Width => Math.Max(End - From, 0);
    }
}

// The numbers of the fields with two of them that stand under each other: each gets the room of the widest one in its column, so
// that they line up.
internal sealed class NumberColumns
{
    private readonly Dictionary<VectorFieldPanel, double[]> _widths = [];

    public double this[int index] => _widths.Values.Max(widths => widths[index]);

    public void Set(VectorFieldPanel panel, double[] widths)
    {
        if (_widths.TryGetValue(panel, out double[]? old) && old.AsSpan().SequenceEqual(widths)) return;

        Change(() => _widths[panel] = widths, panel);
    }

    public void Remove(VectorFieldPanel panel) => Change(() => _widths.Remove(panel), panel);

    private void Change(Action change, VectorFieldPanel by)
    {
        double[] before = Widest();
        change();
        if (before.AsSpan().SequenceEqual(Widest())) return;

        foreach (VectorFieldPanel panel in _widths.Keys)
        {
            if (panel != by) panel.InvalidateMeasure();
        }
    }

    private double[] Widest()
        => _widths.Count == 0 ? [] : [.. Enumerable.Range(0, _widths.Values.First().Length).Select(i => this[i])];
}
