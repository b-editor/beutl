using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.Engine;

namespace Beutl.AgentToolkit.Reconciliation;

public sealed partial class Reconciler
{
    // A reference (a scene, or a presenter's target) is set through the Expressions form (ReferenceExpression),
    // which resolves its ObjectId against the project at composition time. A direct value on the property cannot
    // resolve that way — the engine would mint a new empty object from it — so any non-null direct value is
    // rejected here, and the Expressions form (if present) is validated for a resolvable target. requireTargets false
    // leaves out that last check, for a document read from files: its targets may be objects the same files add.
    private static void ValidateReferenceValues(
        ObjectLookup liveObjects,
        JsonNode? node,
        bool requireTargets,
        string path = "$"
    )
    {
        if (node is JsonObject obj)
        {
            foreach (ReferencePropertyDescriptor property in ResolveReferenceProperties(liveObjects, obj))
            {
                ValidateReferenceExpression(liveObjects, obj, property, path, requireTargets);
                if (obj.TryGetPropertyValue(property.Name, out JsonNode? valueNode) && valueNode is not null)
                {
                    throw new ReconcileException(
                        new ToolError(
                            ErrorCode.ValidationRejected,
                            InlineReferenceMessage(property.Name, property.ReferencedType.Name),
                            $"{path}/{property.Name}",
                            InlineReferenceHint(property.Name, property.ReferencedType.Name)
                        )
                    );
                }
            }

            foreach (KeyValuePair<string, JsonNode?> pair in obj.ToArray())
            {
                ValidateReferenceValues(liveObjects, pair.Value, requireTargets, $"{path}/{pair.Key}");
            }
        }
        else if (node is JsonArray array)
        {
            for (int i = 0; i < array.Count; i++)
            {
                ValidateReferenceValues(liveObjects, array[i], requireTargets, $"{path}[{i}]");
            }
        }
    }

    // The reference resolves only at composition time, so an unknown, all-zero or wrong-typed ObjectId
    // would render empty; validate it against the live project. PropertyPath references are rejected
    // because the toolkit never emits them and detached render snapshots cannot resolve them.
    private static void ValidateReferenceExpression(
        ObjectLookup liveObjects,
        JsonObject obj,
        ReferencePropertyDescriptor property,
        string path,
        bool requireTargets
    )
    {
        if (
            !obj.TryGetPropertyValue("Expressions", out JsonNode? expressionsNode)
            || expressionsNode is not JsonObject expressions
            || !expressions.TryGetPropertyValue(property.Name, out JsonNode? expressionNode)
            || expressionNode is null
        )
        {
            return;
        }

        string typeName = property.ReferencedType.Name;
        string expressionPath = $"{path}/Expressions/{property.Name}";
        // A present expression node must be a reference object carrying an ObjectId. Any other shape
        // (a missing or misspelled ObjectId, or a bare value) parses to no expression at all, which
        // would silently clear the reference instead of setting it.
        if (
            expressionNode is not JsonObject expressionObject
            || !expressionObject.TryGetPropertyValue("ObjectId", out JsonNode? objectIdNode)
        )
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"{property.Name}: the reference expression must be an object with a Guid ObjectId.",
                    expressionPath,
                    $"Set Expressions.{property.Name} = {{\"ObjectId\": \"<guid>\"}} referencing an existing {typeName}."
                )
            );
        }

        // Match Expression.CreateFromNode: it only builds a ReferenceExpression when ObjectId is a
        // scalar Guid value. An object form ({ "Id": ... }) would pass a lenient check here but
        // deserialize to no expression at all — a silently dropped reference.
        if (!Engine.Expressions.Expression.TryReadObjectId(objectIdNode, out Guid objectId))
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"{property.Name}: the expression's ObjectId must be a Guid string.",
                    expressionPath,
                    $"Set the expression's ObjectId to the Guid Id of an existing {typeName}, e.g. \"ObjectId\": \"<guid>\"."
                )
            );
        }

        if (objectId == Guid.Empty)
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"{property.Name}: the all-zero Guid is not a valid {typeName} reference.",
                    expressionPath,
                    $"Pass the Id of an existing {typeName}, or remove the expression."
                )
            );
        }

        // HasPropertyPath is IsNullOrEmpty, so an empty path is a direct-object reference and passes.
        if (
            expressionObject.TryGetPropertyValue("PropertyPath", out JsonNode? propertyPathNode)
            && propertyPathNode is JsonValue propertyPathValue
            && propertyPathValue.TryGetValue(out string? propertyPathText)
            && !string.IsNullOrEmpty(propertyPathText)
        )
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"{property.Name}: a PropertyPath on the reference expression is not supported; reference the {typeName} directly by its Id.",
                    expressionPath,
                    $"Set Expressions.{property.Name} = {{\"ObjectId\": \"<guid>\"}} without a PropertyPath."
                )
            );
        }

        if (!requireTargets)
            return;

        ICoreObject? target = liveObjects.FindReference(objectId);
        if (target is null || !property.ReferencedType.IsInstanceOfType(target))
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"{property.Name}: no {typeName} with Id '{objectId}' exists in the project.",
                    expressionPath,
                    $"Pass the Id of an existing {typeName}, or create it first."
                )
            );
        }
    }

    private static string InlineReferenceMessage(string propertyName, string typeName)
    {
        return $"{propertyName} references an existing {typeName} and is set through the Expressions form, not as a direct value.";
    }

    private static string InlineReferenceHint(string propertyName, string typeName)
    {
        return $"Read the project document for the target {typeName} Id, then set Expressions.{propertyName} = {{\"ObjectId\": \"<guid>\"}}.";
    }

    // A type that cannot be created takes its reference properties from the live object with the same Id, or has none.
    private static IReadOnlyList<ReferencePropertyDescriptor> ResolveReferenceProperties(
        ObjectLookup liveObjects,
        JsonObject obj
    )
    {
        if (obj.TryGetDiscriminator(out Type? type) && ReferenceProperties.ForOwner(type) is { } declared)
        {
            return declared;
        }

        if (CollectionReconciler.TryGetId(obj, out Guid id) && liveObjects.Find(id) is EngineObject live)
        {
            return ReferenceProperties.ForOwner(live.GetType()) ?? ReferenceProperties.Of(live);
        }

        return [];
    }
}
