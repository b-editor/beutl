using System.Collections;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Collections;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Documents;

internal sealed partial class DeclarativeDocumentApplier
{
    private void ApplyListProperties(EngineObject target, JsonObject desired, bool isNew, string? skipProperty = null)
    {
        foreach (
            IListProperty listProperty in target
                .Properties.OfType<IListProperty>()
                .Where(list => !target.IsBaseField(list))
        )
        {
            if (skipProperty is not null && string.Equals(listProperty.Name, skipProperty, StringComparison.Ordinal))
            {
                continue;
            }

            if (desired.TryGetPropertyValue(listProperty.Name, out JsonNode? node))
            {
                ApplyIdentityList(
                    listProperty,
                    listProperty.ElementType,
                    listProperty.Name,
                    RequireArrayMember(node, listProperty.Name),
                    target
                );
            }
            else if (!isNew)
            {
                listProperty.Clear();
            }
        }
    }

    private void ApplyIdentityList(
        IList list,
        Type elementBaseType,
        string fieldName,
        JsonArray desired,
        CoreObject? owner
    )
    {
        if (!CollectionReconciler.IsIdentityArray(desired))
        {
            ReplaceList(list, elementBaseType, fieldName, desired, owner);
            return;
        }

        // Validate and apply every desired entry first, so a rejected entry leaves the siblings
        // in place. Only then remove omissions, and finally reorder: removals before reordering
        // let the retained suffix slide into place without recording moves.
        var retained = new HashSet<Guid>();
        for (int index = 0; index < desired.Count; index++)
        {
            if (desired[index] is not JsonObject itemJson)
            {
                string entryPath = CreateIdentityListItemPath(fieldName, index);
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.ValidationRejected,
                        $"Identity array entry at '{entryPath}' is not an object.",
                        entryPath,
                        "Each identity-array member must be a JSON object with an optional Id; remove null/primitive entries."
                    )
                );
            }

            if (CollectionReconciler.TryGetId(itemJson, out Guid id))
                retained.Add(id);
        }

        var itemsById = new Dictionary<Guid, CoreObject>();
        foreach (object? entry in list)
        {
            if (entry is CoreObject item)
                itemsById.TryAdd(item.Id.Value, item);
        }

        var applied = new List<(CoreObject Item, int DesiredIndex)>(desired.Count);
        for (int desiredIndex = 0; desiredIndex < desired.Count; desiredIndex++)
        {
            var itemJson = (JsonObject)desired[desiredIndex]!;
            CoreObject item = ApplyOrCreateListItem(
                list,
                elementBaseType,
                itemJson,
                CreateIdentityListItemPath(fieldName, desiredIndex),
                owner,
                itemsById
            );
            applied.Add((item, desiredIndex));
        }

        for (int index = list.Count - 1; index >= 0; index--)
        {
            if (list[index] is CoreObject item && !retained.Contains(item.Id.Value))
                list.RemoveAt(index);
        }

        foreach ((CoreObject item, int desiredIndex) in applied)
        {
            int currentIndex = list.IndexOf(item);
            PlaceListItem(list, item, currentIndex, desiredIndex);
        }

        ValidateFlowOperatorPortalPairing(owner, list);
    }

    private CoreObject ApplyOrCreateListItem(
        IList list,
        Type elementBaseType,
        JsonObject itemJson,
        string itemPath,
        CoreObject? owner,
        Dictionary<Guid, CoreObject> itemsById
    )
    {
        CoreObject item;
        try
        {
            if (
                CollectionReconciler.TryGetId(itemJson, out Guid id)
                && itemsById.TryGetValue(id, out CoreObject? existing)
            )
            {
                item = existing;
                ApplyCoreObject(item, itemJson);
            }
            else
            {
                item = CreateIdentityListItem(itemJson, elementBaseType, owner);
                if (CollectionReconciler.TryGetId(itemJson, out id))
                {
                    itemsById[id] = item;
                }

                if (owner is Scene scene && item is Element element)
                {
                    JsonObject elementJson = (JsonObject)itemJson.DeepClone();
                    elementJson.Remove("Uri");
                    // The subtree's relative media URIs were written against the incoming
                    // element's own .belm, which may sit in a subdirectory of the scene. That
                    // path only survives in the JSON: the element is still detached here, and
                    // AssignNewElementUri later rehomes it directly under the scene.
                    Uri? incomingBaseUri = ResolveIncomingBaseUri(scene.Uri, itemJson);
                    ApplyNewObject(element, elementJson, incomingBaseUri);
                    // Flow operators have a leading PortalObject; use the actual content type for its color.
                    if (
                        !elementJson.ContainsKey(nameof(Element.AccentColor))
                        && element.Objects.FirstOrDefault(obj => obj is not PortalObject) is { } content
                    )
                    {
                        Type contentType = content.GetType();
                        element.AccentColor.Value = ElementAccentColorGenerator.GenerateColor(
                            contentType.FullName ?? contentType.Name
                        );
                    }

                    if (!KeepsIncomingElementFiles || !TryKeepIncomingElementUri(scene, element, incomingBaseUri))
                        AssignNewElementUri(scene, element);
                }
                else
                {
                    // Same detachment as above: the item is populated before insertion, so it
                    // cannot reach the owner through HierarchicalParent.
                    ApplyNewObject(item, itemJson, ResolveBaseUri(owner));
                }
            }
        }
        catch (Exception ex) when (ex is not ReconcileException)
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Desired document produced a fallback object or invalid serialized object at '{itemPath}': {ex.Message}",
                    itemPath,
                    "Call get_schema for the concrete type, then retry apply_edit with serialized property shapes returned by the schema. Objects require concrete EngineObject discriminators from get_schema; typed property values such as Pen, Brush, Transform, Effect, and Animation also require concrete schema-returned object shapes."
                )
            );
        }

        return item;
    }

    private static void PlaceListItem(IList list, CoreObject item, int currentIndex, int desiredIndex)
    {
        if (currentIndex < 0)
        {
            list.Insert(Math.Min(desiredIndex, list.Count), item);
        }
        else if (currentIndex != desiredIndex)
        {
            Move(list, currentIndex, desiredIndex);
        }
    }

    // Element.AddObject/InsertObject always pair a PortalObject before a flow operator — it is the
    // content feed the operator renders. Validate the FINAL order (not just inserts) so a patch that
    // reorders an existing [PortalObject, DrawableGroup] into an invalid render chain is rejected too.
    private static void ValidateFlowOperatorPortalPairing(CoreObject? owner, IList list)
    {
        if (owner is not Element)
        {
            return;
        }

        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is IFlowOperator && (i == 0 || list[i - 1] is not PortalObject))
            {
                CoreObject flowOperator = (CoreObject)list[i]!;
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.ValidationRejected,
                        $"Flow operator '{flowOperator.GetType().Name}' in Objects is not preceded by a PortalObject.",
                        flowOperator.Id.Value.ToString(),
                        "Keep a PortalObject entry immediately before each flow operator in Objects (Element.AddObject pairs them); do not reorder or delete the portal out of the pair."
                    )
                );
            }
        }
    }

    private void ReplaceList(IList list, Type elementBaseType, string fieldName, JsonArray desired, CoreObject? owner)
    {
        bool typedObjectList = typeof(ICoreSerializable).IsAssignableFrom(elementBaseType);
        // Validate and deserialize every entry before mutating the target: DocumentAdapter.Write can run
        // outside a HistoryManager transaction, so a mid-loop throw must not leave the list cleared or
        // half-rebuilt. Only clear/add once the full replacement is known to be valid.
        var items = new List<object?>(desired.Count);
        for (int index = 0; index < desired.Count; index++)
        {
            JsonNode? node = desired[index];
            if (typedObjectList && node is not JsonObject)
            {
                // A wholesale replacement of an object list must not insert a null or primitive member:
                // the collection accepts it, then rendering/audio paths dereference the null element.
                string entryPath = CreateIdentityListItemPath(fieldName, index);
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.ValidationRejected,
                        $"List entry at '{entryPath}' is not an object.",
                        entryPath,
                        "Each member of this object list must be a JSON object; remove null/primitive entries."
                    )
                );
            }

            if (node is null)
            {
                items.Add(null);
                continue;
            }

            items.Add(
                node is JsonObject obj && typedObjectList
                    ? DeserializeListItem(obj, elementBaseType, ResolveBaseUri(owner) ?? _documentBaseUri)
                    : EnumJsonValueNormalizer.Deserialize(node, elementBaseType, CreateOptions(owner))
            );
        }

        list.Clear();
        foreach (object? item in items)
        {
            list.Add(item);
        }
    }

    private static string CreateIdentityListItemPath(string fieldName, int index) => $"{fieldName}[{index}]";

    // A present but non-array child-list value is a malformed document, not an intentional omission:
    // treating it as "clear" (the absent-property branch) would silently erase the whole list on a typo.
    private static JsonArray RequireArrayMember(JsonNode? node, string fieldName)
    {
        if (node is JsonArray array)
        {
            return array;
        }

        throw new ReconcileException(
            new ToolError(
                ErrorCode.ValidationRejected,
                $"'{fieldName}' must be a JSON array.",
                fieldName,
                $"Provide '{fieldName}' as an array of members, or omit it entirely to clear the list."
            )
        );
    }

    // A present but non-object map value is a malformed document, not an intentional omission: treating
    // it as "clear" (the absent-property branch) would silently wipe every animation/expression on a typo.
    private static JsonObject RequireObjectMember(JsonNode? node, string fieldName)
    {
        if (node is JsonObject obj)
        {
            return obj;
        }

        throw new ReconcileException(
            new ToolError(
                ErrorCode.ValidationRejected,
                $"'{fieldName}' must be a JSON object.",
                fieldName,
                $"Provide '{fieldName}' as an object keyed by property name, or omit it entirely to clear it."
            )
        );
    }

    private CoreObject CreateIdentityListItem(JsonObject itemJson, Type elementBaseType, CoreObject? owner)
    {
        var shell = new JsonObject();
        CopyIfPresent(itemJson, shell, "$type");
        CopyIfPresent(itemJson, shell, nameof(CoreObject.Id));

        return (CoreObject)
            CoreSerializer.DeserializeFromJsonObject(
                NormalizeCoreSerializableJson(shell, elementBaseType),
                elementBaseType,
                CreateOptions(owner)
            );
    }

    private static void CopyIfPresent(JsonObject source, JsonObject destination, string propertyName)
    {
        if (source.TryGetPropertyValue(propertyName, out JsonNode? node))
        {
            destination[propertyName] = node?.DeepClone();
        }
    }

    private static CoreObject? FindById(IList list, Guid id)
    {
        int index = IndexOfId(list, id, 0);
        return index < 0 ? null : (CoreObject)list[index]!;
    }

    private static int IndexOfId(IList list, Guid id, int start)
    {
        for (int i = start; i < list.Count; i++)
        {
            if (list[i] is CoreObject coreObject && coreObject.Id.Value == id)
            {
                return i;
            }
        }

        return -1;
    }

    private static void Move(IList list, int oldIndex, int newIndex)
    {
        if (list is ICoreList coreList)
        {
            coreList.Move(oldIndex, Math.Clamp(newIndex, 0, list.Count - 1));
            return;
        }

        object? item = list[oldIndex];
        list.RemoveAt(oldIndex);
        list.Insert(Math.Clamp(newIndex, 0, list.Count), item);
    }

    // An embedded object that carries its own "Uri" is the base for its own subtree. CoreSerializer
    // resolves that field but leaves BaseUri alone when options are already non-null (ReflectUri's
    // `options ??=`), so the object's Uri is absolutized here and the resolved value passed as the
    // base — absolutizing keeps ReflectUri from re-resolving it against itself.
    private object DeserializeListItem(JsonObject itemJson, Type elementBaseType, Uri? ownerBaseUri)
    {
        JsonObject normalized = NormalizeCoreSerializableJson(itemJson, elementBaseType);
        if (ResolveIncomingBaseUri(ownerBaseUri, itemJson) is { } ownUri)
        {
            normalized["Uri"] = UriHelper.ToPersistedReference(ownUri);
            return CoreSerializer.DeserializeFromJsonObject(normalized, elementBaseType, CreateOptions(ownUri));
        }

        return CoreSerializer.DeserializeFromJsonObject(normalized, elementBaseType, CreateOptions(ownerBaseUri));
    }
}
