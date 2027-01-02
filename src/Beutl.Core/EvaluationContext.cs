namespace Beutl;

// Per-evaluation property value overrides supplied by an evaluator (such as GraphSnapshot) so concurrent
// evaluations never mutate shared document expressions.
internal interface IPropertyValueOverride
{
    bool TryGetValue<T>(IProperty<T> property, out T value);

    bool IsNodePortSuppressed(IProperty property);

    // Returns an immutable snapshot safe to retain past the current evaluation, or null when empty.
    IPropertyValueOverride? Snapshot();

    bool ContentEquals(IPropertyValueOverride? other);

    static bool AreEquivalent(IPropertyValueOverride? left, IPropertyValueOverride? right)
        => ReferenceEquals(left, right) || (left is not null && left.ContentEquals(right));
}

// The time a property or an expression is evaluated at. CompositionContext and ExpressionContext add the rest.
public class EvaluationContext(MediaTime time)
{
    public MediaTime Time { get; set; } = time;

    internal virtual ObjectSubstitution? Substitution { get; set; }

    internal virtual IPropertyValueOverride? PropertyOverrides { get; set; }

    // The clock and substitution of the stand-in that gave each object read during an expression, by reference.
    private Dictionary<object, StandInClock>? _standInClocks;

    // Added to a sample time on the current context to reach the clock of a stand-in object evaluated below it.
    internal MediaTime? StandInTimeOffset { get; set; }

    // Only reference objects that are not strings can be the object a stand-in lookup returns.
    // Value types have no stand-in clock, so the check stays generic and never boxes them.
    internal static bool IsStandInClockValue<T>(T value)
        => !typeof(T).IsValueType && value is not null && value is not string;

    internal StandInClock? GetStandInClock<T>(T value)
    {
        if (!IsStandInClockValue(value)) return null;
        return _standInClocks is { } clocks && clocks.TryGetValue(value!, out StandInClock clock)
            ? clock
            : null;
    }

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

    // Kept in one reference so a context cloned for each effect does not carry the larger nullable tuple.
    private sealed class PreviewRange(CoreObject owner, MediaTime start, MediaTime duration)
    {
        public CoreObject Owner { get; } = owner;
        public MediaTime Start { get; } = start;
        public MediaTime Duration { get; } = duration;
    }

    private PreviewRange? _previewRange;

    internal (CoreObject Owner, MediaTime Start, MediaTime Duration)? PreviewTimeRange
    {
        get => _previewRange is { } range ? (range.Owner, range.Start, range.Duration) : null;
        init => _previewRange = value is { } range ? new PreviewRange(range.Owner, range.Start, range.Duration) : null;
    }

    internal (MediaTime Start, MediaTime Duration)? GetPreviewTimeRange(CoreObject? owner)
        => _previewRange is { } range && ReferenceEquals(range.Owner, owner)
            ? (range.Start, range.Duration)
            : null;
}
