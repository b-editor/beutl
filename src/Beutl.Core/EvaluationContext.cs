namespace Beutl;

// The time a property or an expression is evaluated at. CompositionContext and ExpressionContext add the rest.
public class EvaluationContext(MediaTime time)
{
    public MediaTime Time { get; set; } = time;

    // Effective scene parameter values for this evaluation, by parameter name. Null while no
    // scene scope applies; expressions read them through GetProp.
    public IReadOnlyDictionary<string, object?>? ParameterValues { get; set; }

    // Effective values bound to a property of an object in the scene being evaluated, by
    // (object id, property name). A property evaluated in this context returns the bound
    // value instead of its own, so the object itself is never mutated.
    public IReadOnlyDictionary<(Guid ObjectId, string PropertyName), object?>? PropertyOverrides { get; set; }

    internal (CoreObject Owner, MediaTime Start, MediaTime Duration)? PreviewTimeRange { get; init; }

    internal (MediaTime Start, MediaTime Duration)? GetPreviewTimeRange(CoreObject? owner)
        => PreviewTimeRange is { } range && ReferenceEquals(range.Owner, owner)
            ? (range.Start, range.Duration)
            : null;
}
