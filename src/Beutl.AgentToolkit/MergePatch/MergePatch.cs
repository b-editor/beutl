using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.MergePatch;

public static class MergePatch
{
    private static readonly string[] s_directives = ["$index", "$after", "$before"];

    private const string ReplaceDirective = "$replace";

    public static JsonNode? Apply(JsonNode? target, JsonNode? patch)
    {
        return Apply(target, patch, out _);
    }

    internal static JsonNode? Apply(JsonNode? target, JsonNode? patch, out HashSet<Guid> mintedIds)
    {
        mintedIds = [];
        return Apply(target, patch, "$", mintedIds);
    }

    private static JsonNode? Apply(JsonNode? target, JsonNode? patch, string path, HashSet<Guid> mintedIds)
    {
        if (patch is JsonObject patchObject)
        {
            JsonObject? targetObject = target as JsonObject;
            if (ShouldReplaceTypedObject(targetObject, patchObject))
            {
                RejectNestedDirectives(patchObject, path);
                return patchObject.DeepClone();
            }

            JsonObject result = (JsonObject)(targetObject ?? []).DeepClone();

            foreach (KeyValuePair<string, JsonNode?> pair in patchObject)
            {
                if (pair.Value is null)
                {
                    result.Remove(pair.Key);
                }
                else
                {
                    // Read from the original owner so an earlier field (such as $type) cannot change validation.
                    result[pair.Key] = Apply(
                        targetObject?[pair.Key],
                        pair.Value,
                        $"{path}/{pair.Key}",
                        mintedIds)?.DeepClone();
                }
            }

            return result;
        }

        if (patch is JsonArray patchArray)
        {
            if (TryTakeReplacement(patchArray, path, out JsonArray replacement))
            {
                return replacement;
            }

            if (ShouldUseIdentityMerge(target as JsonArray, patchArray, path))
            {
                return ApplyIdentityArray(target as JsonArray ?? [], patchArray, path, mintedIds);
            }

            return patch.DeepClone();
        }

        return patch?.DeepClone();
    }

    private static bool ShouldReplaceTypedObject(JsonObject? target, JsonObject patch)
    {
        if (target is null || CollectionReconciler.TryGetId(patch, out _))
        {
            return false;
        }

        string? targetType = ReadType(target);
        string? patchType = ReadType(patch);

        return targetType is not null
               && patchType is not null
               && !string.Equals(targetType, patchType, StringComparison.Ordinal);
    }

    private static JsonArray ApplyIdentityArray(JsonArray target, JsonArray patch, string path, HashSet<Guid> mintedIds)
    {
        JsonArray result = (JsonArray)target.DeepClone();

        for (int patchIndex = 0; patchIndex < patch.Count; patchIndex++)
        {
            // Silently skipping a null/primitive entry would let a malformed patch report success
            // (the applier-level checks never see it); reject like the applier's ApplyIdentityList.
            if (patch[patchIndex] is not JsonObject patchItem)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Array member at '{path}[{patchIndex}]' is not an object.",
                    $"{path}[{patchIndex}]",
                    "Each identity-array member must be a JSON object; remove null/primitive entries."));
            }

            ValidateDirectives(patchItem);

            bool delete = patchItem.TryGetPropertyValue("$delete", out JsonNode? deleteNode)
                          && ReadBool(deleteNode, "$delete");
            bool hasId = CollectionReconciler.TryGetId(patchItem, out Guid id);
            if (!hasId
                && patchItem.TryGetPropertyValue(nameof(CoreObject.Id), out JsonNode? idNode)
                && idNode is not null)
            {
                // Treating a malformed Id as an Id-less insert would silently duplicate the object
                // the caller meant to update, minting a fresh Id over their typo.
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Array member at '{path}[{patchIndex}]' has an Id that is not a Guid string.",
                    ReadableJsonEncoder.Write(idNode),
                    "Pass the object's exact Id from read_document to update it, or omit Id entirely to insert a new object."));
            }

            int currentIndex = hasId ? IndexOf(result, id) : -1;

            if (delete)
            {
                if (currentIndex >= 0)
                {
                    result.RemoveAt(currentIndex);
                }

                continue;
            }

            if (!hasId)
            {
                InsertIdLessMember(result, patchItem, path, patchIndex, mintedIds);
                continue;
            }

            if (currentIndex < 0)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.StaleHandle,
                    $"No array member with Id '{id}' exists.",
                    id.ToString(),
                    CollectionReconciler.StaleHandleHint));
            }

            JsonObject currentItem = (JsonObject)result[currentIndex]!;
            ValidateTypeMatch(currentItem, patchItem, id);
            ValidateInputHolder(target, currentItem, patchItem, path, id);
            JsonObject nextItem = (JsonObject)Apply(currentItem, patchItem, $"{path}[Id={id}]", mintedIds)!;
            RemoveDirectives(nextItem);
            result[currentIndex] = nextItem;
            MoveWithDirectives(result, id, patchItem);
        }

        return result;
    }

    private static void InsertIdLessMember(
        JsonArray result, JsonObject patchItem, string path, int patchIndex, HashSet<Guid> mintedIds)
    {
        Guid id = CollectionReconciler.CreateDeterministicId($"{path}[new:{patchIndex}]", patchItem);
        // Repeating an Id-less insertion must create another object. Keep planning
        // deterministic for the same current document without reusing an existing Id.
        for (int occurrence = 1; IndexOf(result, id) >= 0; occurrence++)
        {
            id = CollectionReconciler.CreateDeterministicId($"{path}[new:{patchIndex}:{occurrence}]", patchItem);
        }

        JsonObject nextItem = (JsonObject)patchItem.DeepClone();
        nextItem[nameof(CoreObject.Id)] = id.ToString();
        mintedIds.Add(id);
        RemoveDirectives(nextItem);
        RejectNestedDirectives(nextItem, $"{path}[new:{patchIndex}]");
        result.Add(nextItem);
        MoveWithDirectives(result, id, patchItem);
    }

    private static bool ShouldUseIdentityMerge(JsonArray? target, JsonArray patch, string path)
    {
        static bool HasIdentitySyntax(JsonArray array)
        {
            return array.OfType<JsonObject>().Any(item =>
                item.ContainsKey(nameof(CoreObject.Id))
                || item.ContainsKey("$delete")
                || s_directives.Any(item.ContainsKey));
        }

        // Scene.Markers, Element.Markers, Scene.Inputs and the InputValues of a placed scene are always Id-keyed, even when
        // the list is absent or empty, so Id-less inserts still mint Ids deterministically.
        return path.EndsWith("/Markers", StringComparison.Ordinal)
               || path.EndsWith("/Inputs", StringComparison.Ordinal)
               || path.EndsWith("/InputValues", StringComparison.Ordinal)
               || (target is not null && HasIdentitySyntax(target))
               || HasIdentitySyntax(patch);
    }

    private static bool TryTakeReplacement(JsonArray patch, string path, out JsonArray replacement)
    {
        replacement = [];

        bool anyReplace = patch.OfType<JsonObject>().Any(item => item.ContainsKey(ReplaceDirective));
        if (!anyReplace)
        {
            return false;
        }

        if (patch.Count == 0 || patch[0] is not JsonObject sentinel || !sentinel.ContainsKey(ReplaceDirective))
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"$replace must be the first element of the array at '{path}'."));
        }

        bool sentinelTrue = sentinel[ReplaceDirective] is JsonValue value
                            && value.TryGetValue(out bool flag)
                            && flag;
        if (!sentinelTrue)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"The $replace sentinel at '{path}' must be true."));
        }

        if (sentinel.Count != 1)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"The $replace sentinel at '{path}' must not carry other keys; put the replacement members in the following array elements."));
        }

        for (int i = 1; i < patch.Count; i++)
        {
            if (patch[i] is JsonObject item
                && (item.ContainsKey(ReplaceDirective)
                    || item.ContainsKey("$delete")
                    || s_directives.Any(item.ContainsKey)))
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Elements after a $replace sentinel at '{path}' cannot carry $replace, $delete, or $index/$after/$before; the array is rebuilt from them in order."));
            }
        }

        JsonArray result = [];
        for (int i = 1; i < patch.Count; i++)
        {
            RejectNestedDirectives(patch[i], $"{path}[{i}]");
            result.Add(patch[i]?.DeepClone());
        }

        replacement = result;
        return true;
    }

    private static void ValidateDirectives(JsonObject item)
    {
        int count = s_directives.Count(item.ContainsKey);
        if (count > 1)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "Only one of $index, $after, or $before may be supplied on an array member."));
        }
    }

    private static void ValidateInputHolder(JsonArray target, JsonObject current, JsonObject patch, string path, Guid id)
    {
        // A merge removes null members, so the input applier would see an omitted Holder and keep the old value.
        if (!patch.TryGetPropertyValue(nameof(SceneInputContent.Holder), out JsonNode? holder) || holder is not null
            || current[nameof(SceneInputContent.Holder)] is null)
            return;

        bool isPlacement = target.Parent is JsonObject owner
                           && target.GetPropertyName() == nameof(SceneDrawable.InputValues)
                           && ReadType(owner) is { } type
                           && (type == IdentityHelper.WriteDiscriminator(typeof(SceneDrawable))
                               || type == IdentityHelper.WriteDiscriminator(typeof(SceneSound)));
        if (path != "$/Inputs" && !isPlacement)
            return;

        string holderPath = $"{path}[Id={id}]/Holder";
        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"'{holderPath}' cannot be set to null.",
            holderPath,
            $"To remove this entry from {target.GetPropertyName()}, send its Id with \"$delete\": true."));
    }

    private static void ValidateTypeMatch(JsonObject current, JsonObject patch, Guid id)
    {
        string? currentType = ReadType(current);
        string? patchType = ReadType(patch);

        if (currentType is not null && patchType is not null && currentType != patchType)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"Array member '{id}' cannot change type from '{currentType}' to '{patchType}'.",
                id.ToString()));
        }
    }

    private static void MoveWithDirectives(JsonArray array, Guid id, JsonObject directiveSource)
    {
        int sourceIndex = IndexOf(array, id);
        int? targetIndex = null;
        if (directiveSource.TryGetPropertyValue("$index", out JsonNode? indexNode))
        {
            targetIndex = Math.Clamp(ReadInt(indexNode, "$index"), 0, array.Count - 1);
        }
        else if (directiveSource.TryGetPropertyValue("$after", out JsonNode? afterNode))
        {
            int siblingIndex = ResolveSiblingIndex(array, afterNode, "$after");
            targetIndex = siblingIndex + (siblingIndex < sourceIndex ? 1 : 0);
        }
        else if (directiveSource.TryGetPropertyValue("$before", out JsonNode? beforeNode))
        {
            int siblingIndex = ResolveSiblingIndex(array, beforeNode, "$before");
            targetIndex = siblingIndex > sourceIndex ? siblingIndex - 1 : siblingIndex;
        }

        if (targetIndex is null || targetIndex == sourceIndex)
        {
            return;
        }

        JsonNode? item = array[sourceIndex];
        array.RemoveAt(sourceIndex);
        array.Insert(Math.Clamp(targetIndex.Value, 0, array.Count), item);
    }

    private static int ResolveSiblingIndex(JsonArray array, JsonNode? siblingNode, string directive)
    {
        Guid sibling = ReadGuid(siblingNode, directive);
        int siblingIndex = IndexOf(array, sibling);
        if (siblingIndex < 0)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.StaleHandle,
                $"Sibling '{sibling}' was not found.",
                sibling.ToString(),
                CollectionReconciler.StaleHandleHint));
        }

        return siblingIndex;
    }

    private static int IndexOf(JsonArray array, Guid id)
    {
        for (int i = 0; i < array.Count; i++)
        {
            if (array[i] is JsonObject obj && CollectionReconciler.TryGetId(obj, out Guid current) && current == id)
            {
                return i;
            }
        }

        return -1;
    }

    private static string? ReadType(JsonObject obj)
    {
        return obj.TryGetPropertyValue("$type", out JsonNode? typeNode)
            ? typeNode?.GetValue<string>()
            : null;
    }

    private static Guid ReadGuid(JsonNode? node, string name)
    {
        return node is JsonValue value && value.TryGetValue(out string? text) && Guid.TryParse(text, out Guid id)
            ? id
            : throw new ReconcileException(new ToolError(ErrorCode.ValidationRejected, $"{name} must be a Guid string."));
    }

    private static bool ReadBool(JsonNode? node, string name)
    {
        return node is JsonValue value && value.TryGetValue(out bool result)
            ? result
            : throw new ReconcileException(new ToolError(ErrorCode.ValidationRejected, $"{name} must be a boolean."));
    }

    private static int ReadInt(JsonNode? node, string name)
    {
        return node is JsonValue value && value.TryGetValue(out int result)
            ? result
            : throw new ReconcileException(new ToolError(ErrorCode.ValidationRejected, $"{name} must be an integer."));
    }

    private static void RemoveDirectives(JsonObject obj)
    {
        obj.Remove("$delete");
        foreach (string directive in s_directives)
        {
            obj.Remove(directive);
        }
    }

    // Type-change replacements, inserted members and replacement members are full desired objects, not
    // patches: nested directives in them are never executed and would leak into the stored document as
    // literal properties.
    private static void RejectNestedDirectives(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (KeyValuePair<string, JsonNode?> pair in obj)
                {
                    if (pair.Key is "$delete" or ReplaceDirective || s_directives.Contains(pair.Key))
                    {
                        throw new ReconcileException(new ToolError(
                            ErrorCode.ValidationRejected,
                            $"'{path}' is a full desired object (an inserted or replacement member); '{pair.Key}' directives are not allowed inside it.",
                            pair.Key,
                            "Apply the member as a plain desired object first, then reorder or delete its nested members with a follow-up patch."));
                    }

                    RejectNestedDirectives(pair.Value, $"{path}/{pair.Key}");
                }

                break;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    RejectNestedDirectives(array[i], $"{path}[{i}]");
                }

                break;
        }
    }
}
