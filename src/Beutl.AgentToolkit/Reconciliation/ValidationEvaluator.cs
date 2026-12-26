using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.Validation;

namespace Beutl.AgentToolkit.Reconciliation;

// Written by name so the payload matches ReconcilePlan.ValidationStatuses, which keys off
// Status.ToString(); the Web serializer defaults would otherwise emit a bare ordinal.
[JsonConverter(typeof(JsonStringEnumConverter<ValidationStatus>))]
public enum ValidationStatus
{
    Ok,
    Warning,
    Coerced,
    Rejected,
}

public sealed record ValidationOutcome(
    ValidationStatus Status,
    JsonNode? OriginalValue,
    JsonNode? CoercedValue,
    string? Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hint = null
)
{
    public static ValidationOutcome Ok(object? value, CoreSerializerOptions? options)
    {
        JsonNode? node = ValidationValueNode.From(value, options);
        return new ValidationOutcome(ValidationStatus.Ok, node, node?.DeepClone(), null);
    }

    public static ValidationOutcome Coerced(object? original, object? coerced, CoreSerializerOptions? options)
    {
        return new ValidationOutcome(
            ValidationStatus.Coerced,
            ValidationValueNode.From(original, options),
            ValidationValueNode.From(coerced, options),
            null
        );
    }

    public static ValidationOutcome Warning(
        object? value,
        string message,
        CoreSerializerOptions? options,
        string? hint = null
    )
    {
        JsonNode? node = ValidationValueNode.From(value, options);
        return new ValidationOutcome(ValidationStatus.Warning, node, node?.DeepClone(), message, hint);
    }

    public static ValidationOutcome Rejected(
        object? original,
        string message,
        CoreSerializerOptions? options,
        string? hint = null
    )
    {
        JsonNode? node = ValidationValueNode.From(original, options);
        return new ValidationOutcome(ValidationStatus.Rejected, node, node?.DeepClone(), message, hint);
    }
}

public static class ValidationEvaluator
{
    internal const string PenValueHint =
        "Pen is a typed EngineObject value. Use the Pen shape returned by get_schema/read_document, including its '$type' discriminator and PascalCase properties such as Brush and Thickness, or omit Pen when no stroke is needed.";

    internal const string EngineObjectValueHint =
        "Use a concrete '$type' discriminator returned by get_schema for this EngineObject value and only the returned PascalCase property names.";

    public static ValidationOutcome Evaluate(
        FontManager fonts,
        IProperty property,
        object? value,
        CoreSerializerOptions? options
    )
    {
        return Evaluate(fonts, property, value, options, out _);
    }

    internal static ValidationOutcome Evaluate(
        FontManager fonts,
        IProperty property,
        object? value,
        CoreSerializerOptions? options,
        out object? acceptedValue
    )
    {
        ArgumentNullException.ThrowIfNull(property);

        if (!IsAssignableValue(property.ValueType, value))
        {
            acceptedValue = value;
            return RejectUnassignable(property.ValueType, value, options);
        }

        return EvaluateValidator(
            fonts,
            property.GetValidator(),
            new ValidationContext(property, null),
            value,
            options,
            out acceptedValue
        );
    }

    private static ValidationOutcome RejectUnassignable(Type targetType, object? value, CoreSerializerOptions? options)
    {
        return ValidationOutcome.Rejected(
            value,
            $"Value is not assignable to {targetType.FullName}.",
            options,
            CreateValueHint(targetType)
        );
    }

    // A FontFamily that is not registered renders as a fallback rather than the requested face,
    // and nothing downstream says so — the frame just comes back in the wrong typeface.
    private static ValidationOutcome? EvaluateFontFamily(
        FontManager fonts,
        object? value,
        CoreSerializerOptions? options
    )
    {
        if (value is not FontFamily family || fonts.IsRegistered(family))
        {
            return null;
        }

        return ValidationOutcome.Warning(
            value,
            $"Font family '{family.Name}' is not installed or is not a typographic family name, so it renders in the fallback face.",
            options,
            "Call list_fonts for installed families and their available weight/style typeface pairs. A subfamily name such as \"Inter 28pt\" is not a family name; use the typographic family (\"Inter\") and choose FontWeight and FontStyle from the same returned typeface entry."
        );
    }

    private static ValidationOutcome EvaluateValidator(
        FontManager fonts,
        IValidator? validator,
        ValidationContext context,
        object? value,
        CoreSerializerOptions? options,
        out object? acceptedValue
    )
    {
        acceptedValue = value;
        if (validator is not null)
        {
            object? coerced = value;
            if (validator.TryCoerce(context, ref coerced))
            {
                acceptedValue = coerced;
                if (!Equals(value, coerced))
                {
                    return ValidationOutcome.Coerced(value, coerced, options);
                }
            }
            else if (validator.Validate(context, value) is { } message)
            {
                return ValidationOutcome.Rejected(value, message, options);
            }
        }

        return EvaluateQuaternion(value, options)
            ?? EvaluateFontFamily(fonts, value, options)
            ?? ValidationOutcome.Ok(value, options);
    }

    private static ValidationOutcome? EvaluateQuaternion(object? value, CoreSerializerOptions? options)
    {
        if (value is not Quaternion q)
        {
            return null;
        }

        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
        {
            return ValidationOutcome.Rejected(
                value,
                "Quaternion components must be finite numbers.",
                options,
                QuaternionValueHint
            );
        }

        if (q.LengthSquared() <= 1e-12f)
        {
            return ValidationOutcome.Rejected(
                value,
                "Quaternion must be non-zero (use '0,0,0,1' for identity rotation).",
                options,
                QuaternionValueHint
            );
        }

        return null;
    }

    internal const string Vector3ValueHint =
        "Use the serialized 'x,y,z' string form (e.g. '0,0,0'). Beutl 3D uses +X right, +Y down, +Z away from the viewer (1 unit = 1 px at z = 0 for a 1080 px render height with the default PerspectiveCamera at '0,0,-935.3074' and Up '0,-1,0'; other render heights scale proportionally).";

    internal const string QuaternionValueHint =
        "Use the serialized 'x,y,z,w' unit quaternion string form (identity is '0,0,0,1') with finite, non-zero components.";

    private static bool IsAssignableValue(Type targetType, object? value)
    {
        if (value is null)
        {
            return !targetType.IsValueType || Nullable.GetUnderlyingType(targetType) is not null;
        }

        return targetType.IsInstanceOfType(value);
    }

    internal static string? CreateValueHint(Type targetType)
    {
        Type type = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (type == typeof(Color))
        {
            return "Use serialized Beutl color values such as '#ffffb34d' or the exact color shape returned by read_document/get_schema; do not use palette names such as 'Amber'.";
        }

        if (type == typeof(Pen))
        {
            return PenValueHint;
        }

        if (typeof(EngineObject).IsAssignableFrom(type))
        {
            return EngineObjectValueHint;
        }

        if (type == typeof(Vector3))
        {
            return Vector3ValueHint;
        }

        if (type == typeof(Quaternion))
        {
            return QuaternionValueHint;
        }

        if (type.IsEnum)
        {
            return $"Use one of the schema enum values for {type.Name}: {string.Join(", ", Enum.GetNames(type))}.";
        }

        return null;
    }
}
