using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Reconciliation;

public sealed partial class Reconciler
{
    // CompareArray records an insert without descending into it, so validate the inserted subtree
    // against the sandbox, where it exists and is findable by Id.
    private void ValidateInsertedSubtrees(
        ObjectLookup sandbox,
        List<ChangeSetEntry> changes,
        List<ValidationOutcome> validation
    )
    {
        foreach (ChangeSetEntry change in changes)
        {
            if (change.Operation == ChangeOperations.InsertChild && change.NewValue is JsonObject inserted)
            {
                ValidateInsertedNode(sandbox, inserted, validation);
            }
        }
    }

    private void ValidateInsertedNode(ObjectLookup sandbox, JsonObject node, List<ValidationOutcome> validation)
    {
        // Start/Length have no property validator (see ValidateChangedElementTimelines).
        if (CollectionReconciler.TryGetId(node, out Guid nodeId) && sandbox.Find(nodeId) is Element element)
        {
            ValidateElementTimeline(element, validation);
        }

        foreach (KeyValuePair<string, JsonNode?> pair in node)
        {
            if (ShouldSkip(pair.Key))
            {
                continue;
            }

            switch (pair.Value)
            {
                case JsonObject childObject:
                    ValidateInsertedNode(sandbox, childObject, validation);
                    break;
                case JsonArray childArray:
                    foreach (JsonObject childItem in childArray.OfType<JsonObject>())
                    {
                        ValidateInsertedNode(sandbox, childItem, validation);
                    }

                    break;
                default:
                    AddValidation(sandbox, node, pair.Key, pair.Value, validation);
                    break;
            }
        }
    }

    // Element.Start/Length carry no property validator, so a patch that edits an existing element's
    // timing (not just an insert) can persist a negative Start or non-positive Length that the
    // add/move tools reject. Validate every element whose timing changed against the applied sandbox.
    private static void ValidateChangedElementTimelines(
        ObjectLookup sandbox,
        List<ChangeSetEntry> changes,
        List<ValidationOutcome> validation
    )
    {
        var seen = new HashSet<Guid>();
        foreach (ChangeSetEntry change in changes)
        {
            if (
                change.Operation == ChangeOperations.SetProperty
                && change.TargetId is { } id
                && (
                    change.Path.EndsWith("/Start", StringComparison.Ordinal)
                    || change.Path.EndsWith("/Length", StringComparison.Ordinal)
                )
                && Guid.TryParse(id, out Guid guid)
                && seen.Add(guid)
                && sandbox.Find(guid) is Element element
            )
            {
                ValidateElementTimeline(element, validation);
            }
        }
    }

    private static void ValidateElementTimeline(Element element, List<ValidationOutcome> validation)
    {
        string identity = DescribeElement(element);
        if (element.Start.Value < MediaTime.Zero)
        {
            validation.Add(
                ValidationOutcome.Rejected(
                    element.Start.Value.ToTimeSpan().ToString("c"),
                    $"Element {identity} Start '{element.Start.Value.ToTimeSpan():c}' must be non-negative.",
                    options: null,
                    $"Set a non-negative Start on element {element.Id.Value}."
                )
            );
        }

        if (element.Length.Value <= MediaTime.Zero)
        {
            validation.Add(
                ValidationOutcome.Rejected(
                    element.Length.Value.ToTimeSpan().ToString("c"),
                    $"Element {identity} Length '{element.Length.Value.ToTimeSpan():c}' must be positive.",
                    options: null,
                    $"Set a positive Length on element {element.Id.Value}."
                )
            );
        }
    }

    // An object in an element takes its range and layer from the element, so an edit that sets others on the object would
    // do nothing. It is refused instead of reported as applied. Setting the element's own, or leaving them out, is fine.
    private static void ValidateChangedObjectTimelines(
        ObjectLookup sandbox,
        List<ChangeSetEntry> changes,
        List<ValidationOutcome> validation
    )
    {
        foreach (ChangeSetEntry change in changes)
        {
            string member = change.Path[(change.Path.LastIndexOf('/') + 1)..];
            if (
                member
                    is not (nameof(EngineObject.Start) or nameof(EngineObject.Duration) or nameof(EngineObject.ZIndex))
                || change is not { Operation: ChangeOperations.SetProperty, NewValue: { } requested }
                || !Guid.TryParse(change.TargetId, out Guid id)
                || sandbox.Find(id) is not EngineObject { HierarchicalParent: Element element } obj
                // A type can save a property of its own by that name, as ClipTransition does its Duration.
                || obj.Properties.Any(property => property.Name == member && CoreObject.IsAutoSerialized(property))
            )
            {
                continue;
            }

            bool applied = member switch
            {
                nameof(EngineObject.Start) => IsSameTime(requested, obj.Start),
                nameof(EngineObject.Duration) => IsSameTime(requested, obj.Duration),
                _ => JsonEquals(requested, obj.ZIndex.Value),
            };
            if (applied)
            {
                continue;
            }

            string elementMember = member == nameof(EngineObject.Duration) ? nameof(Element.Length) : member;
            validation.Add(
                ValidationOutcome.Rejected(
                    requested,
                    $"Object '{id}' takes its {member} from element {DescribeElement(element)}, so it cannot be set to '{requested}'.",
                    options: null,
                    $"Set {elementMember} on element {element.Id.Value}, which all its objects follow, and leave {member} out of the object. Put an object that needs its own {member} in a separate element."
                )
            );
        }
    }

    // Document times are whole ticks and snap to frames, so the same time can be some ticks off once it is applied.
    private static bool IsSameTime(JsonNode requested, MediaTime applied) =>
        Math.Abs(requested.Deserialize<MediaTime>(JsonHelper.SerializerOptions).ToSeconds() - applied.ToSeconds())
        < 1e-6;

    // A full desired document or merge patch can set Scene Width/Height/Duration to a non-positive
    // value that create_project/add_scene reject on their own inputs but no per-property validator
    // covers here, so an impossible canvas size or zero-length scene would reach render/export.
    private static void ValidateSceneInvariants(CoreObject sandboxRoot, List<ValidationOutcome> validation)
    {
        if (sandboxRoot is not Scene scene)
        {
            return;
        }

        if (scene.FrameSize.Value.Width <= 0 || scene.FrameSize.Value.Height <= 0)
        {
            validation.Add(
                ValidationOutcome.Rejected(
                    $"{scene.FrameSize.Value.Width}x{scene.FrameSize.Value.Height}",
                    $"Scene frame size '{scene.FrameSize.Value.Width}x{scene.FrameSize.Value.Height}' must be positive.",
                    options: null,
                    "Set Width and Height to positive pixel values before applying."
                )
            );
        }

        if (scene.Duration.Value <= MediaTime.Zero)
        {
            validation.Add(
                ValidationOutcome.Rejected(
                    scene.Duration.Value.ToTimeSpan().ToString("c"),
                    $"Scene duration '{scene.Duration.Value.ToTimeSpan():c}' must be positive.",
                    options: null,
                    "Set a positive Duration before applying."
                )
            );
        }
    }

    private static void ValidateMarkers(
        CoreObject liveRoot,
        CoreObject sandboxRoot,
        JsonObject currentDocument,
        JsonObject desiredDocument,
        List<ValidationOutcome> validation
    )
    {
        if (sandboxRoot is not Scene sandboxScene)
        {
            return;
        }

        Scene? liveScene = liveRoot as Scene;
        Dictionary<Guid, JsonObject> currentSceneMarkers = IndexSerializedItems(currentDocument, nameof(Scene.Markers));
        Dictionary<Guid, JsonObject> desiredSceneMarkers = IndexSerializedItems(desiredDocument, nameof(Scene.Markers));
        Beutl.Media.PixelSize frameSize = sandboxScene.FrameSize.Value;
        foreach (SceneMarker marker in sandboxScene.Markers)
        {
            if (marker.Position.Value is { } pos)
            {
                if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y))
                {
                    validation.Add(
                        ValidationOutcome.Rejected(
                            $"{pos.X}, {pos.Y}",
                            $"Scene marker '{marker.Id.Value}' Position must use finite coordinates.",
                            options: null,
                            "Pass finite scene pixel coordinates for Position, or omit/null it for a timeline-only marker."
                        )
                    );
                }
                else if (
                    (pos.X < 0 || pos.Y < 0 || pos.X > frameSize.Width || pos.Y > frameSize.Height)
                    && !HadSamePosition(liveScene, currentSceneMarkers, desiredSceneMarkers, marker)
                )
                {
                    validation.Add(
                        ValidationOutcome.Rejected(
                            FormattableString.Invariant($"{pos.X:0.##}, {pos.Y:0.##}"),
                            FormattableString.Invariant(
                                $"Scene marker '{marker.Id.Value}' Position ({pos.X:0.##}, {pos.Y:0.##}) is outside the scene frame (0..{frameSize.Width}, 0..{frameSize.Height})."
                            ),
                            options: null,
                            FormattableString.Invariant(
                                $"Use scene pixel coordinates within [0, {frameSize.Width}] x [0, {frameSize.Height}], or null to unpin."
                            )
                        )
                    );
                }
            }
        }

        Dictionary<Guid, (int Index, Element Element)>? liveElements = liveScene is null
            ? null
            : IndexElementsById(liveScene.Children);
        Dictionary<Guid, JsonObject> currentElements = IndexSerializedItems(currentDocument, "Elements");
        Dictionary<Guid, JsonObject> desiredElements = IndexSerializedItems(desiredDocument, "Elements");

        foreach (Element element in sandboxScene.Children)
        {
            if (element.Markers.Count == 0)
            {
                continue;
            }

            Element? liveElement =
                liveElements is not null && liveElements.TryGetValue(element.Id.Value, out var indexed)
                    ? indexed.Element
                    : null;
            Dictionary<Guid, JsonObject> currentMarkers = currentElements.TryGetValue(
                element.Id.Value,
                out JsonObject? currentElementJson
            )
                ? IndexSerializedItems(currentElementJson, nameof(Element.Markers))
                : [];
            Dictionary<Guid, JsonObject> desiredMarkers = desiredElements.TryGetValue(
                element.Id.Value,
                out JsonObject? desiredElementJson
            )
                ? IndexSerializedItems(desiredElementJson, nameof(Element.Markers))
                : [];

            foreach (ElementMarker marker in element.Markers)
            {
                if (
                    marker.Time.Value > element.Length.Value
                    && !HadSameTime(liveElement, currentMarkers, desiredMarkers, marker)
                )
                {
                    validation.Add(
                        ValidationOutcome.Rejected(
                            marker.Time.Value.ToTimeSpan().ToString("c"),
                            FormattableString.Invariant(
                                $"Element marker '{marker.Id.Value}' Time ({marker.Time.Value.ToSeconds():0.###}s) exceeds element '{element.Id.Value}' length ({element.Length.Value.ToSeconds():0.###}s)."
                            ),
                            options: null,
                            FormattableString.Invariant(
                                $"Set Time within [0, {element.Length.Value.ToSeconds():0.###}] seconds (relative to Element.Start)."
                            )
                        )
                    );
                }

                bool hasObjectId = marker.ObjectId.Value.HasValue;
                bool hasPropertyName = !string.IsNullOrEmpty(marker.PropertyName.Value);
                if (hasObjectId != hasPropertyName)
                {
                    if (HadSameTarget(liveElement, marker))
                    {
                        continue;
                    }

                    validation.Add(
                        ValidationOutcome.Rejected(
                            marker.Id.Value.ToString(),
                            $"Element marker '{marker.Id.Value}' on element '{element.Id.Value}' must set both ObjectId and PropertyName, or neither.",
                            options: null,
                            "Set both ObjectId and PropertyName to attach the marker to a property, or set both to null for an element marker."
                        )
                    );
                    continue;
                }

                if (marker.TargetsProperty && marker.FindTarget(element) is null && !HadSameTarget(liveElement, marker))
                {
                    validation.Add(
                        ValidationOutcome.Rejected(
                            $"{marker.ObjectId.Value}:{marker.PropertyName.Value}",
                            $"Element marker '{marker.Id.Value}' targets property '{marker.PropertyName.Value}' on object '{marker.ObjectId.Value}', which was not found in element '{element.Id.Value}'.",
                            options: null,
                            "Pass an ObjectId belonging to an object inside the same Element and an existing PascalCase PropertyName, or clear both for an element marker."
                        )
                    );
                }
            }
        }
    }

    private static bool HasUnchangedDocumentProperty(
        Dictionary<Guid, JsonObject> currentMarkers,
        Dictionary<Guid, JsonObject> desiredMarkers,
        Guid markerId,
        string propertyName
    )
    {
        if (
            !currentMarkers.TryGetValue(markerId, out JsonObject? currentMarker)
            || !desiredMarkers.TryGetValue(markerId, out JsonObject? desiredMarker)
        )
        {
            return false;
        }

        currentMarker.TryGetPropertyValue(propertyName, out JsonNode? currentNode);
        desiredMarker.TryGetPropertyValue(propertyName, out JsonNode? desiredNode);
        return JsonEquals(currentNode, desiredNode);
    }

    private static bool HadSamePosition(
        Scene? liveScene,
        Dictionary<Guid, JsonObject> currentMarkers,
        Dictionary<Guid, JsonObject> desiredMarkers,
        SceneMarker marker
    )
    {
        if (HasUnchangedDocumentProperty(currentMarkers, desiredMarkers, marker.Id.Value, nameof(SceneMarker.Position)))
        {
            return true;
        }

        if (liveScene is null)
        {
            return false;
        }

        SceneMarker? existing = liveScene.Markers.FirstOrDefault(item => item.Id.Value == marker.Id.Value);
        return existing is not null && existing.Position.Value == marker.Position.Value;
    }

    private static bool HadSameTime(
        Element? liveElement,
        Dictionary<Guid, JsonObject> currentMarkers,
        Dictionary<Guid, JsonObject> desiredMarkers,
        ElementMarker marker
    )
    {
        // Compare document form first: a marker written from an earlier frame rate can lose sub-tick precision
        // when the sandbox reads it back under a different frame grid, even though the edit left Time unchanged.
        if (HasUnchangedDocumentProperty(currentMarkers, desiredMarkers, marker.Id.Value, nameof(Marker.Time)))
        {
            return true;
        }

        if (liveElement is null)
        {
            return false;
        }

        ElementMarker? existing = liveElement.Markers.FirstOrDefault(item => item.Id.Value == marker.Id.Value);
        return existing is not null && existing.Time.Value == marker.Time.Value;
    }

    private static bool HadSameTarget(Element? liveElement, ElementMarker marker)
    {
        if (liveElement is null)
        {
            return false;
        }

        ElementMarker? existing = liveElement.Markers.FirstOrDefault(item => item.Id.Value == marker.Id.Value);
        return existing is not null
            && existing.ObjectId.Value == marker.ObjectId.Value
            && string.Equals(existing.PropertyName.Value, marker.PropertyName.Value, StringComparison.Ordinal);
    }

    private void CompareObject(
        ObjectLookup objects,
        Lazy<Dictionary<Guid, JsonObject>> appliedObjects,
        JsonObject current,
        JsonObject desired,
        string path,
        List<ChangeSetEntry> changes,
        List<ValidationOutcome> validation
    )
    {
        string? targetId = desired.TryGetPropertyValue(nameof(CoreObject.Id), out JsonNode? idNode)
            ? idNode?.GetValue<string>()
            : null;

        foreach (KeyValuePair<string, JsonNode?> pair in desired)
        {
            if (ShouldSkip(pair.Key))
            {
                continue;
            }

            current.TryGetPropertyValue(pair.Key, out JsonNode? currentNode);
            string childPath = $"{path}/{pair.Key}";

            if (currentNode is JsonObject currentObject && pair.Value is JsonObject desiredObject)
            {
                CompareObject(objects, appliedObjects, currentObject, desiredObject, childPath, changes, validation);
            }
            else if (currentNode is JsonArray currentArray && pair.Value is JsonArray desiredArray)
            {
                CompareArray(objects, appliedObjects, currentArray, desiredArray, childPath, changes, validation);
            }
            else if (
                currentNode is null
                && pair.Value is JsonArray addedArray
                && CollectionReconciler.IsIdentityArray(addedArray)
            )
            {
                CompareArray(objects, appliedObjects, [], addedArray, childPath, changes, validation);
            }
            else if (!JsonEquals(currentNode, pair.Value))
            {
                changes.Add(
                    new ChangeSetEntry(
                        ChangeOperations.SetProperty,
                        childPath,
                        targetId,
                        currentNode?.DeepClone(),
                        pair.Value?.DeepClone()
                    )
                );
                AddValidation(objects, desired, pair.Key, pair.Value, validation);
            }
        }

        foreach (KeyValuePair<string, JsonNode?> pair in current)
        {
            if (!ShouldSkip(pair.Key) && !desired.ContainsKey(pair.Key))
            {
                // Some missing members clear (lists and nullable targets), while others keep their value.
                // Consult the result of applying the document only when it actually omits a member.
                if (
                    Guid.TryParse(targetId, out Guid id)
                    && appliedObjects.Value.TryGetValue(id, out JsonObject? applied)
                    && applied.TryGetPropertyValue(pair.Key, out JsonNode? kept)
                    && JsonEquals(pair.Value, kept)
                )
                {
                    continue;
                }

                if (pair.Value is JsonArray removedArray && CollectionReconciler.IsIdentityArray(removedArray))
                {
                    CompareArray(objects, appliedObjects, removedArray, [], $"{path}/{pair.Key}", changes, validation);
                }
                else
                {
                    changes.Add(
                        new ChangeSetEntry(
                            ChangeOperations.SetProperty,
                            $"{path}/{pair.Key}",
                            targetId,
                            pair.Value?.DeepClone(),
                            null
                        )
                    );
                }
            }
        }
    }

    private void CompareArray(
        ObjectLookup objects,
        Lazy<Dictionary<Guid, JsonObject>> appliedObjects,
        JsonArray current,
        JsonArray desired,
        string path,
        List<ChangeSetEntry> changes,
        List<ValidationOutcome> validation
    )
    {
        if (!CollectionReconciler.IsIdentityArray(current) && !CollectionReconciler.IsIdentityArray(desired))
        {
            if (!JsonEquals(current, desired))
            {
                changes.Add(
                    new ChangeSetEntry(
                        ChangeOperations.SetProperty,
                        path,
                        null,
                        current.DeepClone(),
                        desired.DeepClone()
                    )
                );
            }

            return;
        }

        Dictionary<Guid, (int Index, JsonObject Node)> currentById = IndexById(current);
        Dictionary<Guid, (int Index, JsonObject Node)> desiredById = IndexById(desired);

        // Absolute indices shift on insertion or removal. Only compare the relative order of
        // surviving siblings, recording the fewest moves as those outside the longest unchanged order.
        Guid[] survivors = [.. desiredById.Keys.Where(currentById.ContainsKey)];
        HashSet<Guid> inOrder = LongestOrderedSurvivors(survivors, [.. survivors.Select(id => currentById[id].Index)]);
        foreach (KeyValuePair<Guid, (int Index, JsonObject Node)> desiredItem in desiredById)
        {
            if (!currentById.TryGetValue(desiredItem.Key, out (int Index, JsonObject Node) currentItem))
            {
                changes.Add(
                    new ChangeSetEntry(
                        ChangeOperations.InsertChild,
                        path,
                        desiredItem.Key.ToString(),
                        null,
                        desiredItem.Value.Node.DeepClone(),
                        desiredItem.Value.Index
                    )
                );
                continue;
            }

            if (!inOrder.Contains(desiredItem.Key))
            {
                changes.Add(
                    new ChangeSetEntry(
                        ChangeOperations.MoveChild,
                        path,
                        desiredItem.Key.ToString(),
                        null,
                        null,
                        desiredItem.Value.Index
                    )
                );
            }

            CompareObject(
                objects,
                appliedObjects,
                currentItem.Node,
                desiredItem.Value.Node,
                $"{path}[Id={desiredItem.Key}]",
                changes,
                validation
            );
        }

        foreach (KeyValuePair<Guid, (int Index, JsonObject Node)> currentItem in currentById)
        {
            if (!desiredById.ContainsKey(currentItem.Key))
            {
                changes.Add(
                    new ChangeSetEntry(
                        ChangeOperations.RemoveChild,
                        path,
                        currentItem.Key.ToString(),
                        currentItem.Value.Node.DeepClone(),
                        null,
                        currentItem.Value.Index
                    )
                );
            }
        }
    }

    // The longest subsequence of ids whose current indices already increase, found by patience
    // sorting. A survivor outside it has to move relative to the survivors inside it.
    private static HashSet<Guid> LongestOrderedSurvivors(Guid[] ids, int[] positions)
    {
        int[] tails = new int[ids.Length];
        int[] previous = new int[ids.Length];
        int length = 0;
        for (int index = 0; index < ids.Length; index++)
        {
            int low = 0;
            int high = length;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (positions[tails[mid]] < positions[index])
                    low = mid + 1;
                else
                    high = mid;
            }

            previous[index] = low > 0 ? tails[low - 1] : -1;
            tails[low] = index;
            if (low == length)
                length++;
        }

        var result = new HashSet<Guid>(length);
        for (int index = length > 0 ? tails[length - 1] : -1; index >= 0; index = previous[index])
        {
            result.Add(ids[index]);
        }

        return result;
    }

    private static Dictionary<Guid, (int Index, JsonObject Node)> IndexById(JsonArray array)
    {
        var result = new Dictionary<Guid, (int Index, JsonObject Node)>();
        for (int i = 0; i < array.Count; i++)
        {
            if (array[i] is JsonObject obj && CollectionReconciler.TryGetId(obj, out Guid id))
            {
                result[id] = (i, obj);
            }
        }

        return result;
    }

    private void AddValidation(
        ObjectLookup objects,
        JsonObject desiredOwner,
        string propertyName,
        JsonNode? valueNode,
        List<ValidationOutcome> validation
    )
    {
        if (!CollectionReconciler.TryGetId(desiredOwner, out Guid ownerId))
        {
            return;
        }

        if (objects.Find(ownerId) is not CoreObject target)
        {
            return;
        }

        try
        {
            if (target is KeyFrame && propertyName == nameof(KeyFrame.Easing))
            {
                string? easingError = DeclarativeDocumentApplier.ValidateEasingNode(valueNode);
                validation.Add(
                    easingError is null
                        ? ValidationOutcome.Ok(valueNode, options: null)
                        : ValidationOutcome.Rejected(null, $"{propertyName}: {easingError}", options: null)
                );
                return;
            }

            CoreSerializerOptions options = DeclarativeDocumentApplier.CreateOptions(
                DeclarativeDocumentApplier.ResolveBaseUri(target) ?? objects.Root.Uri
            );

            // A member the type writes itself, such as a node's Position, is not in the property's own form.
            if (
                target.Properties.FirstOrDefault(p => p.Name == propertyName) is { } engineProperty
                && CoreObject.IsAutoSerialized(engineProperty)
            )
            {
                object? value = valueNode is null
                    ? null
                    : EnumJsonValueNormalizer.Deserialize(valueNode, engineProperty.ValueType, options);
                validation.Add(ValidationEvaluator.Evaluate(fonts, engineProperty, value, options));
            }
        }
        catch (Exception ex)
        {
            Type? targetType = ResolvePropertyType(target, propertyName);
            validation.Add(
                ValidationOutcome.Rejected(
                    null,
                    $"{propertyName}: {ex.Message}",
                    options: null,
                    targetType is null ? null : ValidationEvaluator.CreateValueHint(targetType)
                )
            );
        }
    }

    private static Type? ResolvePropertyType(CoreObject target, string propertyName) =>
        target.Properties.FirstOrDefault(p => p.Name == propertyName)?.ValueType;

    private static bool ShouldSkip(string propertyName)
    {
        return propertyName is SchemaVersion.PropertyName or "$type" or nameof(CoreObject.Id) or "Uri";
    }

    private static bool JsonEquals(JsonNode? left, JsonNode? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return left.ToJsonString() == right.ToJsonString();
    }
}
