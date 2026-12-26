using Beutl.Graphics.Transitions;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;

namespace Beutl.Editor.Services;

/// <summary>Which end of an element a clip boundary transition sits at.</summary>
public enum ElementEdge
{
    Start,

    End,
}

/// <summary>Reads and writes the transition sides of an element without committing history.</summary>
public static class ElementTransitionEdits
{
    /// <summary>
    /// Gets the transition that decides how the boundary at <paramref name="edge"/> of
    /// <paramref name="element"/> blends: the incoming side's when both elements set one, which may belong
    /// to the element across the edge. When the boundary blends nothing, for example because the
    /// transition is disabled, gets this element's own side there.
    /// </summary>
    public static ClipTransition? GetDecidingTransition(Element element, ElementEdge edge)
    {
        ArgumentNullException.ThrowIfNull(element);
        TransitionBoundary? boundary =
            edge == ElementEdge.Start
                ? ElementTransitions.GetBoundaryAtStart(element)
                : ElementTransitions.GetBoundaryAtEnd(element);
        return boundary?.Transition ?? GetTransition(element, edge);
    }

    public static ClipTransition? GetTransition(Element element, ElementEdge edge)
    {
        ArgumentNullException.ThrowIfNull(element);
        return edge == ElementEdge.Start ? element.EnterTransition.Value : element.ExitTransition.Value;
    }

    // Returns whether the side changed.
    public static bool SetTransition(Element element, ElementEdge edge, ClipTransition? transition)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (ReferenceEquals(GetTransition(element, edge), transition))
            return false;

        if (edge == ElementEdge.Start)
            element.EnterTransition.Value = transition;
        else
            element.ExitTransition.Value = transition;
        return true;
    }

    /// <summary>
    /// Gets whether <paramref name="type"/> is a transition that can be created: a concrete
    /// <see cref="ClipTransition"/> with a public parameterless constructor, other than the stand-in for one
    /// whose type could not be loaded.
    /// </summary>
    public static bool IsTransitionType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.IsAssignableTo(typeof(ClipTransition))
            && !type.IsAbstract
            && !type.ContainsGenericParameters
            && !type.IsAssignableTo(typeof(IFallback))
            && type.GetConstructor(Type.EmptyTypes) != null;
    }

    /// <summary>
    /// Gets whether <paramref name="type"/> can be created for a library item, either as a transition with
    /// a public parameterless constructor or by the configured factory of <paramref name="libraryItemId"/>.
    /// </summary>
    public static bool IsTransitionType(Type type, LibraryService? library, string? libraryItemId)
    {
        ArgumentNullException.ThrowIfNull(type);
        return IsTransitionType(type, ResolveConfiguredItem(library, libraryItemId));
    }

    internal static bool IsTransitionType(Type type, SingleTypeLibraryItem? configured) =>
        IsTransitionType(type) || IsConfiguredTransitionType(type, configured);

    internal static SingleTypeLibraryItem? ResolveConfiguredItem(LibraryService? library, string? libraryItemId) =>
        string.IsNullOrWhiteSpace(libraryItemId) ? null : library?.FindItem(libraryItemId) as SingleTypeLibraryItem;

    internal static bool IsConfiguredTransitionType(Type type, SingleTypeLibraryItem? item) =>
        type.IsAssignableTo(typeof(ClipTransition))
        && !type.IsAbstract
        && !type.ContainsGenericParameters
        && !type.IsAssignableTo(typeof(IFallback))
        && item is { InstanceFactory: not null }
        && item.ImplementationType == type;

    /// <summary>Creates a transition of <paramref name="transitionType"/> lasting <paramref name="duration"/>.</summary>
    public static ClipTransition CreateTransition(Type transitionType, MediaTime duration) =>
        CreateTransition(transitionType, duration, null, null);

    public static ClipTransition CreateTransition(
        Type transitionType,
        MediaTime duration,
        LibraryService? library,
        string? libraryItemId
    ) => CreateTransition(transitionType, duration, ResolveConfiguredItem(library, libraryItemId));

    internal static ClipTransition CreateTransition(
        Type transitionType,
        MediaTime duration,
        SingleTypeLibraryItem? configured
    )
    {
        ArgumentNullException.ThrowIfNull(transitionType);
        if (!IsTransitionType(transitionType) && !IsConfiguredTransitionType(transitionType, configured))
        {
            throw new ArgumentException(
                $"'{transitionType}' is not a transition type that can be created.",
                nameof(transitionType)
            );
        }

        return CreateTransitionFromItem(transitionType, duration, configured);
    }

    private static ClipTransition CreateTransitionFromItem(
        Type transitionType,
        MediaTime duration,
        SingleTypeLibraryItem? configured
    )
    {
        object instance = LibraryItemFactory.CreateInstance(configured, transitionType);
        if (instance is not ClipTransition transition)
        {
            throw new InvalidOperationException(
                $"Could not create a {typeof(ClipTransition)} from '{transitionType}'."
            );
        }

        transition.Duration.Value = duration;
        return transition;
    }

    /// <summary>
    /// Creates a transition of <paramref name="transitionType"/> with the timing of <paramref name="source"/>,
    /// so a boundary can change how it blends without moving.
    /// </summary>
    public static ClipTransition ChangeType(ClipTransition source, Type transitionType) =>
        ChangeType(source, transitionType, null, null);

    public static ClipTransition ChangeType(
        ClipTransition source,
        Type transitionType,
        LibraryService? library,
        string? libraryItemId
    ) => ChangeType(source, transitionType, ResolveConfiguredItem(library, libraryItemId));

    internal static ClipTransition ChangeType(
        ClipTransition source,
        Type transitionType,
        SingleTypeLibraryItem? configured
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        bool useFactory = IsConfiguredTransitionType(transitionType, configured);
        if (!IsTransitionType(transitionType) && !useFactory)
        {
            throw new ArgumentException(
                $"'{transitionType}' is not a transition type that can be created.",
                nameof(transitionType)
            );
        }

        ClipTransition transition = CreateTransitionFromItem(
            transitionType,
            source.Duration.Value,
            useFactory ? configured : null
        );
        if (!useFactory)
        {
            transition.Easing.Value = source.Easing.Value;
            transition.Easing.Expression = source.Easing.Expression;
            transition.IsEnabled.Value = source.IsEnabled.Value;
        }

        return transition;
    }

    /// <summary>
    /// Gets the element that meets <paramref name="edge"/> of <paramref name="element"/> on the same layer,
    /// or <see langword="null"/> when none does.
    /// </summary>
    public static Element? FindPartner(Element element, ElementEdge edge)
    {
        ArgumentNullException.ThrowIfNull(element);
        return edge == ElementEdge.Start
            ? ElementTransitions.FindPrevious(element)
            : ElementTransitions.FindNext(element);
    }

    /// <summary>
    /// Gets whether a locked element meets <paramref name="edge"/> of <paramref name="element"/> and sets
    /// an enabled side of the transition there, so the boundary cannot be removed from this element.
    /// </summary>
    public static bool HasLockedSideAcross(Element element, ElementEdge edge)
    {
        ArgumentNullException.ThrowIfNull(element);
        return FindLockedPartner(element, edge) is { } partner
            && GetTransition(partner, Opposite(edge)) is { IsEnabled.Value: true };
    }

    /// <summary>
    /// Gets whether the transition at <paramref name="edge"/> of <paramref name="element"/> is decided by a
    /// locked element across it: at an end, the element after it decides how the boundary blends when it
    /// sets an enabled enter transition, so a type picked at this side would show no difference.
    /// </summary>
    public static bool IsDecidedAcrossLock(Element element, ElementEdge edge)
    {
        ArgumentNullException.ThrowIfNull(element);
        return edge == ElementEdge.End
            && FindLockedPartner(element, edge) is { EnterTransition.Value.IsEnabled.Value: true };
    }

    private static Element? FindLockedPartner(Element element, ElementEdge edge)
    {
        return FindPartner(element, edge) is { } partner && FindEditablePartner(element, edge) == null ? partner : null;
    }

    private static ElementEdge Opposite(ElementEdge edge) =>
        edge == ElementEdge.Start ? ElementEdge.End : ElementEdge.Start;

    internal static Element? FindEditablePartner(Element element, ElementEdge edge)
    {
        Element? partner = FindPartner(element, edge);
        if (partner == null || partner.HierarchicalParent is not Scene scene)
            return partner;

        return scene.IsElementLocked(partner) ? null : partner;
    }
}
