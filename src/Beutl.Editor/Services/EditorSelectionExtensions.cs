using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

public static class EditorSelectionExtensions
{
    // What Delete acts on, from the timeline or the menu: the selected elements, those linked with them, and everything in
    // the groups among them.
    public static Element[] GetTargetElements(this IEditorSelection selection, Scene scene)
        => DuplicateHelper.FindTargets(scene, selection.SelectedElements.Select(element => element.Id.Value));

    // The first of them on the timeline is the one that commands and the properties follow.
    internal static void SelectOnly(this IEditorSelection selection, IReadOnlyCollection<Element> elements)
    {
        selection.SelectedElements.RemoveRange(0, selection.SelectedElements.Count);
        selection.SelectedElements.AddRange(elements);
        selection.Select(FindFirst(elements));
    }

    // Adds the element to those that are selected, which commands and the properties follow then, or takes it out of them.
    internal static void Toggle(this IEditorSelection selection, Element element)
    {
        if (!selection.SelectedElements.Contains(element))
        {
            selection.SelectedElements.Add(element);
            selection.Select(element);
            return;
        }

        selection.SelectedElements.Remove(element);
        if (ReferenceEquals(selection.SelectedObject.Value, element)) selection.Select(FindFirst(selection.SelectedElements));
    }

    // The one that is followed already stays that.
    public static void SelectAll(this IEditorSelection selection, Scene scene)
    {
        selection.SelectedElements.AddRange(scene.Children.Except(selection.SelectedElements).ToArray());
        if (selection.SelectedObject.Value is not Element) selection.Select(FindFirst(selection.SelectedElements));
    }

    private static Element? FindFirst(IEnumerable<Element> elements)
        => elements.OrderBy(element => element.Start.Value).ThenBy(element => element.ZIndex.Value).FirstOrDefault();
}
