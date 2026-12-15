using System.Diagnostics.CodeAnalysis;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;

namespace Beutl.ProjectSystem;

public partial class Scene
{
    public IListProperty<SceneParameter> Parameters { get; } = new ListProperty<SceneParameter>();

    public IProperty? ResolveParameterTarget(Guid objectId, string propertyName)
    {
        if (objectId == Guid.Empty || string.IsNullOrWhiteSpace(propertyName)
            || this.FindById(objectId) is not EngineObject obj
            || obj is SceneParameterAnimation
            || obj.FindHierarchicalParent<Element>() is not { } element
            || !ReferenceEquals(element.HierarchicalParent, this))
            return null;

        // Only a property read by a graphical resource can be connected. Timeline and graph topology
        // fields are not read through property evaluation and cannot become a parameter target.
        IProperty? property = obj.GetDisplayProperties().FirstOrDefault(p => p.Name == propertyName);
        return property is IExpressionProperty { IsReference: false }
            && SceneParameterValue.GetKind(property.ValueType) is not null
            && CanEvaluateProperty(obj, property)
            && IsGraphicsTarget(obj, element)
            ? property : null;
    }

    private static bool CanEvaluateProperty(EngineObject owner, IProperty property)
        => property.GetAttributes()?.Any(a => a is SuppressResourceClassGenerationAttribute) != true
           // TextBlock reconciles these directly through context.Get instead of generated resource fields.
           || owner is TextBlock text
           && (ReferenceEquals(property, text.Text) || ReferenceEquals(property, text.Size) || ReferenceEquals(property, text.Spacing));

    private static bool IsGraphicsTarget(EngineObject target, Element element)
    {
        bool foundDrawable = false;
        for (IHierarchical? current = target; current is not null && !ReferenceEquals(current, element);
             current = current.HierarchicalParent)
        {
            if (current is EngineObject { DefinesSceneParameterBoundary: true }) return false;
            foundDrawable |= current is Drawable;
        }
        return foundDrawable;
    }

    public bool TryCreateParameter(Guid objectId, string propertyName, string name,
        [NotNullWhen(true)] out SceneParameter? parameter)
    {
        parameter = null;
        if (string.IsNullOrWhiteSpace(name) || ResolveParameterTarget(objectId, propertyName) is not { } property
            || HasTarget(objectId, propertyName))
            return false;

        // A blank TextBlock may be stored as null, but a public text input always has a string value.
        object? initial = property.Value ?? (property.ValueType == typeof(string) ? string.Empty : null);
        if (!SceneParameterValue.TryEncode(property.ValueType, initial, out string json))
            return false;

        var result = new SceneParameter();
        result.Name.Value = name.Trim();
        result.ValueKind.Value = SceneParameterValue.GetKind(property.ValueType)!;
        result.DefaultJson.Value = json;
        result.Targets.Add(CreateTarget(objectId, propertyName));
        Parameters.Add(result);
        parameter = result;
        return true;
    }

    public bool TryGetParameterType(SceneParameter parameter, [NotNullWhen(true)] out Type? type)
    {
        type = Parameters.Contains(parameter) ? SceneParameterValue.GetValueType(parameter.ValueKind.Value) : null;
        return type is not null;
    }

    public bool TrySetParameterDefault(SceneParameter parameter, string json)
    {
        if (!TryGetParameterType(parameter, out Type? type)
            || !SceneParameterValue.TryDecode(type, json, out object? value)
            || !SceneParameterValue.TryEncode(type, value, out string normalized))
            return false;

        parameter.DefaultJson.Value = normalized;
        return true;
    }

    public bool TryBindParameter(SceneParameter parameter, Guid objectId, string propertyName)
    {
        if (!TryGetParameterType(parameter, out Type? type)
            || ResolveParameterTarget(objectId, propertyName)?.ValueType != type)
            return false;

        if (parameter.Targets.Any(target => Matches(target, objectId, propertyName))) return true;
        if (HasTarget(objectId, propertyName)) return false;

        parameter.Targets.Add(CreateTarget(objectId, propertyName));
        return true;
    }

    public bool UnbindParameter(SceneParameter parameter, Guid objectId, string propertyName)
    {
        if (!Parameters.Contains(parameter)
            || parameter.Targets.FirstOrDefault(target => Matches(target, objectId, propertyName)) is not { } target)
            return false;

        parameter.Targets.Remove(target);
        return true;
    }

    private bool HasTarget(Guid objectId, string propertyName)
        => Parameters.Any(parameter => parameter.Targets.Any(target => Matches(target, objectId, propertyName)));

    private static bool Matches(SceneParameterTarget target, Guid objectId, string propertyName)
        => target.ObjectId.Value == objectId && target.PropertyName.Value == propertyName;

    private static SceneParameterTarget CreateTarget(Guid objectId, string propertyName)
    {
        var target = new SceneParameterTarget();
        target.ObjectId.Value = objectId;
        target.PropertyName.Value = propertyName;
        return target;
    }

    internal IReadOnlyDictionary<IProperty, object?>? CaptureParameterValues(
        SceneDrawable? placement, EvaluationContext? placementContext, out bool timeDependent)
    {
        timeDependent = false;
        if (Parameters.Count == 0) return null;

        var results = new Dictionary<IProperty, object?>(ReferenceEqualityComparer.Instance);
        foreach (SceneParameter parameter in Parameters)
        {
            if (SceneParameterValue.GetValueType(parameter.ValueKind.Value) is not { } type) continue;

            SceneParameterOverride? slot = placement?.FindParameterOverride(Id.Value, parameter.Id.Value);
            object? value;
            if (slot?.Animation.Value is { } animation && animation.GetInputProperty() is { } input
                && input.ValueType == type && placement is not null)
            {
                timeDependent |= input.Expression is not null;
                // Local keyframes follow the placement, including a nested resource evaluated at a held time.
                var range = placementContext?.GetPreviewTimeRange(placement) ?? (placement.Start, placement.Duration);
                var evaluation = new EvaluationContext(placementContext?.Time ?? MediaTime.Zero)
                {
                    PreviewTimeRange = (animation, range.Start, range.Duration),
                    SceneParameterValues = placementContext?.SceneParameterValues,
                };
                value = SceneParameterAnimation.Evaluate(input, evaluation);
                if (!SceneParameterValue.IsValidValue(type, value)
                    && !SceneParameterValue.TryDecode(type, parameter.DefaultJson.Value, out value))
                    continue;
            }
            else if ((slot is null || !SceneParameterValue.TryDecode(type, slot.JsonValue.Value, out value))
                     && !SceneParameterValue.TryDecode(type, parameter.DefaultJson.Value, out value))
            {
                continue;
            }

            foreach (SceneParameterTarget target in parameter.Targets)
            {
                if (ResolveParameterTarget(target.ObjectId.Value, target.PropertyName.Value) is { } property
                    && property.ValueType == type)
                    results.TryAdd(property, value);
            }
        }
        return results.Count == 0 ? null : results;
    }
}
