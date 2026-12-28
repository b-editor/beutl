using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.PropertyEditors;
using Beutl.Media;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The place on an axis, with the name and the ends that the font gives it.
internal sealed class FontAxisAdapter(IAnimatablePropertyAdapter<float> inner, FontAxis axis) : IAnimatablePropertyAdapter<float>, IAdapterForOthers
{
    public FontAxis Axis => axis;

    public Type ImplementedType => inner.ImplementedType;

    public Type PropertyType => inner.PropertyType;

    public string DisplayName => FontAxisNames.Find(axis.Tag) ?? axis.Name ?? axis.Tag;

    public string? Description => null;

    public bool IsReadOnly => inner.IsReadOnly;

    public bool HasExpression => inner.HasExpression;

    public IExpression<float>? Expression
    {
        get => inner.Expression;
        set => inner.Expression = value;
    }

    public IObservable<IExpression<float>?> ObserveExpression => inner.ObserveExpression;

    public KeyFrameAnimation<float>? Animation
    {
        get => inner.Animation;
        set => inner.Animation = value;
    }

    public IObservable<KeyFrameAnimation<float>?> ObserveAnimation => inner.ObserveAnimation;

    // Where the text stands on the axis without a setting.
    public object? GetDefaultValue() => axis.Default;

    public IProperty? GetEngineProperty() => inner.GetEngineProperty();

    public Attribute[] GetAttributes() => inner.GetAttributes();

    public float GetValue() => inner.GetValue();

    public void SetValue(float place) => inner.SetValue(place);

    public IObservable<float> GetObservable() => inner.GetObservable();

    public IPropertyAdapter CreateFor(CoreObject owner, IPropertyAdapter adapter)
        => adapter is IAnimatablePropertyAdapter<float> own ? new FontAxisAdapter(own, axis) : adapter;
}

// Edits the place on one axis of a variable font.
internal sealed class FontAxisEditorViewModel(FontAxisAdapter adapter) : ValueEditorViewModel<float>(adapter)
{
    private readonly FontAxis _axis = adapter.Axis;

    protected override bool CanEditUnderExpression => true;

    protected override float FromEdit(float edit) => Math.Clamp(edit, _axis.Minimum, _axis.Maximum);

    protected override float OffsetValue(float value, float from, float to) => NumericOffset.Add(value, from, to);

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is not NumberSliderEditor<float> number || IsDisposed) return;

        // An axis can span a thousand steps, as a weight does, or go from 0 to 1.
        (number.LargeChange, number.SmallChange) = (_axis.Maximum - _axis.Minimum) switch
        {
            <= 2 => (0.1f, 0.01f),
            <= 50 => (1f, 0.1f),
            _ => (10f, 1f),
        };
        number.Minimum = _axis.Minimum;
        number.Maximum = _axis.Maximum;
        number.Origin = _axis.Default;
        number.HapticReferenceValue = _axis.Default;
    }
}
