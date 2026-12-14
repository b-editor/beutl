using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;

using Beutl.Animation.Easings;
using Beutl.Converters;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.Utilities;
using Beutl.Validation;

namespace Beutl.Animation;

public partial class KeyFrame : Hierarchical
{
    // Every key frame starts with this one easing, as the CoreProperty's default value was shared.
    private static readonly LinearEasing s_defaultEasing = new();
    // Shared by every key frame, so that none allocates handlers of its own.
    private static readonly EventHandler<PropertyValueChangedEventArgs<Easing>> s_easingChanged =
        static (_, e) => ((KeyFrame)e.Property.GetOwnerObject()!).OnEasingChanged();
    private static readonly EventHandler<PropertyValueChangedEventArgs<MediaTime>> s_keyTimeChanged =
        static (_, e) => ((KeyFrame)e.Property.GetOwnerObject()!).OnKeyTimeChanged();
    private Easing? _lossyFallbackEasing;
    private JsonNode? _lossyFallbackEasingJson;
    private (FallbackReason Reason, string? TypeName, string Message) _lossyEasingFailure;

    protected KeyFrame()
    {
        ScanProperties<KeyFrame>();
        Easing.ValueChanged += s_easingChanged;
        KeyTime.ValueChanged += s_keyTimeChanged;
    }

    // Serialize and Deserialize write and read the easing themselves.
    [NotAutoSerialized]
    [Display(Name = nameof(Strings.Easing), ResourceType = typeof(Strings))]
    public IProperty<Easing> Easing { get; } = Property.CreateValue<Easing>(s_defaultEasing);

    public IProperty<MediaTime> KeyTime { get; } = Property.CreateValue(MediaTime.Zero);

    [NotAutoSerialized]
    internal bool HasLossyEasing => ReferenceEquals(Easing.Value, _lossyFallbackEasing);

    internal JsonNode? LossyEasingJson => HasLossyEasing ? _lossyFallbackEasingJson : null;

    internal (FallbackReason Reason, string? TypeName, string Message)? LossyEasingFailure
        => HasLossyEasing ? _lossyEasingFailure : null;

    private protected virtual void OnEasingChanged()
    {
    }

    private protected virtual void OnKeyTimeChanged()
    {
    }

    public IValidator? Validator { get; set; }

    private static bool TryReadEasingPoint(JsonObject value, string name, float fallback, out float result)
    {
        result = fallback;
        if (!value.TryGetPropertyValue(name, out JsonNode? node)) return true;
        return node is JsonValue number && number.TryGetValue(out result);
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);

        JsonNode? easingNode = context.GetValue<JsonNode>(nameof(Easing));
        if (easingNode is null)
        {
            if (context.Contains(nameof(Easing)))
            {
                UseFallbackEasing(
                    easingNode,
                    FallbackReason.DeserializationFailed,
                    null,
                    "The easing value is null.");
            }
        }
        else if (easingNode is JsonValue easingTypeValue
                 && easingTypeValue.TryGetValue(out string? easingType))
        {
            DeserializeEasingType(easingNode, easingType);
        }
        else if (easingNode is JsonObject easingObject)
        {
            DeserializeEasingObject(easingNode, easingObject);
        }
        else
        {
            UseFallbackEasing(
                easingNode,
                FallbackReason.DeserializationFailed,
                null,
                "The easing value has an unsupported JSON representation.");
        }
    }

    private void DeserializeEasingType(JsonNode easingNode, string easingType)
    {
        Type? type = TypeFormat.ToType(easingType);
        if (type is null)
        {
            UseFallbackEasing(
                easingNode,
                FallbackReason.TypeNotFound,
                easingType,
                $"The easing type '{easingType}' could not be resolved.");
        }
        else if (!IsInstantiableEasingType(type))
        {
            UseFallbackEasing(
                easingNode,
                FallbackReason.DeserializationFailed,
                easingType,
                $"The easing type '{easingType}' cannot be instantiated as an Easing.");
        }
        else
        {
            try
            {
                if (Activator.CreateInstance(type) is Easing easing)
                {
                    Easing.Value = easing;
                }
                else
                {
                    UseFallbackEasing(
                        easingNode,
                        FallbackReason.DeserializationFailed,
                        easingType,
                        $"The easing type '{easingType}' did not create an Easing instance.");
                }
            }
            catch (Exception ex) when (ex is MissingMethodException
                                            or MemberAccessException
                                            or TargetInvocationException
                                            or TypeInitializationException
                                            or NotSupportedException)
            {
                if (ExceptionHelpers.ContainsFatalFailure(ex))
                {
                    if (ex.InnerException is { } inner)
                    {
                        ExceptionDispatchInfo.Capture(inner).Throw();
                    }

                    throw;
                }

                UseFallbackEasing(
                    easingNode,
                    FallbackReason.DeserializationFailed,
                    easingType,
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static bool IsInstantiableEasingType(Type type)
    {
        return EasingJsonConverter.IsConcreteEasingType(type)
            && type.GetConstructor(Type.EmptyTypes) is not null;
    }

    private void DeserializeEasingObject(JsonNode easingNode, JsonObject easingObject)
    {
        if (TryReadSpringEasing(easingObject, out SpringEasing? springEasing))
        {
            Easing.Value = springEasing;
        }
        else if (TryReadSplineEasing(easingObject, out SplineEasing? splineEasing))
        {
            Easing.Value = splineEasing;
        }
        else
        {
            UseFallbackEasing(
                easingNode,
                FallbackReason.DeserializationFailed,
                easingObject.TryGetPropertyValueAsJsonValue("$type", out string? name) ? name : null,
                "The easing object does not contain valid spline control points or spring parameters.");
        }
    }

    private static bool TryReadSpringEasing(JsonObject easingObject, [NotNullWhen(true)] out SpringEasing? easing)
    {
        bool isSpringEncoding = easingObject.TryGetPropertyValue("$type", out JsonNode? typeNode)
            && typeNode is JsonValue typeValue && typeValue.TryGetValue(out string? typeName)
            && TypeFormat.ToType(typeName!) == typeof(SpringEasing);
        if (isSpringEncoding && TryReadEasingPoint(easingObject, nameof(SpringEasing.Mass), SpringEasing.DefaultMass, out float mass)
            && TryReadEasingPoint(easingObject, nameof(SpringEasing.Stiffness), SpringEasing.DefaultStiffness, out float stiffness)
            && TryReadEasingPoint(easingObject, nameof(SpringEasing.Damping), SpringEasing.DefaultDamping, out float damping)
            && TryReadEasingPoint(easingObject, nameof(SpringEasing.InitialVelocity), SpringEasing.DefaultInitialVelocity, out float initialVelocity)
            && float.IsFinite(mass) && mass > 0
            && float.IsFinite(stiffness) && stiffness > 0
            && float.IsFinite(damping) && damping >= 0
            && float.IsFinite(initialVelocity))
        {
            easing = new SpringEasing(mass, stiffness, damping, initialVelocity);
            return true;
        }

        easing = null;
        return false;
    }

    private static bool TryReadSplineEasing(JsonObject easingObject, [NotNullWhen(true)] out SplineEasing? easing)
    {
        bool isSplineEncoding = !easingObject.TryGetPropertyValue("$type", out JsonNode? typeNode)
            || typeNode is JsonValue typeValue && typeValue.TryGetValue(out string? typeName)
            && TypeFormat.ToType(typeName!) == typeof(SplineEasing);
        if (isSplineEncoding && TryReadEasingPoint(easingObject, "X1", 0, out float x1)
            && TryReadEasingPoint(easingObject, "Y1", 0, out float y1)
            && TryReadEasingPoint(easingObject, "X2", 1, out float x2)
            && TryReadEasingPoint(easingObject, "Y2", 1, out float y2)
            && float.IsFinite(y1) && float.IsFinite(y2)
            && x1 is >= 0 and <= 1 && x2 is >= 0 and <= 1)
        {
            easing = new SplineEasing(x1, y1, x2, y2);
            return true;
        }

        easing = null;
        return false;
    }

    private void UseFallbackEasing(
        JsonNode? originalJson,
        FallbackReason reason,
        string? typeName,
        string message)
    {
        DeserializationIncidents.RecordFallback(reason, typeName, message, this);
        _lossyFallbackEasing = new LinearEasing();
        _lossyFallbackEasingJson = originalJson?.DeepClone();
        _lossyEasingFailure = (reason, typeName, message);
        Easing.Value = _lossyFallbackEasing;
    }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        if (HasLossyEasing)
        {
            LossyEasingSerializationCapture.Record();
            context.SetValue(nameof(Easing), _lossyFallbackEasingJson?.DeepClone());
        }
        else if (Easing.Value is SplineEasing splineEasing)
        {
            context.SetValue(nameof(Easing), new JsonObject
            {
                ["X1"] = splineEasing.X1,
                ["Y1"] = splineEasing.Y1,
                ["X2"] = splineEasing.X2,
                ["Y2"] = splineEasing.Y2,
            });
        }
        else if (Easing.Value is SpringEasing springEasing)
        {
            // Like the spline encoding, but the parameters belong to SpringEasing,
            // so the object carries its discriminator for TryReadSpringEasing.
            var springJson = new JsonObject();
            springJson.WriteDiscriminator(typeof(SpringEasing));
            springJson[nameof(SpringEasing.Mass)] = springEasing.Mass;
            springJson[nameof(SpringEasing.Stiffness)] = springEasing.Stiffness;
            springJson[nameof(SpringEasing.Damping)] = springEasing.Damping;
            springJson[nameof(SpringEasing.InitialVelocity)] = springEasing.InitialVelocity;
            context.SetValue(nameof(Easing), springJson);
        }
        else
        {
            context.SetValue(nameof(Easing), TypeFormat.ToString(Easing.Value.GetType()));
        }
    }
}
