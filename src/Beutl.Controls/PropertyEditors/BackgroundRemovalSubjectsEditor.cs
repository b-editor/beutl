using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Beutl.Extensibility;
using Beutl.Media.Mattes;

namespace Beutl.Controls.PropertyEditors;

// A switch between keeping every subject of a picture and the ones that are picked on the preview.
public class BackgroundRemovalSubjectsEditor : SwitchEditor, IValueEditorControl<BackgroundRemovalSubjects>
{
    public static readonly DirectProperty<BackgroundRemovalSubjectsEditor, BackgroundRemovalSubjects> ValueProperty =
        AvaloniaProperty.RegisterDirect<BackgroundRemovalSubjectsEditor, BackgroundRemovalSubjects>(
            nameof(Value),
            o => o.Value,
            (o, v) => o.Value = v,
            defaultBindingMode: BindingMode.TwoWay);

    private static readonly BackgroundRemovalSubjects[] s_choices =
        [BackgroundRemovalSubjects.All, BackgroundRemovalSubjects.Picked];

    // The user chose a word, after its value was taken. The second value says that it was chosen before as well.
    public event Action<BackgroundRemovalSubjects, bool>? Chosen;

    public BackgroundRemovalSubjects Value
    {
        get;
        set
        {
            if (SetAndRaise(ValueProperty, ref field, value)) ShowValue();
        }
    }

    public void Connect(IValueEditorContext<BackgroundRemovalSubjects> context) => ConnectConfirmedValue(context, ValueProperty);

    private protected override int SelectedChoice => s_choices.IndexOf(Value);

    private protected override IEnumerable<TabStripItem> CreateItems()
        => s_choices.Select(choice => new TabStripItem
        {
            Content = TypeDisplayHelpers.GetLocalizedName(typeof(BackgroundRemovalSubjects).GetField(choice.ToString())!),
            Tag = choice,
        });

    private protected override void Choose(object choice)
    {
        // Of different ones the value is the first, which the others can be given as well.
        if (choice is not BackgroundRemovalSubjects subjects || (subjects == Value && !IsMixed)) return;

        BackgroundRemovalSubjects oldValue = Value;
        Value = subjects;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<BackgroundRemovalSubjects>(subjects, oldValue, ValueConfirmedEvent));
        Chosen?.Invoke(subjects, false);
    }

    private protected override void ChooseAgain(object choice)
    {
        if (choice is BackgroundRemovalSubjects subjects) Chosen?.Invoke(subjects, true);
    }
}
