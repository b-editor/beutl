using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Collections;
using Beutl.Engine;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Documents;

internal sealed partial class DeclarativeDocumentApplier
{
    private void ApplyComponentAnimation(CoreObject target, JsonObject desired)
    {
        JsonObject payload = (JsonObject)desired.DeepClone();
        payload.Remove("Animations");
        payload.Remove("Expressions");
        NormalizeRegisteredPropertyValues(target, payload);
        CoreSerializer.PopulateFromJsonObject(target, target.GetType(), payload, CreateOptions(target));
        ClearAbsentRegisteredObjectProperties(target, desired, payload);
        // Reuse normal track reconciliation so keyframe identities, ordering and validation survive edits.
        ApplyAnimations(target, desired);
        ApplyExpressions(target, desired);
    }

    private void ApplyKeyFrameAnimation(IKeyFrameAnimation animation, JsonObject desired)
    {
        var target = (CoreObject)animation;
        JsonObject payload = (JsonObject)desired.DeepClone();
        payload.Remove(nameof(IKeyFrameAnimation.KeyFrames));
        NormalizeRegisteredPropertyValues(target, payload);

        CoreSerializer.PopulateFromJsonObject(target, target.GetType(), payload, CreateOptions(target));
        ClearAbsentRegisteredObjectProperties(target, desired, payload);

        if (desired.TryGetPropertyValue(nameof(IKeyFrameAnimation.KeyFrames), out JsonNode? keyframesNode))
        {
            ApplyKeyFrameList(
                animation.KeyFrames,
                RequireArrayMember(keyframesNode, nameof(IKeyFrameAnimation.KeyFrames)),
                target
            );
        }
        else
        {
            animation.KeyFrames.Clear();
        }
    }

    private void ApplyKeyFrame(IKeyFrame keyFrame, JsonObject desired)
    {
        // Read the value, easing and time before changing any of them, so a malformed member
        // rejects the keyframe whole instead of leaving the members before it written.
        IProperty? valueProperty = keyFrame is CoreObject keyFrameObject
            ? keyFrameObject.Properties.FirstOrDefault(property => property.Name == nameof(KeyFrame<float>.Value))
            : null;
        JsonNode? valueNode = null;
        bool hasValue =
            valueProperty is not null && desired.TryGetPropertyValue(nameof(KeyFrame<float>.Value), out valueNode);
        object? pendingValue = null;
        if (hasValue)
        {
            pendingValue = valueNode is null
                ? null
                : EnumJsonValueNormalizer.Deserialize(
                    valueNode,
                    valueProperty!.ValueType,
                    CreateOptions((CoreObject)keyFrame)
                );
        }

        Easing? pendingEasing = null;
        if (desired.TryGetPropertyValue(nameof(KeyFrame.Easing), out JsonNode? easingNode) && easingNode is not null)
        {
            JsonObject current = CoreSerializer.SerializeToJsonObject(keyFrame, CreateOptions(keyFrame as CoreObject));
            // Recovered easings retain their original JSON even while evaluating as Linear.
            // A different serialized value is an explicit repair, including a new Linear easing.
            if (!JsonNode.DeepEquals(current[nameof(KeyFrame.Easing)], easingNode))
            {
                pendingEasing = DeserializeEasing(easingNode);
            }
        }

        MediaTime? pendingKeyTime = null;
        if (
            desired.TryGetPropertyValue(nameof(KeyFrame.KeyTime), out JsonNode? keyTimeNode)
            && keyTimeNode is not null
            && !IsUnchangedDocumentTime(keyTimeNode, keyFrame.KeyTime.Value)
        )
        {
            pendingKeyTime = (MediaTime)
                CoreSerializer.DeserializeFromJsonNode(
                    keyTimeNode.DeepClone(),
                    typeof(MediaTime),
                    CreateOptions(keyFrame as CoreObject)
                )!;
        }

        if (keyFrame is CoreObject coreObject)
        {
            ApplyRegisteredProperties(
                coreObject,
                desired,
                new HashSet<string> { nameof(KeyFrame.KeyTime), nameof(KeyFrame.Easing), nameof(KeyFrame<float>.Value) }
            );
        }

        if (hasValue)
        {
            keyFrame.Value = pendingValue;
        }

        if (pendingEasing is not null)
        {
            keyFrame.Easing.Value = pendingEasing;
        }

        if (pendingKeyTime is { } keyTime)
        {
            keyFrame.KeyTime.Value = keyTime;
        }
    }

    private void ApplyAnimations(CoreObject target, JsonObject desired)
    {
        JsonObject? animations = desired.TryGetPropertyValue("Animations", out JsonNode? animationsNode)
            ? RequireObjectMember(animationsNode, "Animations")
            : null;

        if (animations is not null)
        {
            RequireTargetProperties(
                target,
                animations,
                "Animation",
                static property => property is IExpressionProperty { IsAnimatable: true },
                "is not animatable"
            );
        }

        foreach (
            IProperty property in target.Properties.Where(property =>
                property is IExpressionProperty { IsAnimatable: true }
            )
        )
        {
            if (
                animations?.TryGetPropertyValue(property.Name, out JsonNode? node) == true
                && node is JsonObject animationJson
            )
            {
                ApplyAnimation(property, animationJson);
            }
            else
            {
                property.SetKeyFrameAnimation(null);
            }
        }
    }

    private void ApplyAnimation(IProperty property, JsonObject animationJson)
    {
        if (KeyFrameShorthand.IsShorthand(animationJson))
        {
            animationJson = KeyFrameShorthand.Expand(animationJson, property.ValueType);
        }

        HashSet<Guid>? changedValueIds = null;
        IPropertyAnimation? current = property.GetPropertyAnimation();
        if (
            current is CoreObject currentObject
            && IdentityMatches(currentObject, animationJson)
            && TypeMatches(currentObject, animationJson)
        )
        {
            // A merge patch sends the whole document; do not replay unchanged animations, so pre-existing
            // values are not re-validated or coerced.
            JsonObject currentJson = SerializeCurrent(currentObject);
            if (JsonNode.DeepEquals(currentJson, animationJson))
            {
                return;
            }

            changedValueIds = KeyFrameValueChangeDetector.CollectChangedValueIds(currentJson, animationJson);

            if (currentObject is IKeyFrameAnimation currentKeyFrameAnimation)
            {
                // Existing keyframes already carry the owning validator, but their public setter
                // can only supply a default context. Populate the requested fields first, then run
                // the validator once below with the actual owner-property context.
                var validator = currentKeyFrameAnimation.Validator;
                currentKeyFrameAnimation.Validator = null;
                try
                {
                    ApplyCoreObject(currentObject, animationJson);
                }
                finally
                {
                    currentKeyFrameAnimation.Validator = validator;
                }
            }
            else
            {
                ApplyCoreObject(currentObject, animationJson);
                return; // Component tracks were each validated by ApplyAnimation.
            }
        }
        else
        {
            var animation = (IPropertyAnimation)
                CoreSerializer.DeserializeFromJsonObject(
                    NormalizeCoreSerializableJson(animationJson, typeof(IPropertyAnimation)),
                    typeof(IPropertyAnimation),
                    CreateOptions(property.GetOwnerObject())
                );
            if (animation.ValueType != property.ValueType)
            {
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.ValidationRejected,
                        $"Animation value type '{animation.ValueType.FullName}' does not match property '{property.Name}' value type '{property.ValueType.FullName}'.",
                        property.Name
                    )
                );
            }

            // CoreSerializer appends keyframes in JSON order, but GetPreviousAndNextKeyFrame walks collection order.
            if (animation is IKeyFrameAnimation keyFrameAnimation)
            {
                KeyFrameShorthand.SortKeyFramesByKeyTime(keyFrameAnimation.KeyFrames);
            }

            property.SetPropertyAnimation(animation);
        }

        RevalidateKeyFrameValues(property, changedValueIds);
    }

    private void RevalidateKeyFrameValues(IProperty property, IReadOnlySet<Guid>? changedValueIds)
    {
        // A newly deserialized component animation acquires its projected validators on attachment.
        if (property.GetPropertyAnimation() is IComponentAnimation components)
        {
            foreach (IProperty component in components.Components)
            {
                if (component.GetKeyFrameAnimation() is { } track)
                    KeyFrameShorthand.SortKeyFramesByKeyTime(track.KeyFrames);
                RevalidateKeyFrameValues(component, null);
            }
            return;
        }
        if (property.GetKeyFrameAnimation() is not IKeyFrameAnimation animation)
        {
            return;
        }

        CoreSerializerOptions options = CreateOptions(property.GetOwnerObject());
        foreach (IKeyFrame keyFrame in animation.KeyFrames)
        {
            if (changedValueIds is not null && !changedValueIds.Contains(keyFrame.Id.Value))
            {
                continue;
            }

            object? value = keyFrame.Value;
            ValidationOutcome outcome = ValidationEvaluator.Evaluate(
                fonts,
                property,
                value,
                options,
                out object? acceptedValue
            );
            if (outcome.Status == ValidationStatus.Rejected)
            {
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.ValidationRejected,
                        $"Animation value for property '{property.Name}' is invalid: {outcome.Message}",
                        property.Name,
                        outcome.Hint
                    )
                );
            }

            // A newly deserialized animation receives the owning property's validator only when it
            // is attached. Evaluate once with that property's context, then store the accepted value
            // without invoking KeyFrame<T>'s contextless validator path a second time.
            AssignAcceptedKeyFrameValue(keyFrame, acceptedValue);
        }
    }

    private static void AssignAcceptedKeyFrameValue(IKeyFrame keyFrame, object? value)
    {
        if (keyFrame is not KeyFrame concreteKeyFrame)
        {
            keyFrame.Value = value;
            return;
        }

        var validator = concreteKeyFrame.Validator;
        concreteKeyFrame.Validator = null;
        try
        {
            keyFrame.Value = value;
        }
        finally
        {
            concreteKeyFrame.Validator = validator;
        }
    }

    private static void ApplyExpressions(CoreObject target, JsonObject desired)
    {
        JsonObject? expressions = desired.TryGetPropertyValue("Expressions", out JsonNode? expressionsNode)
            ? RequireObjectMember(expressionsNode, "Expressions")
            : null;

        if (expressions is not null)
        {
            RequireTargetProperties(
                target,
                expressions,
                "Expression",
                static property => property is IExpressionProperty,
                "does not support expressions"
            );
        }

        foreach (IExpressionProperty property in target.Properties.OfType<IExpressionProperty>())
        {
            if (expressions?.TryGetPropertyValue(property.Name, out JsonNode? node) == true && node is not null)
            {
                // Reading it again would put a new, equal expression over the one the property has, and record that.
                if (!JsonNode.DeepEquals(property.SerializeExpression(), node))
                {
                    property.DeserializeExpression(node);
                }
            }
            else
            {
                property.Expression = null;
            }
        }
    }

    // Animations and Expressions are both keyed by property name; every key must name an existing
    // property that supports the member kind before any property is reset.
    private static void RequireTargetProperties(
        CoreObject target,
        JsonObject members,
        string memberKind,
        Func<IProperty, bool> isSupported,
        string unsupportedReason
    )
    {
        foreach (string name in members.Select(pair => pair.Key))
        {
            // A base field holds only a value and takes neither.
            IProperty? property = target.Properties.FirstOrDefault(item =>
                item.Name == name && !target.IsBaseField(item)
            );
            if (property is null)
            {
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.ValidationRejected,
                        $"{memberKind} target property '{name}' does not exist on '{target.GetType().FullName}'.",
                        target.Id.Value.ToString()
                    )
                );
            }

            if (!isSupported(property))
            {
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.ValidationRejected,
                        $"Property '{name}' {unsupportedReason}.",
                        target.Id.Value.ToString()
                    )
                );
            }
        }
    }

    private void ApplyKeyFrameList(ICoreList<IKeyFrame> list, JsonArray desired, CoreObject? owner)
    {
        var desiredIds = new HashSet<Guid>();
        // A corrupted project can repeat an Id. Changing a frame's time can move it past its copy,
        // so a list with a repeated Id is searched as it stands.
        var framesById = new Dictionary<Guid, CoreObject>(list.Count);
        bool repeatedId = false;
        foreach (IKeyFrame frame in list)
        {
            if (frame is CoreObject coreObject)
            {
                repeatedId |= !framesById.TryAdd(coreObject.Id.Value, coreObject);
            }
        }

        for (int index = 0; index < desired.Count; index++)
        {
            if (desired[index] is not JsonObject itemJson)
            {
                // Skipping a non-object entry would leave its Id uncollected, so the removal pass
                // below would then delete other existing keyframes — reject instead.
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.ValidationRejected,
                        $"KeyFrames entry at index {index} is not an object.",
                        $"KeyFrames[{index}]",
                        "Each KeyFrames member must be a JSON object with an optional Id; remove null/primitive entries."
                    )
                );
            }

            CoreObject item;
            if (
                CollectionReconciler.TryGetId(itemJson, out Guid id)
                && (repeatedId ? FindById(list, id) : framesById.GetValueOrDefault(id)) is { } existing
            )
            {
                item = existing;
                ApplyCoreObject(existing, itemJson);
            }
            else
            {
                item = (CoreObject)
                    CoreSerializer.DeserializeFromJsonObject(
                        NormalizeCoreSerializableJson(itemJson, typeof(IKeyFrame)),
                        typeof(IKeyFrame),
                        CreateOptions(owner)
                    );
                list.Add((IKeyFrame)item, out _);
                framesById.TryAdd(item.Id.Value, item);
            }

            desiredIds.Add(item.Id.Value);
        }

        for (int index = list.Count - 1; index >= 0; index--)
        {
            if (!desiredIds.Contains(list[index].Id.Value))
            {
                list.RemoveAt(index);
            }
        }

        KeyFrameShorthand.SortKeyFramesByKeyTime(list);
    }

    private static Easing DeserializeEasing(JsonNode node)
    {
        if (node is JsonValue value && value.TryGetValue(out string? typeName))
        {
            Type? type = ResolveEasingType(typeName);
            if (type is not null && Activator.CreateInstance(type) is Easing easing)
            {
                return easing;
            }

            throw new ReconcileException(
                new ToolError(ErrorCode.ValidationRejected, $"Unknown easing type '{typeName}'.")
            );
        }

        if (node is JsonObject obj)
        {
            Type? type = null;
            if (obj.TryGetPropertyValue("$type", out JsonNode? typeNode))
            {
                if (typeNode is not JsonValue typeValue || !typeValue.TryGetValue(out string? discriminator))
                {
                    throw RejectedEasing("Easing $type must be a type name string.");
                }

                type = ResolveEasingType(discriminator);
                if (type is null)
                {
                    throw new ReconcileException(
                        new ToolError(ErrorCode.ValidationRejected, $"Unknown easing type '{discriminator}'.")
                    );
                }
            }

            if (type == typeof(SpringEasing))
            {
                return ReadSpringEasing(obj);
            }

            if (type is null || type == typeof(SplineEasing))
            {
                return ReadSplineEasing(obj);
            }

            if (Activator.CreateInstance(type) is Easing easing)
            {
                foreach (string name in easing.ParameterNames)
                {
                    if (!obj.TryGetPropertyValue(name, out JsonNode? parameter))
                        continue;
                    if (!TryReadFiniteNumber(parameter, out float number) || !easing.TrySetParameter(name, number))
                    {
                        throw RejectedEasing($"Easing parameter '{name}' must be a finite number.");
                    }
                }

                return easing;
            }

            throw new ReconcileException(new ToolError(ErrorCode.ValidationRejected, $"Unknown easing type '{type}'."));
        }

        throw new ReconcileException(
            new ToolError(ErrorCode.ValidationRejected, "Easing must be a type string or spline object.")
        );
    }

    private static SpringEasing ReadSpringEasing(JsonObject obj)
    {
        float mass = ReadSpringParameter(obj, nameof(SpringEasing.Mass), SpringEasing.DefaultMass);
        float stiffness = ReadSpringParameter(obj, nameof(SpringEasing.Stiffness), SpringEasing.DefaultStiffness);
        float damping = ReadSpringParameter(obj, nameof(SpringEasing.Damping), SpringEasing.DefaultDamping);
        float initialVelocity = ReadSpringParameter(
            obj,
            nameof(SpringEasing.InitialVelocity),
            SpringEasing.DefaultInitialVelocity
        );
        if (!SpringEasing.IsValid(mass, stiffness, damping, initialVelocity))
        {
            throw RejectedEasing(
                "Spring easing parameters must be finite numbers with Mass and Stiffness greater than 0 and Damping of 0 or more: "
                    + $"Mass {mass}, Stiffness {stiffness}, Damping {damping}, InitialVelocity {initialVelocity}."
            );
        }

        return new SpringEasing(mass, stiffness, damping, initialVelocity);
    }

    private static float ReadSpringParameter(JsonObject obj, string name, float fallback)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node))
            return fallback;
        if (!TryReadFiniteNumber(node, out float value))
        {
            throw RejectedEasing($"Spring easing parameter '{name}' must be a finite number.");
        }

        return value;
    }

    private static SplineEasing ReadSplineEasing(JsonObject obj)
    {
        float x1 = ReadSplinePoint(obj, "X1", 0);
        float y1 = ReadSplinePoint(obj, "Y1", 0);
        float x2 = ReadSplinePoint(obj, "X2", 1);
        float y2 = ReadSplinePoint(obj, "Y2", 1);
        try
        {
            return new SplineEasing(x1, y1, x2, y2);
        }
        catch (ArgumentException ex)
        {
            throw RejectedEasing($"Spline easing control points are invalid: {ex.Message}");
        }
    }

    private static float ReadSplinePoint(JsonObject obj, string name, float fallback)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node))
            return fallback;
        if (!TryReadFiniteNumber(node, out float value))
        {
            throw RejectedEasing($"Spline easing control point '{name}' must be a finite number.");
        }

        return value;
    }

    private static ReconcileException RejectedEasing(string message) =>
        new(new ToolError(ErrorCode.ValidationRejected, message, nameof(KeyFrame.Easing)));

    // A JSON node keeps the CLR type it was constructed with, so every numeric backing type is tried;
    // text and booleans are not numbers here, whatever a lenient reader might make of them.
    private static bool TryReadFiniteNumber(JsonNode? node, out float result)
    {
        result = default;
        if (node is not JsonValue value)
            return false;
        double number;
        if (value.TryGetValue(out float asFloat))
            number = asFloat;
        else if (value.TryGetValue(out double asDouble))
            number = asDouble;
        else if (value.TryGetValue(out decimal asDecimal))
            number = (double)asDecimal;
        else if (value.TryGetValue(out int asInt))
            number = asInt;
        else if (value.TryGetValue(out long asLong))
            number = asLong;
        else if (
            value.TryGetValue(out System.Text.Json.JsonElement element)
            && element.ValueKind == System.Text.Json.JsonValueKind.Number
            && element.TryGetDouble(out double asElement)
        )
            number = asElement;
        else
            return false;

        if (!double.IsFinite(number) || number is < -float.MaxValue or > float.MaxValue)
            return false;
        result = (float)number;
        return float.IsFinite(result);
    }

    internal static string? ValidateEasingNode(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue(out string? typeName))
        {
            return ResolveEasingType(typeName) is not null ? null : $"Unknown easing type '{typeName}'.";
        }

        if (node is JsonObject obj)
        {
            Type? type = null;
            if (obj.TryGetPropertyValue("$type", out JsonNode? typeNode))
            {
                if (typeNode is not JsonValue typeValue || !typeValue.TryGetValue(out string? discriminator))
                {
                    return "Easing $type must be a type name string.";
                }

                type = ResolveEasingType(discriminator);
                if (type is null)
                {
                    return $"Unknown easing type '{discriminator}'.";
                }
            }

            if (type == typeof(SpringEasing))
            {
                return ValidateSpringEasing(obj);
            }

            if (type is null || type == typeof(SplineEasing))
            {
                return ValidateSplineEasing(obj);
            }

            return null;
        }

        return "Easing must be a type string or spline object.";
    }

    private static string? ValidateSpringEasing(JsonObject obj)
    {
        foreach (
            string name in new[]
            {
                nameof(SpringEasing.Mass),
                nameof(SpringEasing.Stiffness),
                nameof(SpringEasing.Damping),
                nameof(SpringEasing.InitialVelocity),
            }
        )
        {
            if (obj.TryGetPropertyValue(name, out JsonNode? parameter) && !TryReadFiniteNumber(parameter, out _))
            {
                return $"Spring easing parameter '{name}' must be a finite number.";
            }
        }

        float mass = ReadSpringParameterOrDefault(obj, nameof(SpringEasing.Mass), SpringEasing.DefaultMass);
        float stiffness = ReadSpringParameterOrDefault(
            obj,
            nameof(SpringEasing.Stiffness),
            SpringEasing.DefaultStiffness
        );
        float damping = ReadSpringParameterOrDefault(obj, nameof(SpringEasing.Damping), SpringEasing.DefaultDamping);
        float initialVelocity = ReadSpringParameterOrDefault(
            obj,
            nameof(SpringEasing.InitialVelocity),
            SpringEasing.DefaultInitialVelocity
        );
        if (!SpringEasing.IsValid(mass, stiffness, damping, initialVelocity))
        {
            return "Spring easing parameters must be finite numbers with Mass and Stiffness greater than 0 "
                + $"and Damping of 0 or more: Mass {mass}, Stiffness {stiffness}, Damping {damping}, InitialVelocity {initialVelocity}.";
        }

        return null;
    }

    private static float ReadSpringParameterOrDefault(JsonObject obj, string name, float fallback) =>
        obj.TryGetPropertyValue(name, out JsonNode? node) && TryReadFiniteNumber(node, out float value)
            ? value
            : fallback;

    private static string? ValidateSplineEasing(JsonObject obj)
    {
        foreach (string name in new[] { "X1", "Y1", "X2", "Y2" })
        {
            if (obj.TryGetPropertyValue(name, out JsonNode? point) && !TryReadFiniteNumber(point, out _))
            {
                return $"Spline easing control point '{name}' must be a finite number.";
            }
        }

        return null;
    }

    private static Type? ResolveEasingType(string typeName)
    {
        return Type.GetType(typeName)
            ?? typeof(Easing)
                .Assembly.GetTypes()
                .FirstOrDefault(candidate =>
                    candidate.IsAssignableTo(typeof(Easing))
                    && candidate.GetConstructor(Type.EmptyTypes) is not null
                    && IsEasingTypeMatch(candidate, typeName)
                );
    }

    private static bool IsEasingTypeMatch(Type candidate, string typeName)
    {
        return candidate.Name == typeName
            || candidate.FullName == typeName
            || typeName.EndsWith($":{candidate.Name}", StringComparison.Ordinal)
            || typeName.EndsWith($".{candidate.Name}", StringComparison.Ordinal);
    }
}
