using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;

namespace Beutl.ProjectSystem;

/// <summary>Owns a placement input's regular animation and expression state.</summary>
[SuppressResourceClassGeneration]
public sealed partial class SceneParameterAnimation : EngineObject
{
    public SceneParameterAnimation()
    {
        ScanProperties<SceneParameterAnimation>();
    }

    public IProperty<string> ValueKind { get; } = Property.CreateValue(string.Empty);

    public IExpressionProperty<string> Text { get; } = Property.CreateExpression(string.Empty);

    public IExpressionProperty<bool> Boolean { get; } = Property.CreateAnimatable<bool>();

    public IExpressionProperty<int> Int32 { get; } = Property.CreateAnimatable<int>();

    public IExpressionProperty<float> Single { get; } = Property.CreateAnimatable<float>();

    public IExpressionProperty<double> Double { get; } = Property.CreateAnimatable<double>();

    public IExpressionProperty<Color> Color { get; } = Property.CreateAnimatable<Color>();

    public IExpressionProperty<Point> Point { get; } = Property.CreateAnimatable<Point>();

    public IExpressionProperty<Size> Size { get; } = Property.CreateAnimatable<Size>();

    public IExpressionProperty<PixelSize> PixelSize { get; } = Property.CreateAnimatable<PixelSize>();

    public IExpressionProperty<Vector> Vector { get; } = Property.CreateAnimatable<Vector>();

    internal IExpressionProperty? GetInputProperty() => ValueKind.Value switch
    {
        "text" => Text,
        "boolean" => Boolean,
        "int32" => Int32,
        "single" => Single,
        "double" => Double,
        "color" => Color,
        "point" => Point,
        "size" => Size,
        "pixelSize" => PixelSize,
        "vector" => Vector,
        _ => null,
    };

    internal static object? Evaluate(IExpressionProperty property, EvaluationContext context) => property switch
    {
        IExpressionProperty<string> typed => typed.Evaluate(context),
        IExpressionProperty<bool> typed => typed.Evaluate(context),
        IExpressionProperty<int> typed => typed.Evaluate(context),
        IExpressionProperty<float> typed => typed.Evaluate(context),
        IExpressionProperty<double> typed => typed.Evaluate(context),
        IExpressionProperty<Color> typed => typed.Evaluate(context),
        IExpressionProperty<Point> typed => typed.Evaluate(context),
        IExpressionProperty<Size> typed => typed.Evaluate(context),
        IExpressionProperty<PixelSize> typed => typed.Evaluate(context),
        IExpressionProperty<Vector> typed => typed.Evaluate(context),
        _ => property.Value,
    };
}
