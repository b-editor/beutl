using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Beutl.Animation.Easings;
using Beutl.Language;

namespace Beutl.Controls.PropertyEditors;

// The list of easings, which is the same wherever one is chosen: a switch between the ones without a family and the ways that
// the others go, which takes one at once, and below it the kinds. The handles of a spline and the values of a spring follow.
[TemplatePart("PART_Ways", typeof(TabStrip))]
[TemplatePart("PART_Kinds", typeof(UniformGrid))]
[TemplatePart("PART_Curve", typeof(Control))]
internal sealed class EasingPicker : EasingEditor
{
    // That of the window beside a moving field.
    public const double UsualWidth = 304;

    private const int BasicColumns = 4;
    private const int FamilyColumns = 5;

    // The first place of the switch.
    private const int BasicIndex = 0;

    private TabStrip? _ways;
    private UniformGrid? _kinds;
    private Control? _curve;
    private EasingCurveEditor? _curveEditor;
    private bool _isShowingValue;
    private bool _isUpdating;
    private IReadOnlyList<EasingItem> _shownKinds = [];

    // What was there before the other side of the switch was taken, which comes back with it.
    private Easing? _lastBasic;
    private EasingItem? _lastBasicItem;
    private int? _lastFamily;

    // The easing of a family that the switch has just been taken from, whose curve a spline goes on with.
    private Easing? _leftFamily;

    // Whether the handles of a spline are in use. They stay while they make it go straight.
    private bool _editsSpline;
    private bool _isDraggingHandle;

    protected override Type StyleKeyOverride => typeof(EasingPicker);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _ways?.SelectionChanged -= OnWayChosen;
        _ways = e.NameScope.Get<TabStrip>("PART_Ways");
        _kinds = e.NameScope.Get<UniformGrid>("PART_Kinds");
        _curve = e.NameScope.Get<Control>("PART_Curve");
        _shownKinds = [];
        _ways.Items.Clear();
        _ways.Items.Add(CreateWay(Strings.Easing_Basic, null));
        foreach (EasingWay way in EasingFamilies.Ways)
            _ways.Items.Add(CreateWay(EasingFamilies.GetShortName(way), way));

        // Around what takes the new handles for the value, as they can make the curve straight on their way.
        _curveEditor = e.NameScope.Get<EasingCurveEditor>("PART_CurveEditor");
        _curveEditor.Editing += (_, _) => _editsSpline = _isDraggingHandle = true;
        base.OnApplyTemplate(e);
        _curveEditor.Editing += (_, _) => _isDraggingHandle = false;
        ShowValue();
        _ways.SelectionChanged += OnWayChosen;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsReadOnlyProperty) ShowValue();
    }

    // Lets go of a handle or a number that is being dragged, which would go on with the easing that comes next.
    internal void StopDrag()
    {
        _curveEditor?.CancelDrag();
        foreach ((NumberEditor<float>? editor, _) in SpringEditors())
            editor?.StopValueDrag();
    }

    private protected override void OnSelectionSynced()
    {
        if (Value is not SplineEasing || !(_isUpdating || _isDraggingHandle)) _editsSpline = false;
        if (!_isUpdating) _leftFamily = null;
        ShowValue();
    }

    private static TabStripItem CreateWay(string name, EasingWay? way)
    {
        var item = new TabStripItem
        {
            // The least. They share the rest of the width.
            Padding = new Thickness(6, 0),
            FontSize = 12,
            Content = new TrimmedTextBlock { Text = name },
            Tag = way,
        };
        AutomationProperties.SetName(item, name);
        return item;
    }

    private bool IsBasic(EasingItem item) => item.IsPreset || EasingFamilies.Find(item.Type) is null;

    private EasingItem? ItemOf(Type type) => Items?.FirstOrDefault(item => !item.IsPreset && item.Type == type);

    private void ShowValue()
    {
        if (_ways is null || _kinds is null || _curve is null || _isUpdating) return;

        _isShowingValue = true;
        try
        {
            IReadOnlyList<EasingItem> items = Items ?? [];
            EasingItem? selected = SelectedItem;
            if (selected is not null && _editsSpline) selected = ItemOf(typeof(SplineEasing)) ?? selected;
            EasingWay? way = selected is null || IsBasic(selected) ? null : EasingFamilies.Find(selected.Type)?.Way;
            foreach (TabStripItem item in _ways.Items.OfType<TabStripItem>())
                item.IsVisible = items.Any(kind => item.Tag is EasingWay shown ? GoesBy(kind, shown) : IsBasic(kind));

            // A property that takes easings of one family alone has nothing to switch between.
            _ways.IsVisible = _ways.Items.OfType<TabStripItem>().Count(item => item.IsVisible) > 1;
            _ways.IsEnabled = !IsReadOnly;
            _ways.SelectedIndex = selected is null ? -1 : way is { } taken ? (int)taken + 1 : BasicIndex;

            EasingItem[] kinds = [.. items.Where(kind => way is { } shown ? GoesBy(kind, shown) : IsBasic(kind))];
            if (way is null) kinds = [.. kinds.OrderBy(kind => (uint)Array.IndexOf(EasingFamilies.Basic, kind.Type))];
            if (!_shownKinds.SequenceEqual(kinds)) ShowKinds(kinds, way is null ? BasicColumns : FamilyColumns);
            foreach (RadioButton kind in _kinds.Children.OfType<RadioButton>())
            {
                kind.IsEnabled = !IsReadOnly;
                kind.IsChecked = ReferenceEquals(kind.Tag, selected);
            }

            _curve.IsVisible = Value?.GetType() == typeof(SplineEasing)
                && (_editsSpline || selected?.Type == typeof(SplineEasing));
        }
        finally
        {
            _isShowingValue = false;
        }
    }

    private static bool GoesBy(EasingItem item, EasingWay way)
        => !item.IsPreset && EasingFamilies.Find(item.Type) is { } place && place.Way == way;

    private void ShowKinds(EasingItem[] kinds, int columns)
    {
        _shownKinds = kinds;
        _kinds!.Columns = columns;
        _kinds.Children.Clear();
        foreach (EasingItem item in kinds)
            _kinds.Children.Add(CreateKind(item, columns == FamilyColumns));
    }

    private RadioButton CreateKind(EasingItem item, bool isOfFamily)
    {
        var choice = new RadioButton
        {
            Tag = item,
            MinHeight = 56,
            Padding = new Thickness(2, 4),
            [!ThemeProperty] = new DynamicResourceExtension("PropertyFieldCardRadioButton"),
            Content = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new EasingGraph
                    {
                        Width = 18,
                        Height = 18,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Easing = item.Preview,
                        StrokeThickness = 1.5,
                        [!EasingGraph.BorderBrushProperty] = new DynamicResourceExtension("TextPrimaryBrush"),
                    },
                    new TrimmedTextBlock
                    {
                        Text = isOfFamily ? EasingFamilies.GetFamily(item.DisplayName) : item.DisplayName,
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                },
            },
        };
        AutomationProperties.SetName(choice, item.DisplayName);
        ToolTip.SetTip(choice, DescribeKind(item));
        choice.Click += (_, _) => ChooseKind(item);
        return choice;
    }

    // The whole name, what an extension says of it, and how pronounced it is beside the others, which the curves hardly show.
    private static string DescribeKind(EasingItem item)
    {
        string tip = string.IsNullOrWhiteSpace(item.Description) ? item.DisplayName : $"{item.DisplayName}\n{item.Description}";
        return !item.IsPreset && EasingFamilies.Find(item.Type) is { Family: < EasingFamilies.StrengthCount and var family }
            ? $"{tip}\n{string.Format(CultureInfo.CurrentCulture, Strings.Easing_StrengthFormat, family + 1, EasingFamilies.StrengthCount)}"
            : tip;
    }

    private void OnWayChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (_isShowingValue || IsReadOnly || _ways?.SelectedItem is not TabStripItem item) return;

        Remember();
        _leftFamily = item.Tag is null && SelectedItem is { } left && !IsBasic(left) ? Value : null;
        if (item.Tag is EasingWay way)
        {
            Easing easing = EasingFamilies.WithWay(Value, way, _lastFamily);
            if ((ItemOf(easing.GetType()) ?? Items?.FirstOrDefault(kind => GoesBy(kind, way))) is { } kind)
                Take(kind, kind.Type == easing.GetType() ? easing : kind.CreateInstance());
        }
        else if (_lastBasic is { } last && _lastBasicItem is { } lastItem && Items?.Contains(lastItem) == true)
        {
            Take(lastItem, last.Copy());
        }
        else if ((ItemOf(typeof(LinearEasing)) ?? Items?.FirstOrDefault(IsBasic)) is { } basic)
        {
            Take(basic, basic.CreateInstance());
        }
    }

    private void ChooseKind(EasingItem item)
    {
        if (!IsReadOnly && !(ReferenceEquals(item, SelectedItem) && !(_editsSpline && item.Type != typeof(SplineEasing))))
        {
            Remember();
            bool isSpline = !item.IsPreset && item.Type == typeof(SplineEasing);
            _editsSpline = isSpline;
            Take(item, isSpline ? EasingFamilies.ToSpline(_leftFamily ?? Value) : item.CreateInstance());
            _leftFamily = null;
        }

        ShowValue();
    }

    private void Remember()
    {
        if (SelectedItem is not { } item || Value is not { } value) return;

        if (IsBasic(item))
            (_lastBasic, _lastBasicItem) = (value.Copy(), item);
        else
            _lastFamily = EasingFamilies.Find(item.Type)?.Family;
    }

    // What the value's owner makes of it shows at the end, as it can turn an easing down.
    private void Take(EasingItem item, Easing easing)
    {
        _isUpdating = true;
        try
        {
            Choose(item, easing);
        }
        finally
        {
            _isUpdating = false;
        }

        ShowValue();
    }
}
