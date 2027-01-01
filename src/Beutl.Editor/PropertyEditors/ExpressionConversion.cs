using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;

namespace Beutl.Editor.PropertyEditors;

// The keyframes that are to take the place of a row's expression. Making them can run on any thread, so that those of a long
// element do not hold up the window.
internal abstract class ExpressionConversion
{
    public abstract bool IsLong { get; }

    // False when the expression makes no value at some time, which error then says.
    public abstract bool Make(out string? error);

    // Puts them in place of the expression, unless another one is there by now.
    public abstract void Apply();
}

internal sealed class ExpressionConversion<T>(
    IReadOnlyList<AnimatableProperty<T>> properties, TimeRange range, Rational frameRate, EngineObject? fallbackOwner,
    Action<KeyFrameAnimation<T>[]> replace) : ExpressionConversion
{
    // Up to this many frames it takes less than a tenth of a second.
    private const int ShortFrames = 3000;

    private readonly IExpression<T>?[] _expressions = [.. properties.Select(property => property.Expression)];
    private KeyFrameAnimation<T>[]? _made;

    public override bool IsLong => range.Duration.ToFrame(frameRate, MidpointRounding.ToEven) > ShortFrames;

    public override bool Make(out string? error)
    {
        _made = ExpressionKeyFrames.Make(properties, range, frameRate, fallbackOwner, out error);
        return _made is not null;
    }

    public override void Apply()
    {
        if (_made is { } made && properties.Select(property => property.Expression).SequenceEqual(_expressions))
            replace(made);
    }
}
