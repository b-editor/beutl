using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// An object with a row of its own in the element panel, which opens to show its properties.
internal interface IObjectRowViewModel
{
    // What the row says about the object while it is shut, or null for nothing.
    IReadOnlyReactiveProperty<string?> Summary { get; }

    // Puts every property of the object back to its default, as one edit.
    void ResetProperties();
}
