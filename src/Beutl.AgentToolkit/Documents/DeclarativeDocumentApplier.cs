using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.JsonConverters;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Documents;

internal sealed partial class DeclarativeDocumentApplier(FontManager fonts)
{
    // Fallback base for objects not attached to the hierarchy yet (newly created identity-list members),
    // whose own ancestry cannot supply the Uri their relative file sources were written against.
    private Uri? _documentBaseUri;
    private Dictionary<Element, MediaTime>? _originalFollowerStarts;

    // Set when the document was read from the scene's files: an element new to the open copy then keeps the file it was
    // read from, as a file beside it would make the scene load the element twice once saved.
    internal bool KeepsIncomingElementFiles { get; init; }

    public void Apply(CoreObject root, JsonObject document)
    {
        _documentBaseUri = ResolveBaseUri(root);
        // Compared with the document as DocumentAdapter.Read wrote it; its times read on the scene's frame grid.
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
        using (ResolveFrameRate(root, document) is { } rate ? MediaTimeJsonConverter.ReadOnFrameGrid(rate) : null)
        {
            _originalFollowerStarts = (root as Scene)?.CaptureFollowerStarts();
            try
            {
                ApplyCoreObject(root, document);
            }
            finally
            {
                _originalFollowerStarts = null;
            }
        }
    }

    private static Rational? ResolveFrameRate(CoreObject root, JsonObject document)
    {
        if (
            root is Scene
            && document.TryGetPropertyValue(nameof(Scene.FrameRate), out JsonNode? rateNode)
            && rateNode is not null
        )
        {
            try
            {
                Rational desiredRate = rateNode.Deserialize<Rational>(JsonHelper.SerializerOptions);
                return IFrameRateSource.Normalize(desiredRate);
            }
            catch (JsonException) { }
        }

        return (root as IHierarchical)?.FindHierarchicalParent<Scene>(includeSelf: true) is { } scene
            ? scene.GetFrameRate()
            : null;
    }

    private static bool IsUnchangedDocumentTime(JsonNode? desiredNode, MediaTime current)
    {
        if (desiredNode is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }

        JsonNode? currentNode = JsonSerializer.SerializeToNode(current, JsonHelper.SerializerOptions);
        return JsonNode.DeepEquals(currentNode, desiredNode);
    }

    private static void StripUnchangedMediaTimeProperties(CoreObject target, JsonObject payload)
    {
        foreach (IProperty property in target.Properties)
        {
            if (
                property.Value is MediaTime current
                && payload.TryGetPropertyValue(property.Name, out JsonNode? desiredNode)
                && IsUnchangedDocumentTime(desiredNode, current)
            )
            {
                payload.Remove(property.Name);
            }
        }
    }

    // isNew is true for an object created for the document: a member the document leaves out keeps what the
    // constructor assigned, where an existing object clears it.
    private void ApplyCoreObject(CoreObject target, JsonObject desired, bool isNew = false)
    {
        if (target is IFallback fallback)
        {
            ApplyFallback(fallback, desired);
            return;
        }

        switch (target)
        {
            case Scene scene:
                ApplyScene(scene, desired);
                break;
            case Element element:
                ApplyElement(element, desired, isNew);
                break;
            case EngineObject engineObject:
                ApplyEngineObject(engineObject, desired, isNew);
                break;
            case IKeyFrameAnimation animation:
                ApplyKeyFrameAnimation(animation, desired);
                break;
            case IComponentAnimation:
                ApplyComponentAnimation(target, desired);
                break;
            case IKeyFrame keyFrame:
                ApplyKeyFrame(keyFrame, desired);
                break;
            case Marker marker:
                ApplyMarker(marker, desired, isNew);
                break;
            case SceneInput input:
                ApplySceneInput(input, desired, isNew);
                break;
            default:
                JsonObject payload = (JsonObject)desired.DeepClone();
                if (!isNew)
                {
                    StripUnchangedMediaTimeProperties(target, payload);
                    if (target is Connection)
                    {
                        JsonObject current = SerializeCurrent(target);
                        foreach (string key in new[] { nameof(Connection.Input), nameof(Connection.Output) })
                        {
                            if (JsonNode.DeepEquals(current[key], payload[key]))
                                payload.Remove(key);
                        }
                    }
                }

                NormalizeRegisteredPropertyValues(target, payload);
                CoreSerializer.PopulateFromJsonObject(target, target.GetType(), payload, CreateOptions(target));
                break;
        }
    }

    // A fallback stands in for an object whose type could not be loaded and saves the JSON it was read from,
    // which is what the document shows for it, with the Uri of its own file when it has one. There is nothing
    // Beutl knows in it to apply, and populating it would replace that JSON with the payload, so an agent can
    // leave it as it is or remove it, but not edit it.
    private void ApplyFallback(IFallback fallback, JsonObject desired)
    {
        if (
            JsonNode.DeepEquals(WithoutMetadata(desired), WithoutMetadata(fallback.Json))
            && StaysInItsFile(fallback, desired)
        )
        {
            return;
        }

        // The type name comes from the file, so the message leaves it out.
        string target = fallback is CoreObject { Id.Value: var id } ? id.ToString() : string.Empty;
        throw new ReconcileException(
            new ToolError(
                ErrorCode.ValidationRejected,
                $"Object '{target}' is of a type that could not be loaded, so it is kept as it was read and cannot be edited.",
                target,
                "Leave the object unchanged in the document, or remove it."
            )
        );
    }

    // Whether the Uri the document gives a fallback, if any, still resolves to the file the fallback was read
    // from. Like any object, a fallback that the document gives no Uri keeps its file.
    private bool StaysInItsFile(IFallback fallback, JsonObject desired)
    {
        if (!desired.TryGetPropertyValue("Uri", out JsonNode? node))
        {
            return true;
        }

        if (
            fallback is not CoreObject { Uri: { } own }
            || node is not JsonValue value
            || !value.TryGetValue(out string? reference)
        )
        {
            return false;
        }

        // The document writes the Uri relative to the base of the object around the fallback.
        CoreObject? owner = (fallback as IHierarchical)?.HierarchicalParent as CoreObject;
        Uri? baseUri = ResolveBaseUri(owner) ?? _documentBaseUri;
        try
        {
            return UriHelper.ResolvePersistedReference(reference, baseUri) == own;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The node without what a document adds to an object's JSON: the list directives ($index, $after, $before
    // and $delete) an entry may carry, and the Uri of an object stored in a file of its own.
    private static JsonObject? WithoutMetadata(JsonObject? node)
    {
        if (
            node is null
            || !node.Any(static pair => pair.Key is "$index" or "$after" or "$before" or "$delete" or "Uri")
        )
        {
            return node;
        }

        var copy = (JsonObject)node.DeepClone();
        copy.Remove("$index");
        copy.Remove("$after");
        copy.Remove("$before");
        copy.Remove("$delete");
        copy.Remove("Uri");
        return copy;
    }

    private void ApplyScene(Scene scene, JsonObject desired)
    {
        // A present-but-null Markers member is a malformed document (RequireArrayMember rejects it,
        // like Elements); only actual omission clears the list. Validate before the first mutation:
        // ApplyScene applies in steps, so a late throw would leave the earlier steps applied on a
        // direct Documents.Write (the reconciler's sandbox covers apply_edit, not direct writes).
        JsonArray? markersArray = null;
        if (desired.TryGetPropertyValue(nameof(Scene.Markers), out JsonNode? markersNode))
        {
            markersArray = RequireArrayMember(markersNode, nameof(Scene.Markers));
            for (int index = 0; index < markersArray.Count; index++)
            {
                if (markersArray[index] is not JsonObject)
                {
                    string entryPath = CreateIdentityListItemPath(nameof(Scene.Markers), index);
                    throw new ReconcileException(
                        new ToolError(
                            ErrorCode.ValidationRejected,
                            $"List entry at '{entryPath}' is not an object.",
                            entryPath,
                            "Each Markers member must be a JSON object; remove null/primitive entries."
                        )
                    );
                }
            }
        }

        JsonArray? inputsArray = null;
        if (desired.TryGetPropertyValue(nameof(Scene.Inputs), out JsonNode? inputsNode))
        {
            inputsArray = RequireArrayMember(inputsNode, nameof(Scene.Inputs));
            for (int index = 0; index < inputsArray.Count; index++)
            {
                if (inputsArray[index] is not JsonObject inputJson)
                {
                    string entryPath = CreateIdentityListItemPath(nameof(Scene.Inputs), index);
                    throw new ReconcileException(
                        new ToolError(
                            ErrorCode.ValidationRejected,
                            $"List entry at '{entryPath}' is not an object.",
                            entryPath,
                            "Each Inputs member must be a JSON object; remove null/primitive entries."
                        )
                    );
                }

                // A text would name a file to read the holder from and to save it to.
                if (inputJson[nameof(SceneInput.Holder)] is not (null or JsonObject))
                {
                    string holderPath =
                        $"{CreateIdentityListItemPath(nameof(Scene.Inputs), index)}/{nameof(SceneInput.Holder)}";
                    throw new ReconcileException(
                        new ToolError(
                            ErrorCode.ValidationRejected,
                            $"'{holderPath}' is not an object.",
                            holderPath,
                            "Give the holder as a JSON object of a concrete type from get_schema."
                        )
                    );
                }
            }
        }

        HashSet<string> excluded =
        [
            nameof(Scene.Children),
            nameof(Scene.FrameSize),
            "Groups",
            nameof(Scene.Markers),
            nameof(Scene.Inputs),
        ];
        if (
            desired.TryGetPropertyValue(nameof(Scene.Duration), out JsonNode? durationNode)
            && IsUnchangedDocumentTime(
                durationNode,
                MediaTimeJsonConverter.LengthToWrite(scene.Start.Value, scene.Duration.Value)
            )
        )
        {
            excluded.Add(nameof(Scene.Duration));
        }

        ApplyRegisteredProperties(scene, desired, excluded);

        int width = desired.TryGetPropertyValue("Width", out JsonNode? widthNode)
            ? widthNode!.GetValue<int>()
            : scene.FrameSize.Value.Width;
        int height = desired.TryGetPropertyValue("Height", out JsonNode? heightNode)
            ? heightNode!.GetValue<int>()
            : scene.FrameSize.Value.Height;
        scene.FrameSize.Value = new PixelSize(width, height);

        // Inputs are [NotAutoSerialized] but custom-serialized by Scene, so reconcile them by Id before the elements
        // that link to them.
        if (inputsArray is not null)
        {
            ApplyIdentityList(scene.Inputs, typeof(SceneInput), nameof(Scene.Inputs), inputsArray, scene);
        }
        else
        {
            scene.Inputs.Clear();
        }

        // Apply the markers before elements so a direct move is relative to the updated anchor.
        if (markersArray is not null)
        {
            ApplyIdentityList(scene.Markers, typeof(SceneMarker), nameof(Scene.Markers), markersArray, scene);
        }
        else
        {
            scene.Markers.Clear();
        }

        if (desired.TryGetPropertyValue("Elements", out JsonNode? elementsNode))
        {
            ApplyIdentityList(
                scene.Children,
                typeof(Element),
                "Elements",
                RequireArrayMember(elementsNode, "Elements"),
                scene
            );
        }
        else
        {
            scene.Children.Clear();
        }

        if (desired.TryGetPropertyValue("Groups", out JsonNode? groupsNode))
        {
            HashSet<Guid> elementIds = scene.Children.Select(element => element.Id.Value).ToHashSet();
            var groups = new List<ImmutableHashSet<Guid>>();
            foreach (string group in groupsNode?.Deserialize<string[]>() ?? [])
            {
                HashSet<Guid> ids = group
                    .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(text => Guid.TryParse(text, out Guid id) ? id : Guid.Empty)
                    .Where(id => id != Guid.Empty && elementIds.Contains(id))
                    .ToHashSet();
                if (ids.Count >= 2)
                {
                    groups.Add(ids.ToImmutableHashSet());
                }
            }

            ApplyGroups(scene.Groups, groups);
        }
        else
        {
            // A full desired document that omits Groups means "no groups"; clear the existing ones like
            // Elements/Objects do, so the plan's removal is not left stale on later saves/renders.
            scene.Groups.Clear();
        }
    }

    // Brings the groups to the document's, changing only what differs: a group the document still holds stays the same
    // object and in its place, so a document that holds every group as it is records nothing, and an edit of one group
    // records that group alone. The list ends in the document's order.
    private static void ApplyGroups(
        IListProperty<ImmutableHashSet<Guid>> groups,
        IReadOnlyList<ImmutableHashSet<Guid>> desired
    )
    {
        // How many groups of each member set the document holds, to keep that many of the groups there now.
        var wanted = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ImmutableHashSet<Guid> group in desired)
        {
            string key = GroupKey(group);
            wanted[key] = wanted.GetValueOrDefault(key) + 1;
        }

        var keep = new bool[groups.Count];
        for (int index = 0; index < groups.Count; index++)
        {
            string key = GroupKey(groups[index]);
            if (wanted.GetValueOrDefault(key) > 0)
            {
                wanted[key]--;
                keep[index] = true;
            }
        }

        for (int index = groups.Count - 1; index >= 0; index--)
        {
            if (!keep[index])
            {
                groups.RemoveAt(index);
            }
        }

        // Every group left is one the document holds. In the document's order, a group that is not in its place is moved
        // there, and one the scene lacks is inserted.
        for (int index = 0; index < desired.Count; index++)
        {
            if (index < groups.Count && groups[index].SetEquals(desired[index]))
            {
                continue;
            }

            int found = -1;
            for (int later = index + 1; later < groups.Count; later++)
            {
                if (groups[later].SetEquals(desired[index]))
                {
                    found = later;
                    break;
                }
            }

            if (found >= 0)
            {
                Move((IList)groups, found, index);
            }
            else
            {
                groups.Insert(index, desired[index]);
            }
        }
    }

    // The members of a group in a fixed order, which tells equal groups apart from the others.
    private static string GroupKey(ImmutableHashSet<Guid> group) => string.Join(':', group.Order());

    private void ApplyElement(Element element, JsonObject desired, bool isNew)
    {
        // Validated before the first mutation, as the scene's markers are.
        JsonArray? markersArray = null;
        if (desired.TryGetPropertyValue(nameof(Element.Markers), out JsonNode? markersNode))
        {
            markersArray = RequireArrayMember(markersNode, nameof(Element.Markers));
            for (int index = 0; index < markersArray.Count; index++)
            {
                if (markersArray[index] is not JsonObject)
                {
                    string entryPath = CreateIdentityListItemPath(nameof(Element.Markers), index);
                    throw new ReconcileException(
                        new ToolError(
                            ErrorCode.ValidationRejected,
                            $"List entry at '{entryPath}' is not an object.",
                            entryPath,
                            "Each Markers member must be a JSON object; remove null/primitive entries."
                        )
                    );
                }
            }
        }

        JsonObject payload = (JsonObject)desired.DeepClone();
        payload.Remove(nameof(Element.Objects));
        // Applied by Id below, so the populate must not replace them with new objects first.
        payload.Remove(nameof(Element.Markers));
        // Storage URIs are toolkit-managed sidecar paths; never let a desired document redirect an
        // existing element's .belm outside the project.
        payload.Remove("Uri");
        if (!isNew)
        {
            // Changing scene timing may have moved this element already. The old Start in a merge patch's
            // document represents the position before that move.
            MediaTime originalStart = _originalFollowerStarts?.GetValueOrDefault(element, element.Start.Value)
                ?? element.Start.Value;
            if (IsUnchangedDocumentTime(payload[nameof(Element.Start)], originalStart))
            {
                payload.Remove(nameof(Element.Start));
            }

            if (
                payload.TryGetPropertyValue(nameof(Element.Length), out JsonNode? lengthNode)
                && IsUnchangedDocumentTime(
                    lengthNode,
                    MediaTimeJsonConverter.LengthToWrite(originalStart, element.Length.Value)
                )
            )
            {
                payload.Remove(nameof(Element.Length));
            }

            KeepChangedFollowTarget(element.FollowMarker, payload);
            KeepChangedFollowTarget(element.FollowBeat, payload);
            StripUnchangedMediaTimeProperties(element, payload);
        }

        NormalizeRegisteredPropertyValues(element, payload);

        // A changed transition of the same type and Id is applied in place after the populate, which finds it unchanged.
        List<(CoreObject Value, JsonObject Desired)> changedTransitions = isNew
            ? []
            : TakeChangedTransitions(element, payload);

        // A start the edit names with a new anchor or offset is where the Element goes. It is set after them, so it is
        // measured from the new anchor instead of being moved again when the anchor changes.
        JsonNode? startAfterFollow = null;
        if (
            !isNew
            && (
                payload.ContainsKey(nameof(Element.FollowMarker))
                || payload.ContainsKey(nameof(Element.FollowBeat))
                || payload.ContainsKey(nameof(Element.FollowOffset))
            )
            && payload.TryGetPropertyValue(nameof(Element.Start), out startAfterFollow)
        )
        {
            payload.Remove(nameof(Element.Start));
        }

        CoreSerializer.PopulateFromJsonObject(element, element.GetType(), payload, CreateOptions(element));
        if (startAfterFollow is not null)
        {
            element.Start.Value = startAfterFollow.Deserialize<MediaTime>(JsonHelper.SerializerOptions);
        }

        if (!isNew)
        {
            ClearAbsentRegisteredObjectProperties(element, desired, payload);
        }

        foreach ((CoreObject transition, JsonObject transitionDesired) in changedTransitions)
        {
            ApplyCoreObject(transition, transitionDesired);
        }

        if (desired.TryGetPropertyValue(nameof(Element.Objects), out JsonNode? objectsNode))
        {
            ApplyIdentityList(
                element.Objects,
                typeof(EngineObject),
                "Objects",
                RequireArrayMember(objectsNode, "Objects"),
                element
            );
        }
        else
        {
            element.Objects.Clear();
        }

        // The element saves its markers only when there are any, so a document without them means none.
        if (markersArray is not null)
        {
            ApplyIdentityList(element.Markers, typeof(ElementMarker), nameof(Element.Markers), markersArray, element);
        }
        else
        {
            element.Markers.Clear();
        }
    }

    // Element.Deserialize assigns both transitions from the payload on every populate, so a transition that is left out of it is
    // cleared. The populate keeps the one the Element holds while its JSON is unchanged, so a changed transition of the same
    // type and Id has its entry in the payload replaced by what the Element holds, and is returned with the entry to apply to
    // it after the populate. A transition of another type or Id, or one that could not be loaded, is left to replace the old one.
    private List<(CoreObject Value, JsonObject Desired)> TakeChangedTransitions(Element element, JsonObject payload)
    {
        var transitions = new List<(CoreObject, JsonObject)>();
        foreach (IProperty<ClipTransition?> property in new[] { element.EnterTransition, element.ExitTransition })
        {
            if (
                property.Value is { } transition and not IFallback
                && payload[property.Name] is JsonObject json
                && CoreSerializer.ResolveActualType(json, property.ValueType) == transition.GetType()
                && IdentityMatches(transition, json)
                && SerializeCurrent(transition) is var held
                && !JsonNode.DeepEquals(held, json)
            )
            {
                payload[property.Name] = held;
                transitions.Add((transition, json));
            }
        }

        return transitions;
    }

    private static void KeepChangedFollowTarget<T>(IProperty<T> target, JsonObject payload)
    {
        // A merge patch keeps the old anchor field when it sets the other kind. Apply only changes so the
        // previous anchor cannot take over again. The patch also removes the key when it clears an anchor.
        JsonNode? current = JsonSerializer.SerializeToNode(target.Value, JsonHelper.SerializerOptions);
        if (JsonNode.DeepEquals(payload[target.Name], current))
            payload.Remove(target.Name);
        else
            payload.TryAdd(target.Name, null);
    }

    private void ApplySceneInput(SceneInput input, JsonObject desired, bool isNew)
    {
        JsonObject payload = (JsonObject)desired.DeepClone();
        // The scene's file holds an input and its value, so a document can give them no file of their own.
        payload.Remove("Uri");
        (payload[nameof(SceneInput.Holder)] as JsonObject)?.Remove("Uri");
        NormalizeRegisteredPropertyValues(input, payload);

        // A changed holder stays the object that the links lead to.
        List<(CoreObject Value, JsonObject Desired)> changedValues = TakeChangedValuesOfTheSameObject(input, payload);
        CoreSerializer.PopulateFromJsonObject(input, input.GetType(), payload, CreateOptions(input));
        foreach ((CoreObject value, JsonObject valueDesired) in changedValues)
        {
            ApplyCoreObject(value, valueDesired, isNew);
        }
    }

    private void ApplyMarker(Marker marker, JsonObject desired, bool isNew)
    {
        JsonObject payload = (JsonObject)desired.DeepClone();
        if (!isNew)
        {
            StripUnchangedMediaTimeProperties(marker, payload);
        }

        NormalizeRegisteredPropertyValues(marker, payload);
        CoreSerializer.PopulateFromJsonObject(marker, marker.GetType(), payload, CreateOptions(marker));
        if (!isNew)
        {
            // Merge patches clear nullable properties by removing their key, so absent or null keys
            // reset a scene pin or property target back to null.
            if (
                marker is SceneMarker sceneMarker
                && (
                    !desired.TryGetPropertyValue(nameof(SceneMarker.Position), out JsonNode? posNode) || posNode is null
                )
            )
            {
                sceneMarker.Position.Value = null;
            }
            else if (marker is ElementMarker elementMarker)
            {
                if (
                    !desired.TryGetPropertyValue(nameof(ElementMarker.ObjectId), out JsonNode? objIdNode)
                    || objIdNode is null
                )
                {
                    elementMarker.ObjectId.Value = null;
                }

                if (
                    !desired.TryGetPropertyValue(nameof(ElementMarker.PropertyName), out JsonNode? propNameNode)
                    || propNameNode is null
                )
                {
                    elementMarker.PropertyName.Value = null;
                }
            }
        }
    }

    private void ApplyEngineObject(EngineObject target, JsonObject desired, bool isNew)
    {
        Uri? previousModelSourceUri = target is Model3D { Source.Value: { HasUri: true } existingSource }
            ? existingSource.Uri
            : null;
        bool shouldRegenerateModelChildren = false;
        if (target is Model3D modelBeforePopulate)
        {
            bool hasChildrenProperty = desired.TryGetPropertyValue(
                nameof(Group3D.Children),
                out JsonNode? desiredChildrenNode
            );
            if (!hasChildrenProperty)
            {
                shouldRegenerateModelChildren = true;
            }
            else if (desiredChildrenNode is JsonArray desiredChildrenArray)
            {
                if (isNew)
                {
                    shouldRegenerateModelChildren = desiredChildrenArray.Count == 0;
                }
                else
                {
                    JsonObject currentModelJson = SerializeCurrent(modelBeforePopulate);
                    shouldRegenerateModelChildren = JsonNode.DeepEquals(
                        currentModelJson[nameof(Group3D.Children)],
                        desiredChildrenArray
                    );
                }
            }
        }

        JsonObject payload = (JsonObject)desired.DeepClone();
        payload.Remove("Animations");
        payload.Remove("Expressions");
        payload.Remove("Uri");

        // A new graph deserializes as a unit. Reconcile the two lists of a live graph by Id below.
        if (!isNew && target is GraphModel)
        {
            payload.Remove(nameof(GraphModel.Nodes));
            payload.Remove(nameof(GraphModel.AllConnections));
        }

        if (!isNew && target is GraphNode)
        {
            JsonObject current = SerializeCurrent(target);
            // Nodes populate their own ports and backing objects. Re-reading one can replace
            // its brushes or drop its resolved port references even when nothing changed.
            foreach ((string key, JsonNode? value) in current)
            {
                if (value is JsonArray or JsonObject && JsonNode.DeepEquals(value, payload[key]))
                    payload.Remove(key);
            }
        }

        // GroupNode saves its nested GraphGroup under a custom key. Apply it through the
        // same identity-aware path as the root graph instead of replacing its nodes.
        if (!isNew && target is GroupNode group && payload["node-tree"] is JsonObject inner)
        {
            payload.Remove("node-tree");
            ApplyCoreObject(group.Group.Value, inner);
        }

        // A list saved as a base field, like GraphNode.Items, stays in the payload: its owner reads it, as a node its ports by name.
        foreach (
            IListProperty listProperty in target
                .Properties.OfType<IListProperty>()
                .Where(list => !target.IsBaseField(list))
        )
        {
            payload.Remove(listProperty.Name);
        }

        if (!isNew)
        {
            StripUnchangedMediaTimeProperties(target, payload);
        }

        NormalizeRegisteredPropertyValues(target, payload);
        NormalizeEnginePropertyValues(target, payload);
        List<(CoreObject Value, JsonObject Desired)> changedValues = TakeChangedValuesOfTheSameObject(target, payload);
        CoreSerializer.PopulateFromJsonObject(target, target.GetType(), payload, CreateOptions(target));
        if (!isNew)
        {
            ClearAbsentRegisteredObjectProperties(target, desired, payload);
            ResetAbsentObjectProperties(target, desired, payload);
        }

        // The values of a new object, like the brush a TextBlock's constructor creates, are new as well.
        foreach ((CoreObject value, JsonObject valueDesired) in changedValues)
        {
            ApplyCoreObject(value, valueDesired, isNew);
        }

        // Model3D suppresses SourceChanged during Deserialize to preserve persisted children; when a document
        // swaps Source without explicitly editing Children, regenerate Children so they match the new model.
        bool regeneratedModelChildren = false;
        if (target is Model3D modelAfterPopulate)
        {
            bool useFileUnits = isNew && !desired.ContainsKey(nameof(Model3D.Scale));
            Uri? currentModelSourceUri = modelAfterPopulate.Source.Value is { HasUri: true } updatedSource
                ? updatedSource.Uri
                : null;
            if (shouldRegenerateModelChildren && currentModelSourceUri != previousModelSourceUri)
            {
                modelAfterPopulate.SourceChanged(useFileUnits);
                regeneratedModelChildren = true;
            }
            else if (useFileUnits)
            {
                // A new model that brings its own children keeps them; only its untouched scale is initialized.
                modelAfterPopulate.ApplyInitialFileUnits();
            }
        }

        if (!isNew && target is GraphModel graph)
        {
            // Ports and links refer to one another. Resolve them only after both lists are attached.
            // A port omitted from the populate above is still an endpoint in the live graph.
            var scope = new JsonSerializationContext(graph.GetType(), options: CreateOptions(graph));
            using (ThreadLocalSerializationContext.Enter(scope))
            {
                if (desired.TryGetPropertyValue(nameof(GraphModel.Nodes), out JsonNode? nodes))
                    ApplyIdentityList(
                        graph.Nodes,
                        typeof(GraphNode),
                        graph.Nodes.Name,
                        RequireArrayMember(nodes, graph.Nodes.Name),
                        graph
                    );
                if (desired.TryGetPropertyValue(nameof(GraphModel.AllConnections), out JsonNode? connections))
                    ApplyIdentityList(
                        graph.AllConnections,
                        typeof(Connection),
                        graph.AllConnections.Name,
                        RequireArrayMember(connections, graph.AllConnections.Name),
                        graph
                    );

                var members = new JsonSerializationContext(typeof(NodeMember), scope);
                foreach (
                    NodeMember port in graph.Nodes.SelectMany(node => node.EnumerateMembers()).OfType<NodeMember>()
                )
                    members.AfterDeserialized(port);
                scope.AfterDeserialized(graph);
            }
        }

        ApplyListProperties(
            target,
            desired,
            isNew,
            skipProperty: regeneratedModelChildren ? nameof(Group3D.Children) : null
        );
        ApplyAnimations(target, desired);
        ApplyExpressions(target, desired);
    }

    // The populate would replace these values with new objects. A value saved as text is left out when unchanged, so no
    // edit is recorded, whatever its type: a class of an extension that has no value equality would otherwise be replaced
    // by a new, equal object each time. A changed value of the same type and Id is taken out to apply in place and keep
    // unknown members.
    private List<(CoreObject Value, JsonObject Desired)> TakeChangedValuesOfTheSameObject(
        CoreObject target,
        JsonObject payload
    )
    {
        var values = new List<(CoreObject, JsonObject)>();
        JsonObject? current = null;
        foreach (IProperty property in target.Properties)
        {
            // A string and a value type equal the value read from the same text, so the populate keeps them as they are.
            if (!CoreObject.IsAutoSerialized(property) || property.Value is not { } held || held is string or ValueType)
            {
                continue;
            }

            switch (payload[property.Name])
            {
                case JsonValue text:
                    current ??= SerializeCurrent(target);
                    if (JsonNode.DeepEquals(current[property.Name], text))
                    {
                        payload.Remove(property.Name);
                    }

                    break;
                // A member its type reads itself may be set even when left out of the payload, so the populate reads it.
                case JsonObject json
                    when held is CoreObject value
                        && value is not (IFallback or IEnumerable)
                        && CoreSerializer.ResolveActualType(json, property.ValueType) == value.GetType()
                        && IdentityMatches(value, json)
                        && !JsonNode.DeepEquals(SerializeCurrent(value), json):
                    payload.Remove(property.Name);
                    values.Add((value, json));
                    break;
            }
        }

        return values;
    }

    private void ApplyRegisteredProperties(CoreObject target, JsonObject desired, IReadOnlySet<string> excluded)
    {
        // The entries of a list are checked before the first change, as a scene's markers are: a direct Documents.Write has no
        // rollback, and the list is applied entry by entry, so a late rejection would leave the entries before it applied.
        foreach (IProperty field in SavedBaseFields(target))
        {
            if (
                field is IListProperty
                && !excluded.Contains(field.Name)
                && desired.TryGetPropertyValue(field.Name, out JsonNode? listNode)
            )
            {
                JsonArray entries = RequireArrayMember(listNode, field.Name);
                for (int index = 0; index < entries.Count; index++)
                {
                    if (entries[index] is not JsonObject)
                    {
                        string entryPath = CreateIdentityListItemPath(field.Name, index);
                        throw new ReconcileException(
                            new ToolError(
                                ErrorCode.ValidationRejected,
                                $"List entry at '{entryPath}' is not an object.",
                                entryPath,
                                $"Each {field.Name} member must be a JSON object; remove null/primitive entries."
                            )
                        );
                    }
                }
            }
        }

        foreach (IProperty field in SavedBaseFields(target))
        {
            if (excluded.Contains(field.Name) || !desired.TryGetPropertyValue(field.Name, out JsonNode? fieldNode))
            {
                continue;
            }

            // A list, like Scene.Layers, is applied by Id as the lists of an element are: an entry whose Id the list holds updates
            // that item in place, and a value it leaves out keeps what it was.
            if (field is IListProperty listField)
            {
                ApplyIdentityList(
                    listField,
                    listField.ElementType,
                    field.Name,
                    RequireArrayMember(fieldNode, field.Name),
                    target
                );
                continue;
            }

            if (field.Value is MediaTime currentTime && IsUnchangedDocumentTime(fieldNode, currentTime))
            {
                continue;
            }

            field.Value = fieldNode is null
                ? null
                : EnumJsonValueNormalizer.Deserialize(fieldNode, field.ValueType, CreateOptions(target));
        }
    }

    private static void NormalizeRegisteredPropertyValues(CoreObject target, JsonObject payload)
    {
        foreach (IProperty field in target.Properties.Where(target.IsBaseField))
        {
            NormalizePropertyValue(payload, field.Name, field.ValueType);
        }
    }

    private static void NormalizeEnginePropertyValues(EngineObject target, JsonObject payload)
    {
        foreach (IProperty property in target.Properties.Where(property => !target.IsBaseField(property)))
        {
            NormalizePropertyValue(payload, property.Name, property.ValueType);
        }
    }

    // The base fields saved with target.
    private static IEnumerable<IProperty> SavedBaseFields(CoreObject target) =>
        target.Properties.Where(property => target.IsBaseField(property) && CoreObject.IsAutoSerialized(property));

    private static void NormalizePropertyValue(JsonObject payload, string propertyName, Type valueType)
    {
        if (payload.TryGetPropertyValue(propertyName, out JsonNode? valueNode) && valueNode is not null)
        {
            payload[propertyName] = EnumJsonValueNormalizer.Normalize(valueNode, valueType);
        }
    }

    // Serializes the live object as Documents.Read wrote it into the document being applied, so its
    // members can be compared with the desired JSON.
    private JsonObject SerializeCurrent(CoreObject target)
    {
        return CoreSerializer.SerializeToJsonObject(
            target,
            new CoreSerializerOptions
            {
                BaseUri = ResolveBaseUri(target) ?? _documentBaseUri,
                Mode = CoreSerializationMode.EmbedReferencedObjects,
                KeepUnknownMembers = false,
            }
        );
    }

    private static void ClearAbsentRegisteredObjectProperties(
        CoreObject target,
        JsonObject desired,
        JsonObject serializedPayload
    )
    {
        // Lists (e.g. Element.Objects, KeyFrames) are cleared by their specialized handlers, never by nulling, and an
        // unsaved field never appears in a document, so its absence carries no intent.
        foreach (IProperty field in SavedBaseFields(target))
        {
            if (
                field.ValueType.IsValueType
                || field.ValueType == typeof(string)
                || typeof(ICoreList).IsAssignableFrom(field.ValueType)
                || desired.ContainsKey(field.Name)
                || serializedPayload.ContainsKey(field.Name)
            )
            {
                continue;
            }

            field.Value = null;
        }
    }

    // A merge patch's null deletes the member, so an absent member is how a property is cleared. It returns the
    // property to its default, not to null, since some defaults are not null. A property that is not saved never appears
    // in a document, so its absence carries no intent.
    private static void ResetAbsentObjectProperties(
        EngineObject target,
        JsonObject desired,
        JsonObject serializedPayload
    )
    {
        foreach (IProperty property in target.Properties.Where(property => !target.IsBaseField(property)))
        {
            if (
                property is IListProperty
                || !target.SavesProperty(property)
                || property.ValueType.IsValueType
                || property.ValueType == typeof(string)
                || desired.ContainsKey(property.Name)
                || serializedPayload.ContainsKey(property.Name)
            )
            {
                continue;
            }

            property.Value = property.DefaultValue;
        }
    }

    private static JsonObject NormalizeCoreSerializableJson(JsonObject json, Type baseType)
    {
        JsonObject normalized = (JsonObject)EnumJsonValueNormalizer.Normalize(json, baseType);
        Type? actualType = CoreSerializer.ResolveActualType(normalized, baseType);
        if (actualType is null)
        {
            return normalized;
        }

        if (typeof(Element).IsAssignableFrom(actualType))
        {
            NormalizeIdentityArray(normalized, nameof(Element.Objects), typeof(EngineObject));
        }
        else if (typeof(IKeyFrameAnimation).IsAssignableFrom(actualType))
        {
            NormalizeIdentityArray(normalized, nameof(IKeyFrameAnimation.KeyFrames), typeof(IKeyFrame));
        }

        return normalized;
    }

    private static void NormalizeIdentityArray(JsonObject obj, string propertyName, Type elementBaseType)
    {
        if (!obj.TryGetPropertyValue(propertyName, out JsonNode? node) || node is not JsonArray array)
        {
            return;
        }

        var normalizedArray = new JsonArray();
        foreach (JsonNode? item in array)
        {
            normalizedArray.Add(
                item is JsonObject child ? NormalizeCoreSerializableJson(child, elementBaseType) : item?.DeepClone()
            );
        }

        obj[propertyName] = normalizedArray;
    }

    private static void AssignNewElementUri(Scene scene, Element element)
    {
        if (scene.Uri is null)
        {
            throw new InvalidOperationException("Scene must have a Uri before elements can be inserted.");
        }

        // Assign a URI value only. This runs inside the validation sandbox (a dry-run) and before the
        // apply-time rehome, so it must not touch the filesystem; the directory is created at Save.
        string sceneDirectory = Path.GetDirectoryName(scene.Uri.LocalPath)
            ?? throw new InvalidOperationException("Scene Uri must have a directory.");

        string path = Path.Combine(sceneDirectory, $"{element.Id.Value:N}.{EditorConstants.ElementFileExtension}");
        for (int index = 1; File.Exists(path) || scene.Children.Any(item => item.Uri?.LocalPath == path); index++)
        {
            path = Path.Combine(sceneDirectory, $"{element.Id.Value:N}-{index}.{EditorConstants.ElementFileExtension}");
        }

        element.Uri = UriHelper.CreateFromPath(path);
    }

    // The element file the incoming element was read from, unless another element of the scene uses it. Like
    // AssignNewElementUri, it reads nothing from the filesystem.
    private static bool TryKeepIncomingElementUri(Scene scene, Element element, Uri? incoming)
    {
        if (
            incoming is not { IsFile: true }
            || !incoming.LocalPath.EndsWith(
                $".{EditorConstants.ElementFileExtension}",
                StringComparison.OrdinalIgnoreCase
            )
            || scene.Children.Any(item => item.Uri?.LocalPath == incoming.LocalPath)
        )
        {
            return false;
        }

        element.Uri = UriHelper.CreateFromPath(incoming.LocalPath);
        return true;
    }

    private static bool IdentityMatches(CoreObject current, JsonObject desired)
    {
        return !CollectionReconciler.TryGetId(desired, out Guid id) || current.Id.Value == id;
    }

    private static bool TypeMatches(CoreObject current, JsonObject desired)
    {
        return !desired.TryGetPropertyValue("$type", out JsonNode? typeNode)
            || typeNode?.GetValue<string>() == IdentityHelper.WriteDiscriminator(current.GetType());
    }

    // Applies an object created for the document. It is populated before it is inserted, so it cannot reach the
    // base its relative file sources were written against through HierarchicalParent, and baseUri stands in.
    private void ApplyNewObject(CoreObject target, JsonObject desired, Uri? baseUri)
    {
        Uri? previous = _documentBaseUri;
        _documentBaseUri = baseUri ?? previous;
        try
        {
            ApplyCoreObject(target, desired, isNew: true);
        }
        finally
        {
            _documentBaseUri = previous;
        }
    }

    private static Uri? ResolveIncomingBaseUri(Uri? parentBaseUri, JsonObject itemJson)
    {
        return itemJson["Uri"] is JsonValue value && value.TryGetValue(out string? relative)
            ? UriHelper.ResolvePersistedReference(relative, parentBaseUri)
            : null;
    }

    private CoreSerializerOptions CreateOptions(CoreObject? target)
    {
        return CreateOptions(ResolveBaseUri(target) ?? _documentBaseUri);
    }

    // Applying a document keeps no member Beutl does not know. A document leaves out the ones an object kept from
    // its file, and populating leaves those on the object; a key the agent adds that Beutl does not know is
    // dropped, as it was before objects kept unknown members.
    internal static CoreSerializerOptions CreateOptions(Uri? baseUri)
    {
        return new CoreSerializerOptions
        {
            BaseUri = baseUri,
            Mode = CoreSerializationMode.Read | CoreSerializationMode.EmbedReferencedObjects,
            PreserveUnchangedValues = true,
            KeepUnknownMembers = false,
        };
    }

    // Mirrors the serializer's context chain: a nested object inherits the BaseUri of the nearest
    // ancestor that owns a Uri, which is what its relative file-source URIs were written against.
    internal static Uri? ResolveBaseUri(CoreObject? target)
    {
        if (target?.Uri is { } own)
        {
            return own;
        }

        for (
            IHierarchical? parent = (target as IHierarchical)?.HierarchicalParent;
            parent is not null;
            parent = parent.HierarchicalParent
        )
        {
            if (parent is CoreObject { Uri: not null } owner)
            {
                return owner.Uri;
            }
        }

        return null;
    }
}
