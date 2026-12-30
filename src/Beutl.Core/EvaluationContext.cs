namespace Beutl;

// The time a property or an expression is evaluated at. CompositionContext and ExpressionContext add the rest.
public class EvaluationContext(MediaTime time)
{
    public MediaTime Time { get; set; } = time;

    internal virtual ObjectSubstitution? Substitution { get; set; }

    // Set while evaluating a property whose object came from a stand-in: the clock and substitution that stand-in ended on.
    internal StandInClock? StandInClock { get; set; }

    // Added to a sample time on the current context to reach the clock of a stand-in object evaluated below it.
    internal MediaTime? StandInTimeOffset { get; set; }

    internal (CoreObject Owner, MediaTime Start, MediaTime Duration)? PreviewTimeRange { get; init; }

    internal (MediaTime Start, MediaTime Duration)? GetPreviewTimeRange(CoreObject? owner)
        => PreviewTimeRange is { } range && ReferenceEquals(range.Owner, owner)
            ? (range.Start, range.Duration)
            : null;
}
