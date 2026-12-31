using Reactive.Bindings;

namespace Beutl.Editor.Components.SceneInputs.ViewModels;

// What the row of a scene's input offers in the panel of a placement of that scene, beyond what any row does.
internal interface IPlacedSceneInputCommands
{
    // The properties that the row edits, as those nested in its value find these commands too.
    IReadOnlyList<IProperty> Properties { get; }

    // Whether the placement has a value of its own in place of the scene's.
    IReadOnlyReactiveProperty<bool> IsChanged { get; }

    // Makes the value shown the placement's, for what can show it only in the project, such as the graph editor.
    void Keep();

    // Makes the value shown that of each placement that is edited, as the first part of an edit that is not committed yet. A
    // preview that ends where it began gives it back.
    void KeepForEdit();

    // Goes back to the scene's value, as one step of the history.
    void Revert();
}
