using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Extensibility;
using Beutl.Media;

namespace Beutl.Controls.PropertyEditors;

// A switch between the ways the frame can size a picture, which says of each what it does.
public class FrameFitEditor : PropertyEditor, IValueEditorControl<FrameFit>
{
    public static readonly DirectProperty<FrameFitEditor, FrameFit> ValueProperty =
        AvaloniaProperty.RegisterDirect<FrameFitEditor, FrameFit>(
            nameof(Value),
            o => o.Value,
            (o, v) => o.Value = v,
            defaultBindingMode: BindingMode.TwoWay);

    // Up to here the words do not fit beside the name in every language.
    private const double CompactMaxWidth = 480;

    private static readonly FrameFit[] s_choices = [FrameFit.Fit, FrameFit.Fill, FrameFit.None];

    private TabStrip? _switch;
    private bool _isShowingValue;

    public FrameFit Value
    {
        get;
        set
        {
            if (SetAndRaise(ValueProperty, ref field, value)) ShowValue();
        }
    }

    public void Connect(IValueEditorContext<FrameFit> context) => ConnectConfirmedValue(context, ValueProperty);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _switch?.SelectionChanged -= OnSelectionChanged;
        _switch?.Tapped -= OnTapped;
        _switch = e.NameScope.Get<TabStrip>("PART_Switch");
        foreach (FrameFit choice in s_choices)
        {
            var field = typeof(FrameFit).GetField(choice.ToString())!;
            var item = new TabStripItem
            {
                Content = TypeDisplayHelpers.GetLocalizedName(field),
                Tag = choice,
                // The least. They share the rest of the width.
                Padding = new Thickness(4, 0),
            };
            ToolTip.SetTip(item, TypeDisplayHelpers.GetLocalizedDescription(field));
            _switch.Items.Add(item);
        }

        ShowValue();
        _switch.SelectionChanged += OnSelectionChanged;
        _switch.Tapped += OnTapped;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PropertyFieldPanel.MixedTextProperty) ShowValue();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size measured = base.MeasureOverride(availableSize);
        UpdateAutoCompact(availableSize, CompactMaxWidth);
        return measured;
    }

    // None is taken while the things that are edited hold different ones.
    private void ShowValue()
    {
        if (_switch is null) return;

        _isShowingValue = true;
        _switch.SelectedIndex = PropertyFieldPanel.GetMixedText(this) is { Length: > 0 } ? -1 : s_choices.IndexOf(Value);
        _isShowingValue = false;
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isShowingValue && _switch?.SelectedItem is TabStripItem { Tag: FrameFit choice }) Confirm(choice);
    }

    // The one that is taken already can be asked for again, as after the picture was moved.
    private void OnTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<TabStripItem>(includeSelf: true) is { Tag: FrameFit choice }) Confirm(choice);
    }

    private void Confirm(FrameFit choice)
    {
        FrameFit oldValue = Value;
        Value = choice;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<FrameFit>(choice, oldValue, ValueConfirmedEvent));
    }
}
