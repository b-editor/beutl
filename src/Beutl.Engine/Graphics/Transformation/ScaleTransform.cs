using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics.Transformation;

[Display(Name = nameof(GraphicsStrings.Scale), ResourceType = typeof(GraphicsStrings))]
public sealed partial class ScaleTransform : Transform
{
    public ScaleTransform()
    {
        ScanProperties<ScaleTransform>();
    }

    public ScaleTransform(Vector vector, float scale = 100)
        : this()
    {
        Scale.Value = scale;
        ScaleX.Value = vector.X;
        ScaleY.Value = vector.Y;
    }

    public ScaleTransform(float x, float y, float scale = 100)
        : this()
    {
        Scale.Value = scale;
        ScaleX.Value = x;
        ScaleY.Value = y;
    }

    [Display(Name = nameof(GraphicsStrings.Scale), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Scale { get; } = Property.CreateAnimatable(100f);

    [Display(Name = nameof(GraphicsStrings.ScaleTransform_ScaleX), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    [CombinedEditor(
        nameof(ScaleY),
        Name = nameof(GraphicsStrings.ScaleTransform_ScaleXY),
        ResourceType = typeof(GraphicsStrings)
    )]
    public IExpressionProperty<float> ScaleX { get; } = Property.CreateAnimatable(100f);

    [Display(Name = nameof(GraphicsStrings.ScaleTransform_ScaleY), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> ScaleY { get; } = Property.CreateAnimatable(100f);

    public override Matrix CreateMatrix(CompositionContext context)
    {
        float scale = context.Get(Scale) / 100f;
        float scaleX = context.Get(ScaleX) / 100f;
        float scaleY = context.Get(ScaleY) / 100f;
        return Matrix.CreateScale(scale * scaleX, scale * scaleY);
    }
}
