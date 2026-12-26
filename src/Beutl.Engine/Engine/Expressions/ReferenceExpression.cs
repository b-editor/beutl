using System.Diagnostics.CodeAnalysis;

namespace Beutl.Engine.Expressions;

public sealed class ReferenceExpression<T> : IReplacingExpression<T>, IReferenceExpression, IObjectCachingExpression
{
    private ICoreObject? _cachedObject;
    private IProperty? _cachedProperty;
    private PropertyLookup? _cachedLookup;
    private bool _cachedInLocalScope;

    public ReferenceExpression(Guid objectId)
    {
        ObjectId = objectId;
        PropertyPath = string.Empty;
    }

    public ReferenceExpression(Guid objectId, string? propertyPath)
    {
        ObjectId = objectId;
        PropertyPath = propertyPath ?? string.Empty;
    }

    public Guid ObjectId { get; }

    public string PropertyPath { get; }

    public bool HasPropertyPath => !string.IsNullOrEmpty(PropertyPath);

    public IExpression<T>? Replaced { get; private init; }

    public IReferenceExpression? Rebind(Guid objectId)
    {
        return new ReferenceExpression<T>(objectId, PropertyPath) { Replaced = Replaced };
    }

    IExpression<T> IReplacingExpression<T>.WithReplaced(IExpression<T>? replaced)
        => new ReferenceExpression<T>(ObjectId, PropertyPath) { Replaced = replaced };

    ICoreObject? IObjectCachingExpression.CachedObject => _cachedObject;

    void IObjectCachingExpression.ForgetCachedObject()
    {
        _cachedObject = null;
        _cachedProperty = null;
        _cachedLookup = null;
        _cachedInLocalScope = false;
    }

    public string ExpressionString =>
        HasPropertyPath ? $"{ObjectId}.{PropertyPath}" : ObjectId.ToString();

    public T Evaluate(ExpressionContext context)
    {
        // キャッシュの有効性チェック
        // HierarchicalRootがnullになった場合（オブジェクトがシーンから削除された場合など）、
        // または別シーンのオブジェクトを参照している場合（自シーンに同一IDのオブジェクトが追加され得る）や
        // PropertyLookupスコープが変わった場合は再検索する。
        if (_cachedObject is not null)
        {
            if ((_cachedObject is IHierarchical hierarchical && hierarchical.HierarchicalRoot == null)
                || !_cachedInLocalScope
                || !ReferenceEquals(_cachedLookup, context.PropertyLookup))
            {
                _cachedObject = null;
                _cachedProperty = null;
                _cachedLookup = null;
                _cachedInLocalScope = false;
            }
        }

        if (_cachedObject == null)
        {
            _cachedObject = context.PropertyLookup.FindById(ObjectId);
            _cachedProperty = null;
            _cachedLookup = context.PropertyLookup;
            _cachedInLocalScope = _cachedObject is not null && context.PropertyLookup.IsInLocalScope(_cachedObject);
        }

        if (_cachedObject == null)
            return default!;

        if (HasPropertyPath)
        {
            if (_cachedObject is CoreObject coreObject)
            {
                IProperty? property = _cachedProperty;
                if (property == null)
                {
                    IReadOnlyList<IProperty> properties = coreObject.Properties;
                    for (int i = 0; i < properties.Count; i++)
                    {
                        IProperty candidate = properties[i];
                        if (string.Equals(candidate.Name, PropertyPath, StringComparison.OrdinalIgnoreCase))
                        {
                            property = candidate;
                            _cachedProperty = candidate;
                            break;
                        }
                    }
                }

                if (property is IProperty<T> typedProperty)
                {
                    return typedProperty is IExpressionProperty<T> expressionProperty
                        ? expressionProperty.Evaluate(context)
                        : typedProperty.Value;
                }

                // Expressions saved before #2885 read times as TimeSpan.
                if (typeof(T) == typeof(TimeSpan) && property is IProperty<MediaTime> timeProperty)
                {
                    MediaTime time = timeProperty is IExpressionProperty<MediaTime> expressionTime
                        ? expressionTime.Evaluate(context)
                        : timeProperty.Value;
                    return (T)(object)time.ToTimeSpan();
                }
            }
            return default!;
        }
        else
        {
            if (_cachedObject is T typedObject)
            {
                return typedObject;
            }
            return default!;
        }
    }

    public bool Validate([NotNullWhen(false)] out string? error)
    {
        // 参照式は常に有効（実行時にオブジェクトが見つからない可能性はあるが、式自体は有効）
        error = null;
        return true;
    }

    public override string ToString() => ExpressionString;
}
