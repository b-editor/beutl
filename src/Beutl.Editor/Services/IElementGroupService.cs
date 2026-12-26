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
    /// Moves the elements in time and into the group, on rows of their own below what is in it. They keep their order.
    /// </summary>
    bool PutInto(Scene scene, Element group, IReadOnlyCollection<Element> elements, MediaTime deltaStart);

    /// <summary>Lets the rows of the group end with its content.</summary>
    bool FitToContent(Scene scene, Element element);
}
