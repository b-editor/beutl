using System.Diagnostics.CodeAnalysis;

namespace Beutl.Extensibility;

// The view model side of an editor whose control edits TEdit values; RegisterValue pairs it with IValueEditorControl<TEdit>.
public interface IValueEditorContext<TEdit> : IPropertyEditorContext
{
    // The value the control shows.
    IObservable<TEdit> EditValue { get; }

    // Applies a value the user is still changing, edited as the request says, and returns the value to show.
    TEdit PreviewEdit(TEdit value, ValueEditRequest request);

    // The underlying value a focused value box shows for editing when an expression is active.
    bool TryGetFocusedEditValue([MaybeNullWhen(false)] out TEdit value);

    // The input for the next incremental drag step, which can differ from the expression result on screen.
    TEdit GetIncrementValue(TEdit shown);

    // Records a change the user finished.
    void ConfirmEdit(TEdit oldValue, TEdit newValue);
}

// How the control edited a value it previews.
public readonly record struct ValueEditRequest
{
    // A drag or a wheel step offsets the value below an expression; text entry gives an absolute value.
    public bool Relative { get; init; }

    // Bit i set for each component i the user edited, or null when the control does not tell.
    public int? EditedComponents { get; init; }

    // A complete underlying value entered in a focused box below an expression.
    public bool Focused { get; init; }
}
