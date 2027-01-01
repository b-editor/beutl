using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Beutl.Extensibility;

namespace Beutl.Controls.PropertyEditors;

// The few values of an enum on a switch, where a list would hide what there is to choose from.
public class ChoiceSwitchEditor : SwitchEditor, IValueEditorControl<int>
{
    public static readonly DirectProperty<ChoiceSwitchEditor, int> SelectedIndexProperty =
        AvaloniaProperty.RegisterDirect<ChoiceSwitchEditor, int>(
            nameof(SelectedIndex),
            o => o.SelectedIndex,
            (o, v) => o.SelectedIndex = v,
            defaultBindingMode: BindingMode.TwoWay);

    // Set before the switch is first shown.
    public IReadOnlyList<EnumItem> Items { get; set; } = [];

    public int SelectedIndex
    {
        get;
        set
        {
            if (SetAndRaise(SelectedIndexProperty, ref field, value)) ShowValue();
        }
    }

    public void Connect(IValueEditorContext<int> context) => ConnectConfirmedValue(context, SelectedIndexProperty);

    private protected override int SelectedChoice => SelectedIndex;

    private protected override IEnumerable<TabStripItem> CreateItems()
    {
        foreach ((int index, EnumItem choice) in Items.Index())
        {
            var item = new TabStripItem { Content = choice.DisplayName, Tag = index };
            ToolTip.SetTip(item, choice.Description);
            yield return item;
        }
    }

    private protected override void Choose(object choice)
    {
        // Of different ones the value is the first, which the others can be given as well.
        if (choice is not int index || (index == SelectedIndex && !IsMixed)) return;

        int oldIndex = SelectedIndex;
        SelectedIndex = index;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<int>(index, oldIndex, ValueConfirmedEvent));
    }
}
