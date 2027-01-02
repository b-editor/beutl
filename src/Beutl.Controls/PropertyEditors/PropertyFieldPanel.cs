using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;

namespace Beutl.Controls.PropertyEditors;

// The inside of a field: its name first, then what follows the name, and the value last, at the end of the row. When a name
// and a value do not fit side by side, the name is cut short first, until the value has 60% of the width.
public sealed partial class PropertyFieldPanel : Panel
{
    // Between two fields that share a row.
    internal const double ColumnGap = 8;

    // On the two sides of a name.
    internal const double NameMargin = 18;

    private const double ValueShare = 0.6;
    // How much of the room behind a name a long value may take before the name is cut short.
    private const double NameMarginSlack = 4;

    // The dot behind a name, which begins in the room that the name leaves, and what it moves the rest by.
    internal const double MarkSize = 6;
    internal const double MarkOverlap = 2;
    private const double MarkWidth = 12;

    private TextBlock? _mixedText;
    private PropertyEditor? _editor;
    private Ellipse? _mark;
    private FieldAccessory? _accessory;

    // What the field shows in place of its value while the things it stands for hold different ones, until it is edited.
    [GeneratedAttachedProperty(Inherits = true)]
    public static partial string? GetMixedText(Control control);

    // How much further in than the panel's own fields those in this control start, as the ones of an effect in a group do. Two
    // that share a row still meet where the panel's own do.
    [GeneratedAttachedProperty(Inherits = true)]
    internal static partial double GetIndent(Control control);

    // The room that a row of a list leaves before the names of its fields, for its grip.
    [GeneratedAttachedProperty(Inherits = true)]
    internal static partial double GetGripWidth(Control control);

    // Whether the value gets all the room behind the name, for a box that is to be pressed anywhere there.
    [GeneratedStyledProperty]
    public partial bool StretchesValue { get; set; }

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

    // What a name takes in the font of control, with the room on its two sides.
    internal static double MeasureName(Control control, string? name)
    {
        if (string.IsNullOrEmpty(name)) return 0;

        using var text = new TextLayout(
            name,
            new Typeface(TextElement.GetFontFamily(control), TextElement.GetFontStyle(control), TextElement.GetFontWeight(control)),
            TextElement.GetFontSize(control),
            null);
        return text.Width + NameMargin;
    }

    // A text has a panel for itself, without its name.
    private bool HoldsText => Children is [TextBox];

    private bool ShowsMixedText
        => GetMixedText(this) is { Length: > 0 } && !IsKeyboardFocusWithin && (Children.Count > 1 || HoldsText);

    // What the dot takes behind the name, or nothing without one. It needs no room behind it where nothing follows.
    private double MarkRoom
        => _mark is not { IsVisible: true } ? 0 : Children.Count == 1 ? MarkSize - MarkOverlap : MarkWidth;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _editor = this.FindAncestorOfType<PropertyEditor>();
        if (_editor is not null) _editor.PropertyChanged += OnEditorPropertyChanged;
        UpdateMark();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_editor is not null) _editor.PropertyChanged -= OnEditorPropertyChanged;
        _editor = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnEditorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == PropertyEditor.NameMarkProperty) UpdateMark();
    }

    private void UpdateMark()
    {
        // A field can have another panel for its value alone.
        bool shows = _editor?.NameMark is not null && Children is [TextBlock, ..];
        if (shows == _mark is { IsVisible: true }) return;

        if (_mark is null)
        {
            _mark = new Ellipse
            {
                Width = MarkSize,
                Height = MarkSize,
                IsHitTestVisible = false,
                [!Shape.FillProperty] = new DynamicResourceExtension("AccentBrush"),
            };
            LogicalChildren.Add(_mark);
            VisualChildren.Add(_mark);
        }

        _mark.IsVisible = shows;
        InvalidateMeasure();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MixedTextProperty || change.Property == GripWidthProperty || change.Property == IsKeyboardFocusWithinProperty)
            InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return default;

        UpdateMixedText();
        double start = GetGripWidth(this);
        availableSize = availableSize.WithWidth(Math.Max(availableSize.Width - start, 0));
        Size unbounded = availableSize.WithWidth(double.PositiveInfinity);
        double height = 0;
        double needed = MarkRoom;
        _mark?.Measure(unbounded);
        foreach (Control child in Children)
        {
            child.Measure(unbounded);
            needed += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }

        _mixedText?.Measure(unbounded);
        _accessory?.Measure(unbounded);
        needed += ValueNeeds - Children[^1].DesiredSize.Width;
        if (needed <= availableSize.Width + NameMarginSlack || Children.Count == 1)
        {
            // Without a limit it is not known yet how much room the name gets, as in the first pass of a field with several
            // numbers, where the name is all there is in here.
            if (double.IsFinite(availableSize.Width))
            {
                TellNameCut(needed > availableSize.Width + NameMarginSlack);
                // A text that wraps is higher in the width there is.
                if (Children.Count == 1 && needed > availableSize.Width)
                {
                    Children[0].Measure(availableSize.WithWidth(Math.Max(availableSize.Width - MarkRoom, 0)));
                    height = Children[0].DesiredSize.Height;
                }
            }

            return new Size(start + Math.Min(needed, availableSize.Width), height);
        }

        (double nameWidth, double valueWidth) = Share(availableSize.Width);
        TellNameCut(nameWidth < Children[0].DesiredSize.Width);
        Children[0].Measure(availableSize.WithWidth(nameWidth));
        // One that is shown in full stays measured without a limit, or it could not tell when it needs more, as a number does that
        // gets another digit.
        if (valueWidth < Children[^1].DesiredSize.Width) Children[^1].Measure(availableSize.WithWidth(valueWidth));
        return new Size(start + availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0) return finalSize;

        double x = GetGripWidth(this);
        if (Children.Count == 1)
        {
            double single = Math.Max(finalSize.Width - x - MarkRoom, 0);
            Children[0].Arrange(new Rect(x, 0, single, finalSize.Height));
            _mixedText?.Arrange(new Rect(x, 0, single, finalSize.Height));
            ArrangeMark(x + Math.Min(Children[0].DesiredSize.Width, single), finalSize.Height);
            return finalSize;
        }

        (double nameWidth, double valueWidth) = Share(finalSize.Width - x);
        for (int i = 0; i < Children.Count - 1; i++)
        {
            double width = i == 0 ? nameWidth : Children[i].DesiredSize.Width;
            Children[i].Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
            if (i == 0)
            {
                ArrangeMark(x, finalSize.Height);
                x += MarkRoom;
            }
        }

        double valueStart = StretchesValue ? x : Math.Max(x - NameMarginSlack, finalSize.Width - valueWidth);
        var value = new Rect(valueStart, 0, Math.Max(finalSize.Width - valueStart, 0), finalSize.Height);
        Children[^1].Arrange(value);
        _mixedText?.Arrange(value);
        if (_accessory is not null)
        {
            double end = finalSize.Width - ValueNeeds;
            _accessory.Place(end, finalSize.Height,
                !Children[^1].IsKeyboardFocusWithin && FieldAccessory.Fits(x - NameMarginSlack, end));
        }

        return finalSize;
    }

    private void ArrangeMark(double nameEnd, double height)
        => _mark?.Arrange(new Rect(nameEnd - MarkOverlap, (height - MarkSize) / 2, MarkSize, MarkSize));

    private void TellNameCut(bool isCut)
    {
        // A text whose name is in a line above it is in a panel of its own.
        if (Children[0] is not TextBlock name) return;

        if (this.FindAncestorOfType<PropertyEditor>() is { } editor)
            editor.IsNameCut = isCut;
        else
            ToolTip.SetTip(name, isCut ? name.Text : null);
    }

    private double ValueNeeds
        => _mixedText is { IsVisible: true } mixed
            ? Math.Max(mixed.DesiredSize.Width, Children[^1].DesiredSize.Width)
            : Children[^1].DesiredSize.Width;

    // The widths of the name and the value in what the children between them leave.
    private (double Name, double Value) Share(double width)
    {
        double free = width - MarkRoom;
        for (int i = 1; i < Children.Count - 1; i++)
            free -= Children[i].DesiredSize.Width;

        free = Math.Max(free, 0);
        double name = Children[0].DesiredSize.Width;
        double value = ValueNeeds;
        if (name + value <= free + NameMarginSlack) return (name, value);

        value = Math.Min(value, Math.Max(free - name, free * ValueShare));
        return (free - value, value);
    }

    // The value keeps its place and takes the pointer while the text stands for it.
    private void UpdateMixedText()
    {
        bool shows = ShowsMixedText;
        if (shows && _mixedText is null)
        {
            _mixedText = new TextBlock
            {
                // Where the text begins, or where another value ends.
                HorizontalAlignment = HoldsText ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = HoldsText ? VerticalAlignment.Top : VerticalAlignment.Center,
                Margin = HoldsText ? Children[0].Margin : default,
                IsHitTestVisible = false,
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush"),
            };
            LogicalChildren.Add(_mixedText);
            VisualChildren.Add(_mixedText);
        }

        if (_mixedText is not null)
        {
            _mixedText.IsVisible = shows;
            _mixedText.Text = GetMixedText(this);
        }

        if (Children.Count > 1 || HoldsText)
            Children[^1].Opacity = shows ? 0 : 1;
    }
}
