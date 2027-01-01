using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Services;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.Erode), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Erode : FilterEffect, IHasInitialValues
{
    public Erode()
    {
        ScanProperties<Erode>();
    }

    [Display(Name = nameof(GraphicsStrings.Erode_RadiusX), ResourceType = typeof(GraphicsStrings))]
    [CombinedEditor(nameof(RadiusY), Name = nameof(GraphicsStrings.Radius), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> RadiusX { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Erode_RadiusY), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> RadiusY { get; } = Property.CreateAnimatable<float>();

    void IHasInitialValues.SetInitialValues()
    {
        RadiusX.Value = 5;
        RadiusY.Value = 5;
    }

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            context.Erode(RadiusX, RadiusY);
        }
    }
}
