using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl.Engine.Expressions;

public static class Expression
{
    public static StringExpression<T> Create<T>(string expressionString)
    {
        return new StringExpression<T>(expressionString);
    }

    public static bool TryParse<T>(
        string expressionString,
        [NotNullWhen(true)] out StringExpression<T>? expression,
        [NotNullWhen(false)] out string? error
    )
    {
        expression = new StringExpression<T>(expressionString);
        if (expression.Validate(out error))
        {
            return true;
        }

        expression = null;
        return false;
    }

    public static ReferenceExpression<T> CreateReference<T>(Guid objectId)
        where T : CoreObject
    {
        return new ReferenceExpression<T>(objectId);
    }

    public static ReferenceExpression<T> CreateReference<T>(Guid objectId, string propertyPath)
    {
        return new ReferenceExpression<T>(objectId, propertyPath);
    }

    internal static bool TryReadObjectId(JsonNode? node, out Guid id)
    {
        id = default;
        return node is JsonValue value
            && (
                value.TryGetValue(out id)
                || (value.TryGetValue(out string? text) && Guid.TryParseExact(text, "D", out id))
            );
    }

    public static IExpression<T>? CreateFromNode<T>(JsonNode node)
    {
        if (node is JsonValue valueNode && valueNode.TryGetValue(out string? exprString))
        {
            return new StringExpression<T>(exprString);
        }
        else if (node is JsonObject objNode)
        {
            if (objNode.TryGetDiscriminator(out Type? type))
            {
                return JsonSerializer.Deserialize(objNode, type) as IExpression<T>;
            }

            if (objNode.TryGetPropertyValue("ObjectId", out JsonNode? objectIdNode))
            {
                if (!TryReadObjectId(objectIdNode, out Guid objectId))
                    throw new JsonException("A reference expression requires a valid Guid in ObjectId.");

                string? propertyPath = null;
                if (
                    objNode.TryGetPropertyValue("PropertyPath", out JsonNode? propertyPathNode)
                    && propertyPathNode is JsonValue propertyPathValueNode
                )
                {
                    propertyPathValueNode.TryGetValue(out propertyPath);
                }

                return new ReferenceExpression<T>(objectId, propertyPath);
            }
        }

        return null;
    }

    public static JsonNode ToNode<T>(IExpression<T> expression)
    {
        if (expression is StringExpression<T> stringExpression)
        {
            return stringExpression.ExpressionString;
        }
        else if (expression is ReferenceExpression<T> referenceExpression)
        {
            var obj = new JsonObject { ["ObjectId"] = JsonValue.Create(referenceExpression.ObjectId) };

            if (referenceExpression.HasPropertyPath)
            {
                obj["PropertyPath"] = JsonValue.Create(referenceExpression.PropertyPath);
            }

            return obj;
        }
        else
        {
            var node = JsonSerializer.SerializeToNode(expression, expression.GetType());
            if (node is not JsonObject obj)
            {
                throw new InvalidOperationException("Serialized expression is not a JsonObject.");
            }
            obj.WriteDiscriminator(expression.GetType());
            return obj;
        }
    }
}
