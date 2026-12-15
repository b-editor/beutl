namespace Beutl;

// The time a property or an expression is evaluated at. CompositionContext and ExpressionContext add the rest.
public class EvaluationContext(MediaTime time)
{
    public MediaTime Time { get; set; } = time;

    // Snapshot for the scene being composed. Keys are the actual model properties, not public names or IDs.
    internal virtual IReadOnlyDictionary<IProperty, object?>? SceneParameterValues { get; set; }

    internal bool TryGetSceneParameterValue<T>(IProperty<T> property, out T value)
    {
        if (SceneParameterValues?.TryGetValue(property, out object? entry) == true)
        {
            if (entry is T typed)
            {
                value = typed;
                return true;
            }
            if (entry is null && default(T) is null)
            {
                value = default!;
                return true;
            }
        }
        value = default!;
        return false;
    }

    internal (CoreObject Owner, MediaTime Start, MediaTime Duration)? PreviewTimeRange { get; init; }

    internal (MediaTime Start, MediaTime Duration)? GetPreviewTimeRange(CoreObject? owner)
        => PreviewTimeRange is { } range && ReferenceEquals(range.Owner, owner)
            ? (range.Start, range.Duration)
            : null;
}
