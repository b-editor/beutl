using System.Diagnostics.CodeAnalysis;

namespace Beutl;

public class PropertyLookup(ICoreObject root)
{
    private readonly ICoreObject _root = root ?? throw new ArgumentNullException(nameof(root));
    private readonly IHierarchical? _anchor;

    // The lookup of a property's expression, which resolves ids within anchor's scene first.
    internal PropertyLookup(ICoreObject root, IHierarchical? anchor) : this(root)
    {
        _anchor = anchor;
    }

    public ICoreObject? FindById(Guid id)
    {
        return _anchor is null ? _root.FindById(id) : ReferenceScope.Find(_anchor, id, _root);
    }

    // Whether target lives in the same ProjectItem as this lookup's anchor (so no local same-ID object can shadow it).
    internal bool IsInLocalScope(ICoreObject target)
    {
        if (_anchor is null)
            return true;

        ProjectItem? anchorItem = _anchor.FindHierarchicalParent<ProjectItem>(includeSelf: true);
        if (anchorItem is null)
            return true;

        ProjectItem? targetItem = (target as IHierarchical)?.FindHierarchicalParent<ProjectItem>(includeSelf: true);
        return ReferenceEquals(anchorItem, targetItem);
    }

    // Splits a path as expressions write it: the object's Id, a dot and the property's name.
    internal static bool TryParsePath(string path, out Guid objectId, [NotNullWhen(true)] out string? propertyName)
    {
        objectId = default;
        propertyName = null;

        int dotIndex = path.IndexOf('.');
        if (dotIndex < 0)
            return false;

        if (!Guid.TryParse(path.AsSpan(0, dotIndex), out objectId))
            return false;

        propertyName = path[(dotIndex + 1)..];
        return true;
    }

    // The property of owner that a path names, whose case does not count.
    internal static IProperty? FindProperty(CoreObject owner, string propertyName)
    {
        IReadOnlyList<IProperty> properties = owner.Properties;
        for (int i = 0; i < properties.Count; i++)
        {
            IProperty property = properties[i];
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return property;
            }
        }

        return null;
    }

    public bool TryGetPropertyValue<T>(string path, ExpressionContext context, out T? value)
    {
        value = default;
        return TryParsePath(path, out Guid objectId, out string? propertyName)
            && TryGetPropertyValue(objectId, propertyName, context, out value);
    }

    public bool TryGetPropertyValue<T>(Guid id, string propertyName, ExpressionContext context, out T? value)
    {
        if (TryReadStandIn(id, propertyName, context, out value))
            return true;

        if (FindById(id) is not CoreObject coreObject)
            return false;

        return TryReadValue(FindProperty(coreObject, propertyName), context, out value);
    }

    // What an expression gets that refers to a property that another one stands in for, or false when none does.
    internal static bool TryReadStandIn<T>(Guid id, string propertyName, EvaluationContext context, out T? value)
    {
        if (context.Substitution is { } substitution && substitution.FindStandIn(id, propertyName) is { } property)
        {
            var standInContext = new EvaluationContext(context.Time + substitution.TimeOffset)
            {
                Substitution = substitution.Outer,
                PropertyOverrides = context.PropertyOverrides,
            };
            if (!TryReadValue(property, standInContext, out value))
                return false;

            if (EvaluationContext.IsStandInClockValue(value))
            {
                StandInClock clock = standInContext.GetStandInClock(value)
                    ?? new StandInClock(standInContext.Time, standInContext.Substitution);
                context.SetStandInClock(value!, clock);
            }
            return true;
        }

        value = default;
        return false;
    }

    // What an expression gets that refers to property, or false when it holds another type.
    internal static bool TryReadValue<T>(IProperty? property, EvaluationContext context, out T? value)
    {
        if (property is IProperty<T> typedProperty)
        {
            value = typedProperty is IExpressionProperty<T> expressionProperty
                ? expressionProperty.Evaluate(context)
                : typedProperty.Value;
            return true;
        }

        // Expressions saved before #2885 read times as TimeSpan.
        if (typeof(T) == typeof(TimeSpan) && property is IProperty<MediaTime> timeProperty)
        {
            MediaTime time = timeProperty is IExpressionProperty<MediaTime> expressionTime
                ? expressionTime.Evaluate(context)
                : timeProperty.Value;
            value = (T)(object)time.ToTimeSpan();
            return true;
        }

        value = default;
        return false;
    }
}
