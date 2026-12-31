namespace Beutl.Editor.PropertyEditors;

// A host that shows one of several elements repeats each edit of its editors on the others, so that every element takes
// the edit as its own editor would: a value goes to the keyframe that element edits at its own playhead, and a command
// runs on its own values. Editors find it among their services.
internal interface IPropertyEditorMirror
{
    // Runs command on editor, then on an editor of the same properties of each other element, as one history entry; a
    // value shown while it is dragged takes none until it is set. The command gets how much later the element starts
    // than the one shown, so that a time on the shown element's clock falls on the same place of each. False while a
    // command runs, so that one inside it runs as it would alone.
    bool Run(
        PropertyEditorViewModel editor, Action<PropertyEditorViewModel, MediaTime> command, bool commit = true,
        string? commitName = null);

    // A value an editor writes, as another element takes it: a copy of its own in place of an object.
    object? CopyValue(object? value);

    // The mirror for editors of obj that edit in each other element what find gives by that element's own property, whatever is
    // at the place of obj there. obj is held by property, or joins it with the first edit. Null when find gives nothing for one
    // of the elements.
    IPropertyEditorMirror? WithCounterparts(CoreObject obj, IProperty property, Func<IProperty, CoreObject?> find);

    // What stands for obj, an object that the editors show, in each of the other elements, or null where nothing does.
    IReadOnlyList<CoreObject?> FindOthers(CoreObject obj);

    // Runs command, which changes the other elements itself, so that what it changes of the one shown does not reach them too.
    void RunAlone(Action command);

    // How the values the other elements have where the editor shows one differ from it, or null when they do not.
    IObservable<ElementValueDifference?> ObserveDifference(PropertyEditorViewModel editor);
}

// Text lists the values; Components says which numbers of a value with several differ, by their bits.
internal sealed record ElementValueDifference(string Text, int Components);
