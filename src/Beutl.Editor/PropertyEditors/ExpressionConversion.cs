using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.PropertyEditors;

// The keyframes that are to take the place of a row's expression. Making them can run on any thread, so that those of a long
// element do not hold up the window.
internal abstract class ExpressionConversion
{
    // Up to this many frames it takes less than a tenth of a second.
    public const int ShortFrames = 3000;

    public abstract long Frames { get; }

    public abstract bool IsOfSameExpression(ExpressionConversion other);

    // False when the expression makes no value at some time, which error then says.
    public abstract bool Make(out string? error);

    // Puts what made has made in place of the expression, which is the same one.
    public abstract void ApplyAs(ExpressionConversion made);
}

internal sealed class ExpressionConversion<T>(
    IReadOnlyList<AnimatableProperty<T>> properties, Element? element, TimeRange range, Rational frameRate, EngineObject? fallbackOwner,
    Action<KeyFrameAnimation<T>[]> replace) : ExpressionConversion
{
    private readonly IExpression<T>?[] _expressions = [.. properties.Select(property => property.Expression)];
    private KeyFrameAnimation<T>[]? _made;

    private IReadOnlyList<AnimatableProperty<T>> Properties => properties;

    public override long Frames => (long)range.Duration.ToFrame(frameRate, MidpointRounding.ToEven);

    public override bool IsOfSameExpression(ExpressionConversion other)
        => other is ExpressionConversion<T> conversion && conversion.Properties.SequenceEqual(properties)
            && conversion._expressions.SequenceEqual(_expressions);

    public override bool Make(out string? error)
    {
        TimeRange played = ExpressionKeyFrames.FindPlayedRange(properties[0], element, range, frameRate);
        _made = ExpressionKeyFrames.Make(properties, played, frameRate, fallbackOwner, out error);
        return _made is not null;
    }

    public override void ApplyAs(ExpressionConversion made)
    {
        if (made is ExpressionConversion<T> { _made: { } animations }) replace(animations);
    }
}
