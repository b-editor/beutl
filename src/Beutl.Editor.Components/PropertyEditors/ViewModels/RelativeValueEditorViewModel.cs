using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The relative point and rectangle editors: components replaced under an expression, the uniform toggle and the unit.
public abstract class RelativeValueEditorViewModel<T>(IPropertyAdapter<T> property)
    : ValueEditorViewModel<T>(property),
        IConfigureUniformEditor,
        IRelativeUnitEditor,
        IVectorNumbers
{
    bool IVectorNumbers.IsSize => false;

    bool IVectorNumbers.StartsAsOne => false;

    IObservable<bool> IVectorNumbers.AreSame =>
        Value.Select(value => EqualityComparer<T>.Default.Equals(value, United(value))).DistinctUntilChanged();

    void IVectorNumbers.Unite()
    {
        if (Mirrors((editor, _) => ((IVectorNumbers)editor).Unite()))
            return;

        T value = GetEditingValue()!;
        SetValue(value, United(value));
    }

    // The value with its first number in place of every other.
    private protected abstract T United(T value);

    protected override bool CanEditUnderExpression => true;

    protected override T ReplaceUnderExpression(T underlying, T shown, T input) =>
        Beutl.Animation.ComponentAnimations.ReplaceEditedComponents(underlying, shown, input);

    protected override T ReplaceUnderExpression(T underlying, T shown, T input, int editedComponents) =>
        Beutl.Animation.ComponentAnimations.ReplaceEditedComponents(underlying, input, editedComponents);

    public ReactivePropertySlim<bool> IsUniformEditorEnabled { get; } = new();

    IObservable<Graphics.RelativeUnit> IRelativeUnitEditor.Unit => Value.Select(GetUnit);

    // Each selected element puts its own value in the unit.
    void IRelativeUnitEditor.SetUnit(Graphics.RelativeUnit unit)
    {
        if (Mirrors((editor, _) => ((IRelativeUnitEditor)editor).SetUnit(unit)))
            return;
        T value = GetEditingValue();
        SetValue(value, WithUnit(value, unit));
    }

    protected abstract Graphics.RelativeUnit GetUnit(T value);

    protected abstract T WithUnit(T value, Graphics.RelativeUnit unit);
}
