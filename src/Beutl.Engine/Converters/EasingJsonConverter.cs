using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Animation.Easings;

namespace Beutl.Converters;

internal sealed class EasingJsonConverter : JsonConverter<Easing>
{
    public override Easing Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        JsonNode? node = JsonNode.Parse(ref reader);
        if (node is JsonValue typeValue && typeValue.TryGetValue(out string? typeName))
        {
            Type type = ResolveEasingType(TypeFormat.ToType(typeName));
            if (type.GetConstructor(Type.EmptyTypes) is null)
                throw new JsonException($"The easing type '{typeName}' does not have a public parameterless constructor.");

            return (Easing)Activator.CreateInstance(type)!;
        }

        if (node is not JsonObject obj)
            throw new JsonException("An easing must be a type name or an object.");

        // Older spline values contain only control points. An explicit discriminator must
        // resolve successfully so an unavailable plugin is not silently saved as a spline.
        bool hasDiscriminator = obj.ContainsKey("$type");
        Type actualType = ResolveEasingType(hasDiscriminator ? obj.GetDiscriminator() : typeof(SplineEasing));
        if (actualType == typeof(SplineEasing))
        {
            try
            {
                var spline = obj.Deserialize<SplineEasing>(options)
                             ?? throw new JsonException("Could not deserialize the spline easing.");
                if (!float.IsFinite(spline.X1) || !float.IsFinite(spline.Y1)
                    || !float.IsFinite(spline.X2) || !float.IsFinite(spline.Y2))
                    throw new JsonException("Spline easing control points must be finite numbers.");

                return spline;
            }
            catch (ArgumentException ex)
            {
                throw new JsonException("Invalid spline easing control points.", ex);
            }
        }

        if (actualType == typeof(SpringEasing))
        {
            try
            {
                var spring = obj.Deserialize<SpringEasing>(options)
                             ?? throw new JsonException("Could not deserialize the spring easing.");
                if (!float.IsFinite(spring.Mass) || spring.Mass <= 0
                    || !float.IsFinite(spring.Stiffness) || spring.Stiffness <= 0
                    || !float.IsFinite(spring.Damping) || spring.Damping < 0
                    || !float.IsFinite(spring.InitialVelocity))
                    throw new JsonException("Spring easing parameters must be finite numbers, with mass and stiffness positive and damping non-negative.");

                return spring;
            }
            catch (ArgumentException ex)
            {
                throw new JsonException("Invalid spring easing parameters.", ex);
            }
        }

        return obj.Deserialize(actualType, options) as Easing
               ?? throw new JsonException($"Could not deserialize the easing type '{actualType}'.");
    }

    public override void Write(Utf8JsonWriter writer, Easing value, JsonSerializerOptions options)
    {
        // Serialize the runtime type to retain derived properties rather than the empty
        // abstract Easing contract, then identify that type for the corresponding read.
        JsonObject obj = JsonSerializer.SerializeToNode(value, value.GetType(), options) as JsonObject
                         ?? throw new JsonException("An easing must serialize to an object.");
        obj.WriteDiscriminator(value.GetType());
        obj.WriteTo(writer, options);
    }

    // Shared with KeyFrame; each caller decides whether it also needs a parameterless constructor.
    internal static bool IsConcreteEasingType([NotNullWhen(true)] Type? type)
    {
        return type is not null && typeof(Easing).IsAssignableFrom(type) && !type.IsAbstract && !type.ContainsGenericParameters;
    }

    private static Type ResolveEasingType(Type? type)
    {
        if (!IsConcreteEasingType(type))
            throw new JsonException("The easing type could not be resolved to a concrete Easing.");

        return type;
    }
}
