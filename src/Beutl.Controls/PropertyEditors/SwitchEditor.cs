using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Beutl.Controls.PropertyEditors;

// A field whose value is one of a few words, all of which are in sight, on a switch over the box of the field.
public abstract class SwitchEditor : PropertyEditor
{
    // Up to here the words do not fit beside the name in every language.
    private const double CompactMaxWidth = 480;

    private TabStrip? _switch;
    private bool _isShowingValue;
    // The word that was taken when the pointer went down on the switch.
    private int _takenAtPress = -1;

    protected override Type StyleKeyOverride => typeof(SwitchEditor);

    // The words, in their order, each with what it says of itself.
    private protected abstract IEnumerable<TabStripItem> CreateItems();

    // The place of the value among the words.
    private protected abstract int SelectedChoice { get; }

    // Takes the word that the user chose, which is the Tag of its item.
    private protected abstract void Choose(object choice);

    // The word that was taken already was clicked.
    private protected virtual void ChooseAgain(object choice)
    {
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _switch?.SelectionChanged -= OnSelectionChanged;
        _switch?.Tapped -= OnTapped;
        _switch?.RemoveHandler(PointerPressedEvent, OnSwitchPressed);
        _switch = e.NameScope.Get<TabStrip>("PART_Switch");
        foreach (TabStripItem item in CreateItems())
        {
            // The least. They share the rest of the width.
            item.Padding = new Thickness(4, 0);
            _switch.Items.Add(item);
        }

        ShowValue();
        _switch.SelectionChanged += OnSelectionChanged;
        _switch.Tapped += OnTapped;
        // Before the switch takes the word that is pressed.
        _switch.AddHandler(PointerPressedEvent, OnSwitchPressed, RoutingStrategies.Tunnel);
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

    // Whether the things that are edited hold different values.
    private protected bool IsMixed => PropertyFieldPanel.GetMixedText(this) is { Length: > 0 };

    // None is taken while they do.
    private protected void ShowValue()
    {
        if (_switch is null) return;

        _isShowingValue = true;
        _switch.SelectedIndex = IsMixed ? -1 : SelectedChoice;
        _isShowingValue = false;
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isShowingValue && _switch?.SelectedItem is TabStripItem { Tag: { } choice }) Choose(choice);
    }

    private void OnSwitchPressed(object? sender, PointerPressedEventArgs e) => _takenAtPress = _switch?.SelectedIndex ?? -1;

    // The one that is taken already can be asked for again, as after the picture was moved.
    private void OnTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<TabStripItem>(includeSelf: true) is not { Tag: { } choice } item) return;

        Choose(choice);
        if (_takenAtPress >= 0 && _switch?.Items.IndexOf(item) == _takenAtPress) ChooseAgain(choice);
    }
}
