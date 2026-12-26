using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;

namespace Beutl.AgentToolkit.Reconciliation;

public static class CollectionReconciler
{
    internal const string StaleHandleHint =
        "Omit Id to create a new object. When adding Objects to an existing Element, keep the parent Element Id and omit Id on each new Object. To update an existing object, call read_document, then retry apply_edit with an existing Id.";

    public static bool IsIdentityArray(JsonArray array)
    {
        return array.OfType<JsonObject>().Any(item => item.ContainsKey(nameof(CoreObject.Id)));
    }

    public static HashSet<Guid> MintMissingIds(JsonNode? node, IReadOnlySet<Guid>? reservedIds = null)
    {
        var minted = new HashSet<Guid>();
        // A colliding mint lands in newIds, bypasses the stale-handle check, and
        // persists a second object with the same id, corrupting the document.
        var reserved = reservedIds is null ? new HashSet<Guid>() : new HashSet<Guid>(reservedIds);
        foreach ((Guid id, _) in EnumerateIds(node))
        {
            reserved.Add(id);
        }

        MintMissingIds(node, minted, reserved, "$");
        return minted;
    }

    private static void MintMissingIds(
        JsonNode? node,
        HashSet<Guid> minted,
        HashSet<Guid> reserved,
        string path,
        bool isIdentityItem = false
    )
    {
        if (node is JsonObject obj)
        {
            bool isNewSubtree = false;
            // Converter-backed values such as Easing carry a discriminator but have no identity.
            // Minting an Id for them would make every unchanged containing object compare unequal.
            // Direct members of concrete identity lists such as Markers and Inputs omit $type (their types are sealed)
            // and still need minted Ids so inserts stay deterministic and appear in createdIds.
            if (
                !obj.ContainsKey(nameof(CoreObject.Id))
                && (
                    isIdentityItem
                    || (
                        obj.ContainsKey("$type")
                        && (obj.GetDiscriminator() is not { } type || typeof(CoreObject).IsAssignableFrom(type))
                    )
                )
            )
            {
                Guid id = CreateDeterministicId(path, obj);
                for (int salt = 2; reserved.Contains(id); salt++)
                {
                    id = CreateDeterministicId($"{path}#{salt}", obj);
                }

                obj[nameof(CoreObject.Id)] = id.ToString();
                minted.Add(id);
                reserved.Add(id);
                isNewSubtree = true;
            }

            foreach (KeyValuePair<string, JsonNode?> pair in obj.ToArray())
            {
                if ((pair.Key is "Markers" or "Inputs") && pair.Value is JsonArray identityArray)
                {
                    for (int i = 0; i < identityArray.Count; i++)
                    {
                        MintMissingIds(
                            identityArray[i],
                            minted,
                            reserved,
                            $"{path}/{pair.Key}[{i}]",
                            isIdentityItem: true
                        );
                    }
                }
                else
                {
                    MintMissingIds(pair.Value, minted, reserved, $"{path}/{pair.Key}");
                }
            }

            if (isNewSubtree)
            {
                foreach ((Guid id, _) in EnumerateIds(obj))
                {
                    minted.Add(id);
                }
            }
        }
        else if (node is JsonArray array)
        {
            for (int i = 0; i < array.Count; i++)
            {
                MintMissingIds(array[i], minted, reserved, $"{path}[{i}]");
            }
        }
    }

    public static HashSet<Guid> CollectIds(JsonNode? node)
    {
        var ids = new HashSet<Guid>();
        foreach ((Guid id, _) in EnumerateIds(node))
        {
            ids.Add(id);
        }

        return ids;
    }

    public static HashSet<Guid> CollectDuplicatedIds(JsonNode? node)
    {
        var seen = new HashSet<Guid>();
        var duplicated = new HashSet<Guid>();
        foreach ((Guid id, _) in EnumerateIds(node))
        {
            if (!seen.Add(id))
            {
                duplicated.Add(id);
            }
        }

        return duplicated;
    }

    public static ToolError? ValidateNoDuplicateIdsInIdentityArrays(
        JsonNode? node,
        IReadOnlySet<Guid>? toleratedIds = null
    )
    {
        var seenIds = new Dictionary<Guid, string>();
        return ValidateNoDuplicateIdsInIdentityArrays(node, toleratedIds, "$", seenIds);
    }

    private static ToolError? ValidateNoDuplicateIdsInIdentityArrays(
        JsonNode? node,
        IReadOnlySet<Guid>? toleratedIds,
        string path,
        Dictionary<Guid, string> seenIds
    )
    {
        if (node is JsonObject obj)
        {
            // Record EVERY object's Id — root scene and nested property objects included, not just
            // array items: an Elements member reusing e.g. the scene's own Id corrupts identity the
            // same way an array-item duplicate does.
            if (TryGetId(obj, out Guid id) && toleratedIds?.Contains(id) != true)
            {
                if (!seenIds.TryAdd(id, path))
                {
                    return new ToolError(
                        ErrorCode.ValidationRejected,
                        $"Desired document contains Id '{id}' more than once at '{seenIds[id]}' and '{path}'.",
                        id.ToString(),
                        "Each Id may appear at most once in the desired document. Remove the duplicate entry, or omit Id so a fresh object is created."
                    );
                }
            }

            foreach (KeyValuePair<string, JsonNode?> pair in obj.ToArray())
            {
                if (
                    ValidateNoDuplicateIdsInIdentityArrays(pair.Value, toleratedIds, $"{path}/{pair.Key}", seenIds) is
                    { } error
                )
                {
                    return error;
                }
            }
        }
        else if (node is JsonArray array)
        {
            for (int i = 0; i < array.Count; i++)
            {
                if (
                    ValidateNoDuplicateIdsInIdentityArrays(array[i], toleratedIds, $"{path}[{i}]", seenIds) is { } error
                )
                {
                    return error;
                }
            }
        }

        return null;
    }

    internal static Guid CreateDeterministicId(string path, JsonObject obj)
    {
        string discriminator = obj.TryGetPropertyValue("$type", out JsonNode? typeNode)
            ? typeNode?.GetValue<string>() ?? string.Empty
            : string.Empty;
        string payload = $"{path}\n{discriminator}\n{obj.ToJsonString()}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        return new Guid(bytes);
    }

    public static ToolError? ValidateIdentityReferences(JsonObject current, JsonObject desired, ISet<Guid> newIds)
    {
        Dictionary<Guid, string?> currentTypes = CollectTypesById(current);
        foreach ((Guid id, string? type) in EnumerateIds(desired))
        {
            if (newIds.Contains(id))
            {
                continue;
            }

            if (!currentTypes.TryGetValue(id, out string? currentType))
            {
                return new ToolError(
                    ErrorCode.StaleHandle,
                    $"No entity with Id '{id}' exists in the current session.",
                    id.ToString(),
                    StaleHandleHint
                );
            }

            if (type is not null && currentType is not null && type != currentType)
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Entity '{id}' cannot change type from '{currentType}' to '{type}'.",
                    id.ToString(),
                    "Delete the old entity and insert a new one without reusing the Id."
                );
            }
        }

        return null;
    }

    internal static HashSet<Guid> CollectInsertedIds(
        JsonObject current,
        JsonObject desired,
        IReadOnlySet<Guid>? mintedIds = null
    )
    {
        var ids = new HashSet<Guid>();
        CollectInsertedIds(current, desired, ids, mintedIds);
        return ids;
    }

    private static void CollectInsertedIds(
        JsonNode? current,
        JsonNode? desired,
        HashSet<Guid> inserted,
        IReadOnlySet<Guid>? mintedIds
    )
    {
        if (current is null)
        {
            // An identity array added where the document had no member holds new objects and their nested ids. Only
            // entries whose Id was minted for the insert are new; an explicit Id is checked as a stale handle.
            if (desired is JsonArray addedArray && CollectionReconciler.IsIdentityArray(addedArray))
            {
                foreach (JsonObject desiredItem in addedArray.OfType<JsonObject>())
                {
                    if (TryGetId(desiredItem, out Guid itemId) && mintedIds?.Contains(itemId) == true)
                    {
                        foreach ((Guid insertedId, _) in EnumerateIds(desiredItem))
                        {
                            inserted.Add(insertedId);
                        }
                    }
                }
            }

            return;
        }

        if (current is JsonArray currentArray && desired is JsonArray desiredArray)
        {
            if (IsIdentityArray(currentArray) || IsIdentityArray(desiredArray))
            {
                // First-wins: documents corrupted with duplicate ids must stay editable.
                var currentById = new Dictionary<Guid, JsonObject>();
                foreach (JsonObject item in currentArray.OfType<JsonObject>())
                {
                    if (TryGetId(item, out Guid itemId))
                    {
                        currentById.TryAdd(itemId, item);
                    }
                }

                foreach (JsonObject desiredItem in desiredArray.OfType<JsonObject>())
                {
                    if (!TryGetId(desiredItem, out Guid id))
                    {
                        continue;
                    }

                    if (!currentById.TryGetValue(id, out JsonObject? currentItem))
                    {
                        foreach ((Guid insertedId, _) in EnumerateIds(desiredItem))
                        {
                            inserted.Add(insertedId);
                        }
                    }
                    else
                    {
                        CollectInsertedIds(currentItem, desiredItem, inserted, mintedIds);
                    }
                }

                return;
            }

            int count = Math.Min(currentArray.Count, desiredArray.Count);
            for (int i = 0; i < count; i++)
            {
                CollectInsertedIds(currentArray[i], desiredArray[i], inserted, mintedIds);
            }

            return;
        }

        if (current is JsonObject currentObject && desired is JsonObject desiredObject)
        {
            foreach (KeyValuePair<string, JsonNode?> pair in desiredObject.ToArray())
            {
                currentObject.TryGetPropertyValue(pair.Key, out JsonNode? currentChild);
                CollectInsertedIds(currentChild, pair.Value, inserted, mintedIds);
            }
        }
    }

    private static Dictionary<Guid, string?> CollectTypesById(JsonNode? node)
    {
        var result = new Dictionary<Guid, string?>();
        foreach ((Guid id, string? type) in EnumerateIds(node))
        {
            result[id] = type;
        }

        return result;
    }

    private static IEnumerable<(Guid Id, string? Type)> EnumerateIds(JsonNode? node)
    {
        foreach ((Guid id, JsonObject obj) in EnumerateObjectsWithIds(node))
        {
            string? type = obj.TryGetPropertyValue("$type", out JsonNode? typeNode)
                ? typeNode?.GetValue<string>()
                : null;
            yield return (id, type);
        }
    }

    internal static IEnumerable<(Guid Id, JsonObject Object)> EnumerateObjectsWithIds(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (TryGetId(obj, out Guid id))
            {
                yield return (id, obj);
            }

            foreach (JsonNode? child in obj.Select(pair => pair.Value).ToArray())
            {
                foreach (var entry in EnumerateObjectsWithIds(child))
                {
                    yield return entry;
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? child in array.ToArray())
            {
                foreach (var entry in EnumerateObjectsWithIds(child))
                {
                    yield return entry;
                }
            }
        }
    }

    internal static bool TryGetId(JsonObject obj, out Guid id)
    {
        id = default;
        return obj.TryGetPropertyValue(nameof(CoreObject.Id), out JsonNode? idNode)
            && idNode?.GetValue<string>() is { } idText
            && Guid.TryParse(idText, out id);
    }

    internal static void RemoveIds(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove(nameof(CoreObject.Id));
            foreach (JsonNode? child in obj.Select(pair => pair.Value).ToArray())
            {
                RemoveIds(child);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? child in array.ToArray())
            {
                RemoveIds(child);
            }
        }
    }
}
