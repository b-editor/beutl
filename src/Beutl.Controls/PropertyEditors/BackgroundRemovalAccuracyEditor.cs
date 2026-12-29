using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Beutl.Extensibility;
using Beutl.Media.Mattes;

namespace Beutl.Controls.PropertyEditors;

// A switch between the models that remove backgrounds, where a computer has two.
public class BackgroundRemovalAccuracyEditor : SwitchEditor, IValueEditorControl<BackgroundRemovalAccuracy>
{
    public static readonly DirectProperty<BackgroundRemovalAccuracyEditor, BackgroundRemovalAccuracy> ValueProperty =
        AvaloniaProperty.RegisterDirect<BackgroundRemovalAccuracyEditor, BackgroundRemovalAccuracy>(
            nameof(Value),
            o => o.Value,
            (o, v) => o.Value = v,
            defaultBindingMode: BindingMode.TwoWay);

    private static readonly BackgroundRemovalAccuracy[] s_choices =
        [BackgroundRemovalAccuracy.Standard, BackgroundRemovalAccuracy.High];

    public BackgroundRemovalAccuracy Value
    {
        get;
        set
        {
            if (SetAndRaise(ValueProperty, ref field, value)) ShowValue();
        }
    }

    public void Connect(IValueEditorContext<BackgroundRemovalAccuracy> context) => ConnectConfirmedValue(context, ValueProperty);

    private protected override int SelectedChoice => s_choices.IndexOf(Value);

    private protected override IEnumerable<TabStripItem> CreateItems()
        => s_choices.Select(choice => new TabStripItem
        {
            Content = TypeDisplayHelpers.GetLocalizedName(typeof(BackgroundRemovalAccuracy).GetField(choice.ToString())!),
            Tag = choice,
        });

    private protected override void Choose(object choice)
    {
        // Of different ones the value is the first, which the others can be given as well.
        if (choice is not BackgroundRemovalAccuracy accuracy || (accuracy == Value && !IsMixed)) return;

        BackgroundRemovalAccuracy oldValue = Value;
        Value = accuracy;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<BackgroundRemovalAccuracy>(accuracy, oldValue, ValueConfirmedEvent));
    }
}
