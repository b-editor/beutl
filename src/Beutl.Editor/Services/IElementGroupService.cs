using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>
/// Makes groups that hold elements (<see cref="GroupElement"/>), and takes them apart. Links between elements are
/// <see cref="IElementStructureService.Group"/>'s. Each method commits at most one history entry, or joins the
/// transaction it is called in.
/// </summary>
internal interface IElementGroupService
{
    bool CanGroup(Scene scene, IReadOnlyCollection<Element> elements);

    /// <summary>
    /// Puts the elements that are not locked into a new group, where the front-most of them is. The groups among them
    /// go in with everything they hold.
    /// </summary>
    /// <returns>The new group's element, or <see langword="null"/> when they cannot be grouped.</returns>
    Element? Group(Scene scene, IReadOnlyCollection<Element> elements);

    bool CanUngroup(Scene scene, IReadOnlyCollection<Element> elements);

    /// <summary>
    /// Takes the groups among the elements apart, but not the groups in them. What they held stays where it is.
    /// </summary>
    /// <returns>The elements they held, and what is left of the groups' own elements.</returns>
    IReadOnlyList<Element> Ungroup(Scene scene, IReadOnlyCollection<Element> elements);

    /// <summary>
    /// Moves the elements in time and into the group, on rows of their own. They keep their order.
    /// </summary>
    /// <param name="row">The first of the new rows, or null for those below what is in the group.</param>
    bool PutInto(
        Scene scene,
        Element group,
        IReadOnlyCollection<Element> elements,
        MediaTime deltaStart,
        int? row = null
    );

    /// <summary>
    /// Finds where the elements go when they are dropped on rows of a group that are taken at that time: into the group, on
    /// rows that are put in there.
    /// </summary>
    /// <param name="anchor">The one of the elements that says which group.</param>
    /// <returns>Null when they have room, or when no group would hold the anchor.</returns>
    (Element Group, int Row)? FindTakenRows(
        Scene scene,
        IReadOnlyCollection<Element> elements,
        Element anchor,
        MediaTime deltaStart,
        int deltaLayer
    );

    /// <summary>Lets the rows of the group end with its content.</summary>
    bool FitToContent(Scene scene, Element element);
}
