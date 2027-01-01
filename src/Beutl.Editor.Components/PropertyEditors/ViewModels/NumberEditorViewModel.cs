using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Numerics;
using Beutl.Controls.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public class NumberEditorViewModel<T>(IPropertyAdapter<T> property) : ValueEditorViewModel<T>(property)
    where T : struct, INumber<T>
{
    protected override bool CanEditUnderExpression => true;

    protected override T OffsetValue(T value, T from, T to) => Beutl.Animation.NumericOffset.Add(value, from, to);

    // The values that a list offers beside the box, or null for a number without a list.
    public NumberChoicesAttribute? Choices { get; } = property.GetAttributes().OfType<NumberChoicesAttribute>().FirstOrDefault();

    // The values with their names, the word for 0 first.
    public IEnumerable<(string Text, T Value)> ListChoices()
        => Choices is not { } choices ? []
            : (choices.GetZeroName() is { } zero ? new[] { (zero, T.Zero) } : [])
                .Concat(choices.Choices.Select(value => (value.ToString(CultureInfo.CurrentCulture) + UnitSymbol, T.CreateChecked(value))));

    // The most small steps a slider spans. Past that, a step is far less than a pixel of its thumb's travel, so that the
    // thumb shows nothing of a drag.
    private const double MaxSliderSteps = 2000;

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is NumberEditor<T> editor && !Disposables.IsDisposed)
        {
            editor.HapticReferenceValue = GetDefaultValue() is T value ? value : T.Zero;
            VectorEditorBindingHelper.ApplyNumberAttributes<T>(
                PropertyAdapter,
                (large, small) =>
                {
                    editor.LargeChange = large;
                    editor.SmallChange = small;
                },
                format => editor.NumberFormat = format);

            editor.ZeroName = Choices?.GetZeroName();
            if (editor is NumberSliderEditor<T> slider)
                ApplyRange(slider);
        }
    }

    // The slider spans the property's RangeAttribute and starts its fill at the default value.
    private void ApplyRange(NumberSliderEditor<T> slider)
    {
        bool hasRange = TryGetRange(out double minimum, out double maximum);
        if (hasRange)
        {
            slider.Minimum = minimum;
            slider.Maximum = maximum;
        }

        slider.ShowsRange = hasRange && CanShowRange(minimum, maximum);
        slider.Origin = GetDefaultValue() is T value ? double.CreateTruncating(value) : 0;
    }

    // Whether a slider can show the range: with room between its ends for a few steps and not for more than that.
    private bool CanShowRange(double minimum, double maximum)
    {
        double step = PropertyAdapter.GetAttributes().OfType<NumberStepAttribute>().FirstOrDefault()?.SmallChange ?? 1;
        double steps = (maximum - minimum) / step;
        return steps is >= 2 and <= MaxSliderSteps;
    }

    // The bounds of the property's RangeAttribute; one given as text, such as "max", is not a number yet.
    private bool TryGetRange(out double minimum, out double maximum)
    {
        if (PropertyAdapter.GetAttributes().OfType<RangeAttribute>().FirstOrDefault() is
            { Minimum: IConvertible and not string, Maximum: IConvertible and not string } range)
        {
            minimum = Convert.ToDouble(range.Minimum, CultureInfo.InvariantCulture);
            maximum = Convert.ToDouble(range.Maximum, CultureInfo.InvariantCulture);
            return true;
        }

        minimum = maximum = 0;
        return false;
    }
}
