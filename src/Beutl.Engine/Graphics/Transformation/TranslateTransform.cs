using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics.Transformation;

[Display(Name = nameof(GraphicsStrings.TranslateTransform), ResourceType = typeof(GraphicsStrings))]
public sealed partial class TranslateTransform : Transform
{
    public TranslateTransform()
    {
        ScanProperties<TranslateTransform>();
    }

    public TranslateTransform(float x, float y) : this()
    {
        X.Value = x;
        Y.Value = y;
    }

    public TranslateTransform(Vector vector) : this()
    {
        X.Value = vector.X;
        Y.Value = vector.Y;
    }

    public TranslateTransform(Point point) : this()
    {
        X.Value = point.X;
        Y.Value = point.Y;
    }

    [Display(Name = nameof(GraphicsStrings.TranslateTransform_X), ResourceType = typeof(GraphicsStrings))]
    [CombinedEditor(nameof(Y), Name = nameof(GraphicsStrings.Position), ResourceType = typeof(GraphicsStrings), IsSeparatedByDefault = true)]
    public IExpressionProperty<float> X { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.TranslateTransform_Y), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Y { get; } = Property.CreateAnimatable(0f);

    public override Matrix CreateMatrix(CompositionContext context)
    {
        float x = context.Get(X);
        float y = context.Get(Y);
        return Matrix.CreateTranslation(x, y);
    }
}
