namespace Beutl;

// The stacks one top-level expression evaluation shares with every nested evaluation it spawns,
// including evaluations reached through a freshly built CompositionContext while measuring a drawable
// for ExpressionGlobals.GetBounds. Sharing is by reference: WithTime clones and resource boundaries
// keep the same instance, so a cycle is seen no matter which context shape carries the evaluation.
internal sealed class ExpressionEvaluationSharedState
{
    public HashSet<IProperty> Properties { get; } = [];

    public HashSet<Guid> BoundsObjects { get; } = [];
}

public class ExpressionContext : EvaluationContext
{
    private readonly ExpressionEvaluationSharedState _sharedState;

    public ExpressionContext(MediaTime time, IProperty currentProperty, PropertyLookup propertyLookup)
        : this(time, currentProperty, propertyLookup, new ExpressionEvaluationSharedState())
    {
    }

    internal ExpressionContext(MediaTime time, IProperty currentProperty, PropertyLookup propertyLookup,
        ExpressionEvaluationSharedState sharedState) : base(time)
    {
        CurrentProperty = currentProperty;
        PropertyLookup = propertyLookup;
        _sharedState = sharedState;
    }

    public IProperty CurrentProperty { get; set; }

    public PropertyLookup PropertyLookup { get; init; }

    // The context that began this evaluation before it became an ExpressionContext (typically the
    // CompositionContext reconciling a resource), retained so bounds measurement can clone its fonts,
    // decoders and conditions at another time instead of measuring with a bare context.
    internal EvaluationContext? OriginContext { get; init; }

    internal ExpressionEvaluationSharedState SharedState => _sharedState;

    public ExpressionContext WithTime(MediaTime time)
    {
        return new ExpressionContext(time, CurrentProperty, PropertyLookup, _sharedState)
        {
            PreviewTimeRange = PreviewTimeRange,
            OriginContext = OriginContext
        };
    }

    public bool TryGetPropertyValue<T>(string path, out T? value)
    {
        return PropertyLookup.TryGetPropertyValue(path, this, out value);
    }

    public bool TryGetPropertyValue<T>(Guid objectId, string propertyName, out T? value)
    {
        return PropertyLookup.TryGetPropertyValue(objectId, propertyName, this, out value);
    }

    public bool IsEvaluating(IProperty property)
    {
        return _sharedState.Properties.Contains(property);
    }

    public void BeginEvaluation(IProperty property)
    {
        _sharedState.Properties.Add(property);
    }

    public void EndEvaluation(IProperty property)
    {
        _sharedState.Properties.Remove(property);
    }

    public bool IsEvaluatingBounds(Guid objectId)
    {
        return _sharedState.BoundsObjects.Contains(objectId);
    }

    // Adds the object while its bounds are being measured. False when it is already being measured
    // further up the same evaluation, i.e. the bounds reference cycles back to it.
    public bool TryBeginBoundsEvaluation(Guid objectId)
    {
        return _sharedState.BoundsObjects.Add(objectId);
    }

    public void EndBoundsEvaluation(Guid objectId)
    {
        _sharedState.BoundsObjects.Remove(objectId);
    }
}
