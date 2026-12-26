using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

public static class EditorSelectionExtensions
{
    // What Delete acts on, from the timeline or the menu: the selected elements, those linked with them, and everything in
    // the groups among them.
    public static Element[] GetTargetElements(this IEditorSelection selection, Scene scene) =>
        DuplicateHelper.FindTargets(scene, selection.SelectedElements.Select(element => element.Id.Value));

    // The first of them on the timeline is the one that commands and the properties follow.
    internal static void SelectOnly(this IEditorSelection selection, IReadOnlyCollection<Element> elements)
    {
        selection.SelectedElements.RemoveRange(0, selection.SelectedElements.Count);
        selection.SelectedElements.AddRange(elements);
        selection.Select(
            elements.OrderBy(element => element.Start.Value).ThenBy(element => element.ZIndex.Value).FirstOrDefault()
        );
    }

    public static void SelectAll(this IEditorSelection selection, Scene scene) =>
        selection.SelectedElements.AddRange(scene.Children.Except(selection.SelectedElements).ToArray());
}
