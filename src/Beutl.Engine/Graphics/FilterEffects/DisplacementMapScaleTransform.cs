using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.Scale), ResourceType = typeof(GraphicsStrings))]
public partial class DisplacementMapScaleTransform : DisplacementMapTransform
{
    public DisplacementMapScaleTransform()
    {
        ScanProperties<DisplacementMapScaleTransform>();
    }

    [Display(Name = nameof(GraphicsStrings.Scale), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Scale { get; } = Property.CreateAnimatable<float>(100);

    [Display(Name = nameof(GraphicsStrings.ScaleTransform_ScaleX), ResourceType = typeof(GraphicsStrings))]
    [CombinedEditor(nameof(ScaleY), Name = nameof(GraphicsStrings.ScaleTransform_ScaleXY), ResourceType = typeof(GraphicsStrings), IsSeparatedByDefault = true)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> ScaleX { get; } = Property.CreateAnimatable<float>(100);

    [Display(Name = nameof(GraphicsStrings.ScaleTransform_ScaleY), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> ScaleY { get; } = Property.CreateAnimatable<float>(100);

    [Display(Name = nameof(GraphicsStrings.CenterX), ResourceType = typeof(GraphicsStrings))]
    [CombinedEditor(nameof(CenterY), Name = nameof(GraphicsStrings.Center), ResourceType = typeof(GraphicsStrings), IsSeparatedByDefault = true)]
    public IExpressionProperty<float> CenterX { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.CenterY), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> CenterY { get; } = Property.CreateAnimatable<float>();

    public partial class Resource
    {
        public override void ApplyTo(
            Brush.Resource displacementMap, GradientSpreadMethod spreadMethod,
            DisplacementMapChannel channel, bool signed, FilterEffectContext context)
        {
            var scale = new Vector2(
                Scale * ScaleX / 10000,
                Scale * ScaleY / 10000);
            ApplyCore(
                context,
                displacementMap,
                spreadMethod,
                channel,
                signed,
                DrawableMapTransformKind.Scale,
                scale,
                angle: 0,
                center: new Vector2(CenterX, CenterY));
        }
    }
}
