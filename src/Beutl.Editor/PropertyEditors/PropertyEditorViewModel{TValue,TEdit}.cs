using System.Diagnostics.CodeAnalysis;
using System.Reactive.Linq;
using Beutl.Extensibility;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.PropertyEditors;

// A view model whose control edits TEdit values, such as a pair of numbers for a point.
// RegisterValue pairs it with a control that implements IValueEditorControl<TEdit>.
public abstract class PropertyEditorViewModel<TValue, TEdit>
    : PropertyEditorViewModel<TValue>,
        IValueEditorContext<TEdit>
{
    private ReadOnlyReactivePropertySlim<TEdit>? _editValue;

    protected PropertyEditorViewModel(IPropertyAdapter<TValue> property)
        : base(property) { }

    public IObservable<TEdit> EditValue =>
        _editValue ??= ShownValue.Select(value => ToEdit(value)).ToReadOnlyReactivePropertySlim().AddTo(Disposables)!;

    // The value the control edits for a value of the property.
    protected abstract TEdit ToEdit(TValue value);

    // The value of the property that an edit stands for.
    protected abstract TValue FromEdit(TEdit edit);

    // Without an expression the value is absolute, and the mask still tells other selected elements what to take.
    public virtual TEdit PreviewEdit(TEdit value, ValueEditRequest request)
    {
        if (request.Focused)
        {
            return HasExpression.Value
                ? ToEdit(SetCurrentValueAndGetCoerced(FromEdit(value), relative: false, directUnderlying: true)!)
                : PreviewRelative(value);
        }

        if (request.Relative && HasExpression.Value)
            return PreviewRelative(value);

        if (request.EditedComponents is { } editedComponents)
        {
            if (IsDisposed)
                return value;
            return ToEdit(
                SetCurrentValueAndGetCoerced(FromEdit(value), relative: false, editedComponents: editedComponents)!
            );
        }

        return HasExpression.Value
            ? ToEdit(SetCurrentValueAndGetCoerced(FromEdit(value), relative: false)!)
            : PreviewRelative(value);
    }

    private TEdit PreviewRelative(TEdit value)
    {
        if (IsDisposed)
            return value;
        return ToEdit(SetCurrentValueAndGetCoerced(FromEdit(value))!);
    }

    public bool TryGetFocusedEditValue([MaybeNullWhen(false)] out TEdit value)
    {
        if (!IsDisposed && HasExpression.Value && !BlocksValueEdit)
        {
            value = ToEdit(GetEditingValue()!);
            return true;
        }

        value = default;
        return false;
    }

    public TEdit GetIncrementValue(TEdit shown) => ToEdit(base.GetIncrementValue(FromEdit(shown))!);

    public virtual void ConfirmEdit(TEdit oldValue, TEdit newValue)
    {
        if (IsDisposed)
            return;
        SetValue(FromEdit(oldValue), FromEdit(newValue));
    }

    internal override bool TryConnect(object control)
    {
        if (control is not IValueEditorControl<TEdit> valueControl)
            return false;

        valueControl.Connect(this);
        return true;
    }
}
