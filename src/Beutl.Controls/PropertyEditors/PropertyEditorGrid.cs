using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace Beutl.Controls.PropertyEditors;

/// <summary>
/// Aligns inline inputs to a shared position in a wide property inspector, including
/// nested rows. Grid still handles the children, validation and responsive row placement.
/// </summary>
[PseudoClasses(":aligned")]
public sealed partial class PropertyEditorGrid : Grid
{
    public static readonly AttachedProperty<double> ValueColumnRatioProperty = AvaloniaProperty.RegisterAttached<
        PropertyEditorGrid,
        Control,
        double
    >("ValueColumnRatio", .5, validate: value => double.IsFinite(value) && value is >= 0 and <= 1);

    private const double MinimumScopeWidth = 640;
    private const double MinimumHeaderWidth = 80;
    private const double InputInset = 4;

    // The width the theme gives a GridSplitter.
    private const double SplitterWidth = 6;
    private const double LayoutTolerance = .1;
    private static readonly ConditionalWeakTable<Control, StrongBox<double>> s_lastScopeRightInset = new();
    private Control? _scope;
    private ColumnDefinition? _alignedHeader;
    private ColumnDefinition? _valueColumn;
    private double _declaredValueMinimum;
    private GridLength _originalHeaderWidth;
    private double _rightInset = double.NaN;
    private double _measuredRightInset;
    private double _precedingWidth;
    private double _minimumValueSpace;
    private bool _canAlign;
    private bool _settingWidth;
    private bool _reclampPending;

    static PropertyEditorGrid()
    {
        AffectsMeasure<PropertyEditorGrid>(ValueColumnProperty);
        // Listen at the attached property so enabling a scope also reaches rows
        // that have no active scope subscription, without retaining detached rows.
        IsAlignmentScopeProperty.Changed.AddClassHandler<Control>(
            (control, _) =>
            {
                foreach (var grid in control.GetVisualDescendants().OfType<PropertyEditorGrid>())
                {
                    if (grid.IsAttachedToVisualTree())
                        grid.RefreshAlignmentScope();
                }
            }
        );
    }

    [GeneratedAttachedProperty]
    public static partial bool GetIsAlignmentScope(Control control);

    public static double GetValueColumnRatio(Control control) => control.GetValue(ValueColumnRatioProperty);

    public static void SetValueColumnRatio(Control control, double value) =>
        control.SetValue(ValueColumnRatioProperty, value);

    [GeneratedStyledProperty(DefaultValue = 2)]
    public partial int ValueColumn { get; set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RefreshAlignmentScope();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseAlignmentScope();
        base.OnDetachedFromVisualTree(e);
    }

    private void ReleaseAlignmentScope()
    {
        CancelPendingReclamp();
        if (_scope != null)
            _scope.PropertyChanged -= OnScopePropertyChanged;
        _scope = null;
        _canAlign = false;
        _rightInset = double.NaN;
        _measuredRightInset = 0;
        RestoreHeaderWidth();
    }

    private void RefreshAlignmentScope()
    {
        Control? scope = this.GetVisualAncestors().OfType<Control>().FirstOrDefault(GetIsAlignmentScope);
        if (_scope != scope)
        {
            ReleaseAlignmentScope();
            _scope = scope;
            if (_scope != null)
                _scope.PropertyChanged += OnScopePropertyChanged;
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        CancelPendingReclamp();
        KeepValueMinimum();
        _canAlign =
            _scope is { Bounds.Width: >= MinimumScopeWidth }
            && double.IsFinite(availableSize.Width)
            && HasInlineValue();
        if (_canAlign && _scope != null)
        {
            // Only the splitter columns lie between the label and value. Measure their
            // margins as well so different templates share the actual Box edge.
            _precedingWidth = 0;
            for (int column = 1; column < ValueColumn; column++)
            {
                double width = 0;
                for (int i = 0; i < Children.Count; i++)
                {
                    Control child = Children[i];
                    if (GetColumn(child) == column && GetColumnSpan(child) == 1)
                    {
                        child.Measure(availableSize);
                        width = Math.Max(width, child.DesiredSize.Width);
                    }
                }
                _precedingWidth += width;
            }
            _minimumValueSpace = MeasureMinimumValueSpace(availableSize.Height);

            double effectiveRightInset = double.IsNaN(_rightInset)
                ? (s_lastScopeRightInset.TryGetValue(_scope, out StrongBox<double>? cached) ? cached.Value : 0)
                : _rightInset;
            _measuredRightInset = effectiveRightInset;
            double bandWidth = _scope.Bounds.Width * (1 - GetValueColumnRatio(_scope)) - effectiveRightInset;
            double labelWidth = availableSize.Width - bandWidth - _precedingWidth - InputInset;
            if (labelWidth >= MinimumHeaderWidth - LayoutTolerance && bandWidth >= _minimumValueSpace - LayoutTolerance)
            {
                HoldHeaderWidth();
                SetHeaderWidth(new GridLength(Math.Max(labelWidth, MinimumHeaderWidth)));
                PseudoClasses.Set(":aligned", true);
            }
            else
            {
                SplitOwnWidth(availableSize);
                // Bounds still describe the previous layout during measure/arrange.
                // Clamp once the new row position and scope width are both final.
                _reclampPending = true;
                LayoutUpdated += ReclampAfterLayout;
            }
        }
        else
        {
            SplitOwnWidth(availableSize);
        }

        return base.MeasureOverride(availableSize);
    }

    // Without a shared position the row splits its own width. A row with no splitter before its value and the keyframe
    // buttons after it still takes the edge of a row with a splitter before its value and the buttons in it: the star
    // columns alone would start the value half a splitter earlier, and showing the buttons would move it.
    private void SplitOwnWidth(Size availableSize)
    {
        if (
            ValueColumn == 1
            && ColumnDefinitions.Count > 2
            && double.IsFinite(availableSize.Width)
            && HasInlineValue()
            && HasStretchedValueChild()
            && (_alignedHeader == null ? ColumnDefinitions[0].Width : _originalHeaderWidth) is { IsStar: true } header
            && ColumnDefinitions[ValueColumn].Width is { IsStar: true } value
        )
        {
            PseudoClasses.Set(":aligned", false);
            HoldHeaderWidth();
            double scale = LayoutHelper.GetLayoutScale(this);
            double splitter = LayoutHelper.RoundLayoutValueUp(SplitterWidth, scale);
            double width =
                availableSize.Width - MeasureColumn(ColumnDefinitions.Count - 1, availableSize.Height) - splitter;
            // Star columns that cannot split evenly give the first one the extra device pixel.
            double label = LayoutHelper.RoundLayoutValueUp(width * header.Value / (header.Value + value.Value), scale);
            SetHeaderWidth(new GridLength(label + splitter));
            return;
        }

        RestoreHeaderWidth();
    }

    private bool HasStretchedValueChild()
    {
        for (int i = 0; i < Children.Count; i++)
        {
            Control child = Children[i];
            if (GetColumn(child) == ValueColumn && child.HorizontalAlignment == HorizontalAlignment.Stretch)
                return true;
        }
        return false;
    }

    private double MeasureColumn(int column, double availableHeight)
    {
        double width = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            Control child = Children[i];
            if (child.IsVisible && GetRow(child) == 0 && GetColumn(child) == column && GetColumnSpan(child) == 1)
            {
                child.Measure(new Size(double.PositiveInfinity, availableHeight));
                width = Math.Max(width, child.DesiredSize.Width);
            }
        }
        return width;
    }

    private void HoldHeaderWidth()
    {
        if (_alignedHeader == ColumnDefinitions[0])
            return;

        RestoreHeaderWidth();
        _alignedHeader = ColumnDefinitions[0];
        _originalHeaderWidth = _alignedHeader.Width;
        _alignedHeader.PropertyChanged += OnHeaderPropertyChanged;
    }

    private bool HasInlineValue()
    {
        if (ValueColumn <= 0 || ValueColumn >= ColumnDefinitions.Count)
            return false;
        for (int i = 0; i < Children.Count; i++)
        {
            Control child = Children[i];
            if (child.IsVisible && GetColumn(child) == ValueColumn && GetRow(child) == 0)
                return true;
        }
        return false;
    }

    // The value's least width, with its margin, is its column's. Kept by the value alone, a row too narrow for both
    // halves would put the value out of its column, centred, past the rows around it; kept by the column, the header
    // gives way.
    private void KeepValueMinimum()
    {
        ColumnDefinition? column =
            ValueColumn > 0 && ValueColumn < ColumnDefinitions.Count ? ColumnDefinitions[ValueColumn] : null;
        if (column != _valueColumn)
        {
            _valueColumn?.MinWidth = _declaredValueMinimum;
            _valueColumn = column;
            _declaredValueMinimum = column?.MinWidth ?? 0;
        }

        if (column is not { Width.IsStar: true })
            return;

        double minimum = _declaredValueMinimum;
        foreach (Control child in Children)
        {
            if (child.IsVisible && GetColumn(child) == ValueColumn && GetColumnSpan(child) == 1 && child.MinWidth > 0)
                minimum = Math.Max(minimum, child.MinWidth + child.Margin.Left + child.Margin.Right);
        }

        if (column.MinWidth != minimum)
            column.MinWidth = minimum;
    }

    private double MeasureMinimumValueSpace(double availableHeight)
    {
        double result = 0;
        for (int column = ValueColumn; column < ColumnDefinitions.Count; column++)
        {
            ColumnDefinition definition = ColumnDefinitions[column];
            double width = Math.Max(definition.MinWidth, definition.Width.IsAbsolute ? definition.Width.Value : 0);
            for (int i = 0; i < Children.Count; i++)
            {
                Control child = Children[i];
                if (!child.IsVisible || GetRow(child) != 0 || GetColumn(child) != column || GetColumnSpan(child) != 1)
                    continue;
                double required;
                // Editable values can scroll/truncate their contents. Respect their
                // declared minimum instead of reserving the entire current text.
                if (column == ValueColumn && (child.MinWidth > 0 || double.IsFinite(child.Width) || child is TextBox))
                {
                    double minimum = Math.Max(child.MinWidth, double.IsFinite(child.Width) ? child.Width : 0);
                    if (child is TextBox textBox)
                        minimum = Math.Max(
                            minimum,
                            textBox.Padding.Left
                                + textBox.Padding.Right
                                + textBox.BorderThickness.Left
                                + textBox.BorderThickness.Right
                        );
                    Thickness margin = child.Margin;
                    if (child.UseLayoutRounding)
                    {
                        double scale = LayoutHelper.GetLayoutScale(child);
                        minimum = LayoutHelper.RoundLayoutValueUp(minimum, scale);
                        margin = LayoutHelper.RoundLayoutThickness(margin, scale);
                    }
                    required = minimum + margin.Left + margin.Right;
                }
                else
                {
                    child.Measure(new Size(double.PositiveInfinity, availableHeight));
                    required = child.DesiredSize.Width;
                }
                width = Math.Max(width, required);
            }
            result += width;
        }
        // The shared position is the input's edge, after its leading inset.
        return Math.Max(0, result - InputInset);
    }

    private void CancelPendingReclamp()
    {
        if (!_reclampPending)
            return;
        LayoutUpdated -= ReclampAfterLayout;
        _reclampPending = false;
    }

    private void ReclampAfterLayout(object? sender, EventArgs e)
    {
        CancelPendingReclamp();
        if (_scope is { Bounds.Width: >= MinimumScopeWidth } && _canAlign && IsEffectivelyVisible)
        {
            double position = GetValueColumnRatio(_scope) * _scope.Bounds.Width;
            double clamped = ClampSharedPosition(position);
            if (Math.Abs(clamped - position) > LayoutTolerance)
                SetValueColumnRatio(_scope, clamped / _scope.Bounds.Width);
        }
    }

    private double ClampSharedPosition(double position)
    {
        if (_scope == null)
            return position;
        double minimum = 0;
        double maximum = _scope.Bounds.Width;
        foreach (var grid in _scope.GetVisualDescendants().OfType<PropertyEditorGrid>())
        {
            if (
                grid._scope == _scope
                && grid._canAlign
                && grid.IsEffectivelyVisible
                && grid.Bounds.Width > 0
                && grid.TranslatePoint(default, _scope) is { } origin
            )
            {
                minimum = Math.Max(minimum, origin.X + MinimumHeaderWidth + grid._precedingWidth + InputInset);
                maximum = Math.Min(maximum, origin.X + grid.Bounds.Width - grid._minimumValueSpace);
            }
        }
        // Incompatible rows keep their proportional fallback; do not alternate
        // between a minimum and maximum that cannot both be satisfied.
        return minimum <= maximum
            ? Math.Clamp(position, minimum, maximum)
            : GetValueColumnRatio(_scope) * _scope.Bounds.Width;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size result = base.ArrangeOverride(finalSize);
        if (
            _scope is { Bounds.Width: >= MinimumScopeWidth }
            && this.TranslatePoint(new Point(finalSize.Width, 0), _scope) is { } right
        )
        {
            // The row's right edge accounts for every ancestor's padding and border,
            // unlike counting TreeLineDecorator indentation levels.
            double inset = _scope.Bounds.Width - right.X;
            double previous = double.IsNaN(_rightInset) ? _measuredRightInset : _rightInset;
            _rightInset = inset;
            s_lastScopeRightInset.GetOrCreateValue(_scope).Value = inset;
            if (Math.Abs(previous - inset) > LayoutTolerance)
            {
                InvalidateMeasure();
            }
        }
        return result;
    }

    private void OnScopePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty || e.Property == ValueColumnRatioProperty)
            InvalidateMeasure();
    }

    private void OnHeaderPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (
            !_settingWidth
            && e.Property == ColumnDefinition.WidthProperty
            && _scope is { Bounds.Width: > 0 }
            && _alignedHeader is { Width.IsAbsolute: true }
            && !double.IsNaN(_rightInset)
        )
        {
            // Keep the existing splitter usable: dragging any row moves the shared
            // input position, rather than having the next measure undo the drag.
            double left = _scope.Bounds.Width - _rightInset - Bounds.Width;
            double position = left + _alignedHeader.Width.Value + _precedingWidth + InputInset;
            SetValueColumnRatio(_scope, ClampSharedPosition(position) / _scope.Bounds.Width);
        }
    }

    private void SetHeaderWidth(GridLength width)
    {
        if (_alignedHeader == null || _alignedHeader.Width == width)
            return;
        _settingWidth = true;
        try
        {
            _alignedHeader.Width = width;
        }
        finally
        {
            _settingWidth = false;
        }
    }

    private void RestoreHeaderWidth()
    {
        PseudoClasses.Set(":aligned", false);
        if (_alignedHeader == null)
            return;
        _alignedHeader.PropertyChanged -= OnHeaderPropertyChanged;
        SetHeaderWidth(_originalHeaderWidth);
        _alignedHeader = null;
    }
}
