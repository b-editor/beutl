using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Beutl.Extensibility;
using Beutl.Media;

namespace Beutl.Controls.PropertyEditors;

// A switch between the ways the frame can size a picture, which says of each what it does.
public class FrameFitEditor : SwitchEditor, IValueEditorControl<FrameFit>
{
    public static readonly DirectProperty<FrameFitEditor, FrameFit> ValueProperty =
        AvaloniaProperty.RegisterDirect<FrameFitEditor, FrameFit>(
            nameof(Value),
            o => o.Value,
            (o, v) => o.Value = v,
            defaultBindingMode: BindingMode.TwoWay);

    private static readonly FrameFit[] s_choices = [FrameFit.Fit, FrameFit.Fill, FrameFit.None];

    public FrameFit Value
    {
        get;
        set
        {
            if (SetAndRaise(ValueProperty, ref field, value)) ShowValue();
        }
    }

    public void Connect(IValueEditorContext<FrameFit> context) => ConnectConfirmedValue(context, ValueProperty);

    private protected override int SelectedChoice => s_choices.IndexOf(Value);

    private protected override IEnumerable<TabStripItem> CreateItems()
    {
        foreach (FrameFit choice in s_choices)
        {
            var field = typeof(FrameFit).GetField(choice.ToString())!;
            var item = new TabStripItem
            {
                Content = TypeDisplayHelpers.GetLocalizedName(field),
                Tag = choice,
            };
            ToolTip.SetTip(item, TypeDisplayHelpers.GetLocalizedDescription(field));
            yield return item;
        }
    }

    private protected override void Choose(object choice)
    {
        if (choice is not FrameFit fit) return;

        FrameFit oldValue = Value;
        Value = fit;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<FrameFit>(fit, oldValue, ValueConfirmedEvent));
    }
}
