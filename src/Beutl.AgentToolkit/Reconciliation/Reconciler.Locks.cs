using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.AgentToolkit.Sessions;
using Beutl.Collections.Pooled;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Reconciliation;

public sealed partial class Reconciler
{
    private const string LockHint = "Agents can lock elements and layers but cannot unlock them.";

    // Agent edits follow the editor's locks (Scene.IsElementLockedByUser): a locked element, or one on a
    // locked layer or in a locked group, cannot change, and nothing may be placed on a locked layer
    // or in a locked group;
    // locking is allowed, unlocking is not. An element that could not be fully loaded may only be deleted
    // or repaired, as in the editor.
    // Elements and layers are matched by Id, not by change path, because the diff keeps the caller's key spelling.
    private static void ThrowIfLockedChanges(IEditingSession session, CoreObject sandboxRoot, JsonObject currentDocument)
    {
        if (session.Root is not Scene scene || sandboxRoot is not Scene sandbox)
        {
            return;
        }

        Element[] lockedElements = scene.Children.Where(scene.IsElementLockedByUser).ToArray();
        TimelineLayer[] lockedLayers = scene.Layers.Where(layer => layer.IsLocked.Value).ToArray();
        Element[] protectedElements = scene.Children
            .Where(element => element.IsRecoveryProtected && !scene.IsElementLockedByUser(element))
            .ToArray();
        if (lockedElements.Length == 0 && lockedLayers.Length == 0 && protectedElements.Length == 0)
        {
            return;
        }

        ToolError? error = FindDuplicatedLockedElement(scene, sandbox, lockedElements)
                           ?? FindChangedLockedElement(session, scene, sandbox, lockedElements, currentDocument)
                           ?? FindUnrepairedProtectedElement(session, scene, sandbox, protectedElements, currentDocument)
                           ?? FindRegroupedLockedElement(scene, sandbox, lockedElements)
                           ?? FindChangedTransitionAtLockedElement(scene, sandbox, lockedElements)
                           ?? FindElementPlacedOverLockedElement(scene, sandbox, lockedElements)
                           ?? FindRestackedLockedElement(scene, sandbox, lockedElements)
                           ?? FindUnlockedLayer(scene, sandbox, lockedLayers)
                           ?? FindElementPlacedOnLockedLayer(scene, sandbox)
                           ?? FindElementPlacedInLockedGroup(scene, sandbox);
        if (error is not null)
        {
            throw new ReconcileException(error);
        }
    }

    // A corrupted project can repeat an element Id, and the applier then edits whichever copy comes
    // first, so a locked copy cannot be told apart from the others. Refuse until the project is repaired.
    private static ToolError? FindDuplicatedLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
    {
        if (lockedElements.Length == 0)
        {
            return null;
        }

        Dictionary<Guid, int> currentCounts = CountIds(scene.Children);
        Dictionary<Guid, int> appliedCounts = CountIds(sandbox.Children);
        foreach (Element locked in lockedElements)
        {
            if (currentCounts.GetValueOrDefault(locked.Id.Value) > 1 || appliedCounts.GetValueOrDefault(locked.Id.Value) > 1)
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(locked)} is locked and shares its Id with another element, so its lock cannot be checked.",
                    ElementTarget(locked),
                    "The project has duplicate element Ids that must be repaired before an agent can edit this scene, for example by removing one copy in the timeline.");
            }
        }

        return null;
    }

    // As in the editor (ElementStructureService.Group and Ungroup), a locked element is never added to a
    // group, taken out of one or moved to another, so the locked members of a group stay together. Its group
    // may only lose unlocked members, and it may be left alone only when the others were deleted, since
    // deleting an element prunes its group.
    private static ToolError? FindRegroupedLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
    {
        if (lockedElements.Length == 0 || (scene.Groups.Count == 0 && sandbox.Groups.Count == 0))
        {
            return null;
        }

        HashSet<Guid> lockedIds = lockedElements.Select(element => element.Id.Value).ToHashSet();
        ILookup<Guid, ImmutableHashSet<Guid>> groupsBefore = GroupsHolding(scene, lockedIds);
        ILookup<Guid, ImmutableHashSet<Guid>> groupsAfter = GroupsHolding(sandbox, lockedIds);
        // The group each original became. Its other locked members must be in that one too, which also spares
        // them IsSubsetOf, since it copies the original into a new set on each call.
        var keptGroups = new Dictionary<ImmutableHashSet<Guid>, ImmutableHashSet<Guid>>();
        HashSet<Guid> remaining = sandbox.Children.Select(element => element.Id.Value).ToHashSet();
        foreach (Element locked in lockedElements)
        {
            ImmutableHashSet<Guid>[] before = groupsBefore[locked.Id.Value].ToArray();
            ImmutableHashSet<Guid>[] after = groupsAfter[locked.Id.Value].ToArray();
            // The editor never puts an element in two groups, so that comes from a corrupted project, whose
            // groups cannot be matched before and after the edit. Refuse until the project is repaired.
            if (before.Length > 1)
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(locked)} is locked and is in more than one group, so its grouping cannot be checked.",
                    ElementTarget(locked),
                    "The project has overlapping groups containing a locked element, which must be repaired before an agent can edit this scene.");
            }

            ImmutableHashSet<Guid>? original = before.FirstOrDefault();
            bool kept = after.Length switch
            {
                0 => original is null || !original.Any(id => id != locked.Id.Value && remaining.Contains(id)),
                1 => original is not null
                     && (keptGroups.TryGetValue(original, out ImmutableHashSet<Guid>? keptGroup)
                         ? keptGroup == after[0]
                         : after[0].IsSubsetOf(original) && keptGroups.TryAdd(original, after[0])),
                _ => false,
            };
            if (!kept)
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(locked)} is locked, so an agent cannot add it to a group, take it out of its group or move it to another.",
                    ElementTarget(locked),
                    $"Keep the Groups entry that holds this element as it is; unlocked members may leave it. Or ask the user to unlock the element in the timeline. {LockHint}");
            }
        }

        return null;
    }

    // Every group holding each of these elements, from one pass over the groups rather than one per element.
    private static ILookup<Guid, ImmutableHashSet<Guid>> GroupsHolding(Scene scene, HashSet<Guid> elementIds)
        => scene.Groups
            .SelectMany(group => group.Where(elementIds.Contains), (group, id) => (Id: id, Group: group))
            .ToLookup(member => member.Id, member => member.Group);

    // A locked element's blend at each edge stays: the deciding transition, even the neighbour's, and its time range.
    private static ToolError? FindChangedTransitionAtLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
        => scene.HasTransitions || sandbox.HasTransitions
            ? CaptureLockedTransitionCheck(scene, lockedElements)?.Invoke(sandbox)
            : null;

    // Snapshot the blends before editing so the same check works for sandbox and in-place edits.
    internal static Func<Scene, ToolError?>? CaptureLockedTransitionCheck(Scene scene, Element[] lockedElements)
    {
        if (lockedElements.Length == 0) return null;

        HashSet<Element> participants = ElementTransitions.GetParticipants(scene);
        var before = lockedElements.Select(element =>
        {
            bool participates = participants.Contains(element);
            return (Element: element, Participates: participates,
                Start: CaptureBlend(scene, element, ElementEdge.Start, participates),
                End: CaptureBlend(scene, element, ElementEdge.End, participates));
        }).ToArray();

        return Check;

        ToolError? Check(Scene after)
        {
            HashSet<Element> afterParticipants = ElementTransitions.GetParticipants(after);
            Dictionary<Guid, (int Index, Element Element)> applied = IndexElementsById(after.Children);

            foreach (var snapshot in before)
            {
                Element locked = snapshot.Element;
                if (!applied.TryGetValue(locked.Id.Value, out var match)) continue;
                bool participates = afterParticipants.Contains(match.Element);
                if (!snapshot.Participates && !participates) continue;

                foreach (ElementEdge edge in (ElementEdge[])[ElementEdge.Start, ElementEdge.End])
                {
                    var original = edge == ElementEdge.Start ? snapshot.Start : snapshot.End;
                    var current = CaptureBlend(after, match.Element, edge, participates);
                    if (original.Region == current.Region && JsonNode.DeepEquals(original.Transition, current.Transition))
                    {
                        continue;
                    }

                    return new ToolError(
                        ErrorCode.ValidationRejected,
                        $"Element {DescribeElement(locked)} is locked, so the transition at its {(edge == ElementEdge.Start ? "start" : "end")} and the time it blends over cannot change, also when the element next to it sets them.",
                        ElementTarget(locked),
                        $"Keep the transitions and the timing of the elements next to it as they are, or ask the user to unlock the element in the timeline. {LockHint}");
                }
            }

            return null;
        }
    }

    private static (JsonObject? Transition, TimeRange? Region) CaptureBlend(
        Scene scene, Element element, ElementEdge edge, bool participates)
    {
        TransitionBoundary? boundary = null;
        if (participates)
        {
            boundary = edge == ElementEdge.Start
                ? ElementTransitions.GetBoundaryAtStart(element)
                : ElementTransitions.GetBoundaryAtEnd(element);
        }

        ClipTransition? transition = boundary?.Transition ?? ElementTransitionEdits.GetTransition(element, edge);
        return (transition is null ? null : SerializeTransition(scene, transition), boundary?.Region);
    }

    private static JsonObject SerializeTransition(Scene scene, ClipTransition transition)
        => CoreSerializer.SerializeToJsonObject(transition, DocumentAdapter.CreateOptions(scene));

    // No element comes to overlap a locked element on its layer, as in placement; one that already did may stay.
    private static ToolError? FindElementPlacedOverLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
    {
        if (lockedElements.Length == 0)
        {
            return null;
        }

        Dictionary<Guid, (int Index, Element Element)> current = IndexElementsById(scene.Children);
        SceneElementIndex index = sandbox.ElementIndex;
        using var candidates = new PooledList<Element>();
        foreach (Element locked in lockedElements)
        {
            QueryOverlapCandidates(index, locked, candidates);
            foreach (Element placed in candidates)
            {
                if (placed.Id.Value == locked.Id.Value
                    || !Overlaps(placed, locked)
                    || (current.TryGetValue(placed.Id.Value, out (int Index, Element Element) before) && Overlaps(before.Element, locked)))
                {
                    continue;
                }

                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(placed)} would overlap locked element {DescribeElement(locked)} on layer {locked.ZIndex.Value}.",
                    ElementTarget(placed),
                    $"Place it at another time or on another layer, or ask the user to unlock the locked element in the timeline. {LockHint}");
            }
        }

        return null;
    }

    // Elements on one layer draw in Elements order, so one that overlaps a locked element keeps its side of it.
    private static ToolError? FindRestackedLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
    {
        if (lockedElements.Length == 0)
        {
            return null;
        }

        Dictionary<Guid, (int Index, Element Element)> applied = IndexElementsById(sandbox.Children);
        SceneElementIndex index = scene.ElementIndex;
        using var candidates = new PooledList<Element>();
        foreach (Element locked in lockedElements)
        {
            if (!applied.TryGetValue(locked.Id.Value, out (int Index, Element Element) lockedAfter))
            {
                continue;
            }

            QueryOverlapCandidates(index, locked, candidates);
            foreach (Element other in candidates)
            {
                if (other == locked
                    || !Overlaps(other, locked)
                    || !applied.TryGetValue(other.Id.Value, out (int Index, Element Element) otherAfter)
                    || !Overlaps(otherAfter.Element, locked)
                    || (index.CompareSceneOrder(other, locked) > 0) == (otherAfter.Index > lockedAfter.Index))
                {
                    continue;
                }

                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(other)} overlaps locked element {DescribeElement(locked)} on layer {locked.ZIndex.Value}, so their order in Elements, which decides the one drawn on top, cannot change.",
                    ElementTarget(other),
                    $"Keep both elements in their order in Elements, or ask the user to unlock the locked element in the timeline. {LockHint}");
            }
        }

        return null;
    }

    // The elements that may overlap this one on its layer, in Elements order, without walking the layer for each lock.
    private static void QueryOverlapCandidates(SceneElementIndex index, Element element, PooledList<Element> candidates)
    {
        candidates.Clear();
        index.Query(element.Start.Value, element.Range.End, candidates, element.ZIndex.Value);
        candidates.Span.Sort(index.CompareSceneOrder);
    }

    private static bool Overlaps(Element element, Element other)
        => element.ZIndex.Value == other.ZIndex.Value && element.Range.Intersects(other.Range);

    // The elements by Id with their index in Elements; a repeated Id keeps its first element.
    private static Dictionary<Guid, (int Index, Element Element)> IndexElementsById(IList<Element> elements)
    {
        var indexed = new Dictionary<Guid, (int Index, Element Element)>(elements.Count);
        for (int i = 0; i < elements.Count; i++)
        {
            indexed.TryAdd(elements[i].Id.Value, (i, elements[i]));
        }

        return indexed;
    }

    private static Dictionary<Guid, int> CountIds(IEnumerable<Element> elements)
    {
        var counts = new Dictionary<Guid, int>();
        foreach (Element element in elements)
        {
            counts[element.Id.Value] = counts.GetValueOrDefault(element.Id.Value) + 1;
        }

        return counts;
    }

    internal static ToolError CreateLockedElementError(Scene scene, Element element, string target)
    {
        string identity = DescribeElement(element);
        if (element.IsLocked.Value)
        {
            return new ToolError(
                ErrorCode.ValidationRejected,
                $"Element {identity} is locked, so an agent cannot change, delete or unlock it.",
                target,
                $"Leave this element out of the edit, or ask the user to unlock it in the timeline. {LockHint}");
        }

        if (scene.IsLayerLocked(element.ZIndex.Value))
        {
            return new ToolError(
                ErrorCode.ValidationRejected,
                $"Element {identity} is on locked layer {element.ZIndex.Value}, so an agent cannot change, delete or move it.",
                target,
                $"Leave this element out of the edit, or ask the user to unlock layer {element.ZIndex.Value} in the timeline. {LockHint}");
        }

        if (scene.IsInLockedGroup(element))
        {
            return new ToolError(
                ErrorCode.ValidationRejected,
                $"Element {identity} is in a locked group, so an agent cannot change, delete or move it.",
                target,
                $"Leave this element out of the edit, or ask the user to unlock the group in the timeline. {LockHint}");
        }

        return new ToolError(
            ErrorCode.ValidationRejected,
            $"Element {identity} could not be fully loaded, so it is read-only in the editor until it is repaired.",
            target,
            "Leave this element out of the edit, delete it, or repair it first by removing or replacing what could not be loaded.");
    }

    // Recovery keeps the file of an element that could not be fully loaded until nothing unloadable is left in it,
    // so saving would drop any other edit. The edit may delete the element or leave it repaired.
    private static ToolError? FindUnrepairedProtectedElement(
        IEditingSession session,
        Scene scene,
        Scene sandbox,
        Element[] protectedElements,
        JsonObject currentDocument)
    {
        if (protectedElements.Length == 0)
        {
            return null;
        }

        Dictionary<Guid, JsonObject> current = IndexSerializedItems(currentDocument, "Elements");
        Dictionary<Guid, JsonObject> applied = IndexSerializedItems(session.Documents.Read(sandbox), "Elements");
        foreach (Element element in protectedElements)
        {
            if (!applied.TryGetValue(element.Id.Value, out JsonObject? after)
                || (current.TryGetValue(element.Id.Value, out JsonObject? before) && JsonNode.DeepEquals(before, after)))
            {
                continue;
            }

            // The sandbox is a copy, which keeps no object marked as a blocker by identity, so those are found by Id.
            HashSet<Guid> blockers = SerializedGraphTraversal.Enumerate(element)
                .Where(SceneRecovery.IsRecoveryBlocker)
                .OfType<EngineObject>()
                .Select(blocker => blocker.Id.Value)
                .ToHashSet();
            if (SceneRecovery.IsRecoveryBlocker(element)
                || sandbox.Children.FirstOrDefault(child => child.Id.Value == element.Id.Value) is not { } repaired
                || SceneRecovery.HoldsUnresolvedRecoveryBlocker(repaired)
                || SerializedGraphTraversal.Enumerate(repaired).OfType<EngineObject>().Any(item => blockers.Contains(item.Id.Value)))
            {
                return CreateLockedElementError(scene, element, ElementTarget(element));
            }
        }

        return null;
    }

    // An element locked before the edit is still there and serializes the same, apart from its own
    // IsLocked, which may only turn true. An element that becomes locked in this edit is new protection.
    private static ToolError? FindChangedLockedElement(
        IEditingSession session,
        Scene scene,
        Scene sandbox,
        Element[] lockedElements,
        JsonObject currentDocument)
    {
        if (lockedElements.Length == 0)
        {
            return null;
        }

        Dictionary<Guid, JsonObject> current = IndexSerializedItems(currentDocument, "Elements");
        Dictionary<Guid, JsonObject> applied = IndexSerializedItems(session.Documents.Read(sandbox), "Elements");
        foreach (Element locked in lockedElements)
        {
            if (!current.TryGetValue(locked.Id.Value, out JsonObject? before)
                || !applied.TryGetValue(locked.Id.Value, out JsonObject? after)
                || (locked.IsLocked.Value && !IsTrue(after[nameof(Element.IsLocked)]))
                || !JsonNode.DeepEquals(WithoutLock(before), WithoutLock(after)))
            {
                return CreateLockedElementError(scene, locked, ElementTarget(locked));
            }
        }

        return null;
    }

    // A locked layer keeps its row and its lock. Its Name, Color and mute and solo flags stay editable,
    // as in the timeline.
    private static ToolError? FindUnlockedLayer(Scene scene, Scene sandbox, TimelineLayer[] lockedLayers)
    {
        foreach (TimelineLayer locked in lockedLayers)
        {
            // As with duplicate element Ids, only a corrupted project repeats a layer Id, and then one copy
            // could vouch for another that the edit removed. Refuse until the project is repaired.
            if (scene.Layers.Count(layer => layer.Id.Value == locked.Id.Value) > 1
                || sandbox.Layers.Count(layer => layer.Id.Value == locked.Id.Value) > 1)
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Layer {locked.ZIndex.Value} is locked and shares its Id with another layer, so its lock cannot be checked.",
                    $"$/Layers[Id={locked.Id.Value}]",
                    "The project has duplicate layer Ids that must be repaired before an agent can edit this scene.");
            }

            if (!sandbox.Layers.Any(layer => layer.Id.Value == locked.Id.Value && layer.IsLocked.Value && layer.ZIndex.Value == locked.ZIndex.Value))
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Layer {locked.ZIndex.Value} is locked, so an agent cannot unlock, move or remove it.",
                    $"$/Layers[Id={locked.Id.Value}]",
                    $"Keep the layer's IsLocked, ZIndex and its entry in Layers unchanged; only the user can unlock it in the timeline. {LockHint}");
            }
        }

        return null;
    }

    // Only an element that was already on a locked layer may sit there after the edit, and the check
    // above keeps it unchanged. A new element, or one moved onto the layer, is refused.
    private static ToolError? FindElementPlacedOnLockedLayer(Scene scene, Scene sandbox)
    {
        if (!scene.Layers.Any(layer => layer.IsLocked.Value))
        {
            return null;
        }

        var currentZIndices = new Dictionary<Guid, int>();
        foreach (Element element in scene.Children)
        {
            currentZIndices.TryAdd(element.Id.Value, element.ZIndex.Value);
        }

        foreach (Element placed in sandbox.Children)
        {
            if (scene.IsLayerLocked(placed.ZIndex.Value)
                && (!currentZIndices.TryGetValue(placed.Id.Value, out int zIndex) || zIndex != placed.ZIndex.Value))
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Layer {placed.ZIndex.Value} is locked, so element {DescribeElement(placed)} cannot be placed on it.",
                    ElementTarget(placed),
                    $"Use an unlocked layer (ZIndex), or ask the user to unlock layer {placed.ZIndex.Value} in the timeline. {LockHint}");
            }
        }

        return null;
    }

    // The groups are asked as they were before the edit: what they held cannot change, and an edit may still lock a group
    // together with what it holds.
    private static ToolError? FindElementPlacedInLockedGroup(Scene scene, Scene sandbox)
    {
        if (!scene.GroupElements.Any(group => group.Element.IsLocked.Value))
        {
            return null;
        }

        Dictionary<Guid, (int Index, Element Element)> current = IndexElementsById(scene.Children);
        foreach (Element placed in sandbox.Children)
        {
            if (scene.IsInLockedGroup(placed)
                && !(current.TryGetValue(placed.Id.Value, out (int Index, Element Element) before) && scene.IsInLockedGroup(before.Element)))
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(placed)} would be placed in a locked group on layer {placed.ZIndex.Value}.",
                    ElementTarget(placed),
                    $"Place it at another time or on a layer outside the group, or ask the user to unlock the group in the timeline. {LockHint}");
            }
        }

        return null;
    }

    // The members of owner's listName array by Id; a repeated Id keeps its first member.
    private static Dictionary<Guid, JsonObject> IndexSerializedItems(JsonObject owner, string listName)
    {
        var items = new Dictionary<Guid, JsonObject>();
        if (owner[listName] is JsonArray array)
        {
            foreach (JsonObject item in array.OfType<JsonObject>())
            {
                if (CollectionReconciler.TryGetId(item, out Guid id))
                {
                    items.TryAdd(id, item);
                }
            }
        }

        return items;
    }

    private static JsonObject WithoutLock(JsonObject element)
    {
        var copy = (JsonObject)element.DeepClone();
        copy.Remove(nameof(Element.IsLocked));
        return copy;
    }

    private static string ElementTarget(Element element) => $"$/Elements[Id={element.Id.Value}]";

    private static bool IsTrue(JsonNode? node)
    {
        return node is JsonValue value && value.GetValueKind() == JsonValueKind.True;
    }

    private static string DescribeElement(Element element)
    {
        return string.IsNullOrWhiteSpace(element.Name.Value)
            ? element.Id.Value.ToString()
            : $"'{element.Name.Value}' ({element.Id.Value})";
    }
}
