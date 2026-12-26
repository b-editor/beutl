using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

public static class EditorSelectionExtensions
{
    // What Delete acts on, from the timeline or the menu: the selected elements, those linked with them, and everything in
    // the groups among them.
    public static Element[] GetTargetElements(this IEditorSelection selection, Scene scene)
        => DuplicateHelper.FindTargets(scene, selection.SelectedElements.Select(element => element.Id.Value));

    public static void SelectAll(this IEditorSelection selection, Scene scene)
        => selection.SelectedElements.AddRange(scene.Children.Except(selection.SelectedElements).ToArray());
}
