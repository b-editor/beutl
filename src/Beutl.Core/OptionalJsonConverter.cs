using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Beutl.Serialization;

namespace Beutl;

public sealed class OptionalJsonConverter : JsonConverter<IOptional>
{
    public override bool CanConvert(Type typeToConvert)
    {
        return typeToConvert.IsAssignableTo(typeof(IOptional));
    }

    public override IOptional? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var jsonNode = JsonNode.Parse(ref reader);

        if (jsonNode == null)
        {
            return (IOptional?)Activator.CreateInstance(typeToConvert);
        }

        if (typeToConvert.IsGenericType
            && typeToConvert.GetGenericArguments()[0] is Type valueType)
        {
            object? instance;
            if (jsonNode is JsonObject jsonObject && CanHoldCoreSerializable(valueType))
            {
                instance = CoreSerializer.DeserializeFromJsonObject(jsonObject, valueType);
                goto Return;
            }

            instance = typeof(ICoreSerializable).IsAssignableFrom(valueType) || HoldsCoreSerializableItems(valueType)
                ? CoreSerializer.DeserializeFromJsonNode(jsonNode, valueType)
                : JsonSerializer.Deserialize(jsonNode, valueType, options);

        Return:
            // The fallback of a base type, such as that of EngineObject for a Pen, cannot be held. Say what went wrong with the value.
            if (instance is IFallback fallback && !valueType.IsInstanceOfType(instance))
            {
                throw new JsonException(
                    $"Could not read a value of type '{valueType.Name}': {fallback.ErrorMessage ?? fallback.Reason.ToString()}");
            }

            var o = (IOptional?)Activator.CreateInstance(typeToConvert, instance);
            return o;
        }

        throw new Exception("Invalid Optional<T>");
    }

    // A list of core objects, such as FFmpegVideoEncoderSettings.Options, was written item by item as core objects.
    private static bool HoldsCoreSerializableItems(Type valueType)
    {
        return valueType.IsAssignableTo(typeof(IEnumerable))
               && ArrayTypeHelpers.GetElementType(valueType)?.IsAssignableTo(typeof(ICoreSerializable)) == true;
    }

    // Write stores a core-serializable value as a core object and anything else, such as an easing, with
    // its type's own JSON converter. A type that cannot hold a core-serializable value was written by
    // the latter even when its JSON is an object.
    private static bool CanHoldCoreSerializable(Type valueType)
    {
        return typeof(ICoreSerializable).IsAssignableFrom(valueType)
               || valueType.IsInterface
               || valueType == typeof(object);
    }

    public override void Write(Utf8JsonWriter writer, IOptional value, JsonSerializerOptions options)
    {
        if (value.HasValue)
        {
            object? optionalValue = value.ToObject().Value;
            Type optionalType = value.GetValueType();

            if (optionalValue is ICoreSerializable serializable)
            {
                JsonObject obj = CoreSerializer.SerializeToJsonObject(serializable);
                obj.WriteTo(writer, options);
            }
            else
            {
                JsonNode? node = JsonSerializer.SerializeToNode(optionalValue, optionalType, options);
                node?.WriteTo(writer, options);
            }
        }
    }
}
