namespace Beutl;

// The time a property or an expression is evaluated at. CompositionContext and ExpressionContext add the rest.
public class EvaluationContext(MediaTime time)
{
    public MediaTime Time { get; set; } = time;

    internal virtual ObjectSubstitution? Substitution { get; set; }

    // The clock and substitution of the stand-in that gave each object read during an expression, by reference.
    private Dictionary<object, StandInClock>? _standInClocks;

    // Added to a sample time on the current context to reach the clock of a stand-in object evaluated below it.
    internal MediaTime? StandInTimeOffset { get; set; }

    // Only reference objects that are not strings can be the object a stand-in lookup returns.
    internal static bool IsStandInClockValue(object? value)
        => value is not null && value is not string && !value.GetType().IsValueType;

    internal StandInClock? GetStandInClock(object? value)
        => IsStandInClockValue(value) && _standInClocks is { } clocks
           && clocks.TryGetValue(value!, out StandInClock clock)
            ? clock
            : null;

    internal void SetStandInClock(object value, StandInClock clock)
    {
        _standInClocks ??= new Dictionary<object, StandInClock>(ReferenceEqualityComparer.Instance);
        _standInClocks[value] = clock;
    }

    internal Dictionary<object, StandInClock>? ExchangeStandInClocks(Dictionary<object, StandInClock>? clocks)
    {
        Dictionary<object, StandInClock>? previous = _standInClocks;
        _standInClocks = clocks;
        return previous;
    }

    internal (CoreObject Owner, MediaTime Start, MediaTime Duration)? PreviewTimeRange { get; init; }

    internal (MediaTime Start, MediaTime Duration)? GetPreviewTimeRange(CoreObject? owner)
        => PreviewTimeRange is { } range && ReferenceEquals(range.Owner, owner)
            ? (range.Start, range.Duration)
            : null;
}
