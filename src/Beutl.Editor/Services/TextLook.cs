using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Media;

namespace Beutl.Editor.Services;

// How a text looks where no tag says something else, as far as the editing of a text in the preview changes it. It is kept to take
// back a change that is a part of an edit, which the history cannot do.
internal sealed class TextLook
{
    private readonly Brush? _fill;
    private readonly Color _color;
    private readonly FontWeight _weight;
    private readonly FontStyle _style;
    private readonly float _size;
    private readonly float[] _sizes;

    public TextLook(TextBlock text)
    {
        _fill = text.Fill.Value;
        _color = _fill is SolidColorBrush solid ? solid.Color.Value : default;
        _weight = text.FontWeight.Value;
        _style = text.FontStyle.Value;
        _size = text.Size.Value;
        _sizes = [.. GetSizeKeys(text).Select(key => key.Value.Value)];
    }

    public bool IsOf(TextBlock text)
    {
        var now = new TextLook(text);
        return ReferenceEquals(_fill, now._fill) && _color == now._color && _weight == now._weight && _style == now._style
            && _size == now._size && _sizes.AsSpan().SequenceEqual(now._sizes);
    }

    public void Restore(TextBlock text)
    {
        if (!ReferenceEquals(text.Fill.Value, _fill)) text.Fill.Value = _fill;
        if (_fill is SolidColorBrush solid && solid.Color.Value != _color) solid.Color.Value = _color;
        if (text.FontWeight.Value != _weight) text.FontWeight.Value = _weight;
        if (text.FontStyle.Value != _style) text.FontStyle.Value = _style;
        if (text.Size.Value != _size) text.Size.Value = _size;
        foreach ((KeyFrame<float> key, float size) in GetSizeKeys(text).Zip(_sizes))
        {
            if (key.Value.Value != size) key.Value.Value = size;
        }
    }

    // Each of these says whether the text could take it. One that follows something, or moves, is left as it is.
    public static bool TrySetColor(TextBlock text, Color color)
    {
        if (text.Fill.HasExpression) return false;

        if (text.Fill.Value is not SolidColorBrush solid)
            text.Fill.Value = new SolidColorBrush(color);
        else if (IsPlain(solid.Color))
            solid.Color.Value = color;
        else
            return false;
        return true;
    }

    public static bool TrySetWeight(TextBlock text, FontWeight weight) => TrySet(text.FontWeight, weight);

    public static bool TrySetStyle(TextBlock text, FontStyle style) => TrySet(text.FontStyle, style);

    // A size that moves changes all of its way.
    public static bool TryScaleSize(TextBlock text, Func<float, float> scale)
    {
        if (text.Size.HasExpression) return false;

        KeyFrame<float>[] keys = [.. GetSizeKeys(text)];
        if (keys.Length == 0) return TrySet(text.Size, scale(text.Size.Value));

        foreach (KeyFrame<float> key in keys) key.Value.Value = scale(key.Value.Value);
        return true;
    }

    // Null for a fill of more than one color.
    public static Color? GetColor(TextBlock text, CompositionContext context)
        => text.Fill.Evaluate(context) is SolidColorBrush solid ? solid.Color.Evaluate(context) : null;

    private static bool TrySet<T>(IExpressionProperty<T> property, T value)
    {
        if (!IsPlain(property)) return false;

        property.Value = value;
        return true;
    }

    private static bool IsPlain<T>(IExpressionProperty<T> property) => !property.HasExpression && property.GetPropertyAnimation() is null;

    private static IEnumerable<KeyFrame<float>> GetSizeKeys(TextBlock text)
        => (text.Size.GetPropertyAnimation() as KeyFrameAnimation<float>)?.KeyFrames.OfType<KeyFrame<float>>() ?? [];
}
