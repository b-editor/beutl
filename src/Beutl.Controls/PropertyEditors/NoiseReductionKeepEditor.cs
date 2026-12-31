using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Beutl.Audio.Effects;
using Beutl.Extensibility;

namespace Beutl.Controls.PropertyEditors;

// A switch between keeping only voices and keeping the other sounds too.
public class NoiseReductionKeepEditor : SwitchEditor, IValueEditorControl<NoiseReductionKeep>
{
    public static readonly DirectProperty<NoiseReductionKeepEditor, NoiseReductionKeep> ValueProperty =
        AvaloniaProperty.RegisterDirect<NoiseReductionKeepEditor, NoiseReductionKeep>(
            nameof(Value),
            o => o.Value,
            (o, v) => o.Value = v,
            defaultBindingMode: BindingMode.TwoWay);

    private static readonly NoiseReductionKeep[] s_choices = [NoiseReductionKeep.VoiceOnly, NoiseReductionKeep.OtherSounds];
    private TabStripItem? _voiceOnly;

    // Whether this computer can isolate voices.
    public bool AllowsVoiceOnly
    {
        get;
        set
        {
            field = value;
            _voiceOnly?.IsEnabled = value;
        }
    } = true;

    public NoiseReductionKeep Value
    {
        get;
        set
        {
            if (SetAndRaise(ValueProperty, ref field, value)) ShowValue();
        }
    }

    public void Connect(IValueEditorContext<NoiseReductionKeep> context) => ConnectConfirmedValue(context, ValueProperty);

    private protected override int SelectedChoice => s_choices.IndexOf(Value);

    private protected override IEnumerable<TabStripItem> CreateItems()
    {
        foreach (NoiseReductionKeep choice in s_choices)
        {
            var field = typeof(NoiseReductionKeep).GetField(choice.ToString())!;
            var item = new TabStripItem { Content = TypeDisplayHelpers.GetLocalizedName(field), Tag = choice };
            ToolTip.SetTip(item, TypeDisplayHelpers.GetLocalizedDescription(field));
            if (choice == NoiseReductionKeep.VoiceOnly)
            {
                item.IsEnabled = AllowsVoiceOnly;
                _voiceOnly = item;
            }

            yield return item;
        }
    }

    private protected override void Choose(object choice)
    {
        // Of different ones the value is the first, which the others can be given as well.
        if (choice is not NoiseReductionKeep keep || (keep == Value && !IsMixed)) return;

        NoiseReductionKeep oldValue = Value;
        Value = keep;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<NoiseReductionKeep>(keep, oldValue, ValueConfirmedEvent));
    }
}
