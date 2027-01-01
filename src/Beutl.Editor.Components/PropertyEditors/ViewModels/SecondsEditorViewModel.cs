using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// A length of time as a number of seconds, for a property with that unit. A place in a file or on the timeline is a time code
// (MediaTimeEditorViewModel).
internal sealed class SecondsEditorViewModel(IPropertyAdapter<MediaTime> property) : PropertyEditorViewModel<MediaTime, double>(property)
{
    protected override bool CanEditUnderExpression => true;

    public static bool Edits(IPropertyAdapter property)
        => property.GetAttributes().OfType<UnitAttribute>().Any(attribute => attribute.Unit == PropertyUnit.Seconds);

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is not NumberEditor<double> editor || IsDisposed) return;

        DragSession.Connect(editor, this, EndPreview, CompleteElementRepair);
        editor.LargeChange = 0.1;
        editor.SmallChange = 0.01;
        editor.NumberFormat = "0.00##";
        if (editor is NumberSliderEditor<double> slider)
            (slider.Minimum, slider.Maximum) = FindRange();
    }

    protected override double ToEdit(MediaTime value) => value.ToSeconds();

    // The nearest time that the property takes, as it takes its default value for one that it does not take.
    protected override MediaTime FromEdit(double edit)
    {
        (double minimum, double maximum) = FindRange();
        return MediaTime.TryFromSeconds(Math.Clamp(edit, minimum, maximum), out MediaTime value) ? value : ShownValue.Value;
    }

    private (double Minimum, double Maximum) FindRange()
    {
        const double longest = 1_000_000_000;
        return PropertyAdapter.GetAttributes().OfType<RangeAttribute>().FirstOrDefault() is { } range
            ? (ToSeconds(range.Minimum), Math.Min(ToSeconds(range.Maximum), longest))
            : (-longest, longest);

        // The attribute has its limits as text until it has checked a value.
        static double ToSeconds(object limit)
            => (limit as TimeSpan? ?? TimeSpan.Parse((string)limit, CultureInfo.InvariantCulture)).TotalSeconds;
    }

    protected override MediaTime OffsetValue(MediaTime value, MediaTime from, MediaTime to) => value + (to - from);
}
