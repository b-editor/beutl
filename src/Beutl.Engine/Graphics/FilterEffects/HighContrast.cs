using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.HighContrast), ResourceType = typeof(GraphicsStrings))]
public sealed partial class HighContrast : FilterEffect
{
    public HighContrast()
    {
        ScanProperties<HighContrast>();
    }

    [Display(Name = nameof(GraphicsStrings.HighContrast_Grayscale), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Grayscale { get; } = Property.CreateAnimatable(false);

    [Display(Name = nameof(GraphicsStrings.HighContrast_InvertStyle), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<HighContrastInvertStyle> InvertStyle { get; } =
        Property.CreateAnimatable(HighContrastInvertStyle.NoInvert);

    [Display(Name = nameof(GraphicsStrings.HighContrast_Contrast), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Contrast { get; } = Property.CreateAnimatable<float>();

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            context.HighContrast(Grayscale, InvertStyle, Contrast / 100f);
        }
    }
}
