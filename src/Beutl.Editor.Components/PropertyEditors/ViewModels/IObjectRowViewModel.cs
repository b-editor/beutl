using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// An object with a row of its own in the element panel, which opens to show its properties.
internal interface IObjectRowViewModel
{
    // What the row says about the object while it is shut, or null for nothing.
    IReadOnlyReactiveProperty<string?> Summary { get; }

    // Whether the object has properties here that can be put back: a group has none, and an editor of its own can keep its.
    IReadOnlyReactiveProperty<bool> CanResetProperties { get; }

    // Puts every property of the object back to its default, as one edit.
    void ResetProperties();
}
