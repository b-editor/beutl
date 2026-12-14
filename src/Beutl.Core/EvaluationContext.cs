namespace Beutl;

// The time a property or an expression is evaluated at. CompositionContext and ExpressionContext add the rest.
public class EvaluationContext(MediaTime time)
{
    public MediaTime Time { get; set; } = time;

    // The expression-evaluation state handed to contexts ExpressionGlobals creates while measuring another
    // drawable, so a property or bounds cycle crossing that resource boundary still terminates instead of
    // restarting with an empty stack. Null until an expression evaluation supplies one.
    internal ExpressionEvaluationSharedState? SharedEvaluationState { get; set; }

    internal (CoreObject Owner, MediaTime Start, MediaTime Duration)? PreviewTimeRange { get; init; }

    internal (MediaTime Start, MediaTime Duration)? GetPreviewTimeRange(CoreObject? owner)
        => PreviewTimeRange is { } range && ReferenceEquals(range.Owner, owner)
            ? (range.Start, range.Duration)
            : null;
}
