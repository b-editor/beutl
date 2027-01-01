using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using Beutl.Services;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.InnerShadow), ResourceType = typeof(GraphicsStrings))]
public partial class InnerShadow : FilterEffect, IHasInitialValues
{
    public InnerShadow()
    {
        ScanProperties<InnerShadow>();
    }

    [Display(Name = nameof(GraphicsStrings.Position), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Point> Position { get; } = Property.CreateAnimatable(new Point());

    [Display(Name = nameof(GraphicsStrings.Sigma), ResourceType = typeof(GraphicsStrings))]
    [Range(typeof(Size), "0,0", "max,max")]
    public IExpressionProperty<Size> Sigma { get; } = Property.CreateAnimatable(Size.Empty);

    [Display(Name = nameof(GraphicsStrings.Color), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> Color { get; } = Property.CreateAnimatable(Colors.White);

    [Display(Name = nameof(GraphicsStrings.ShadowOnly), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ShadowOnly { get; } = Property.CreateAnimatable(false);

    void IHasInitialValues.SetInitialValues()
    {
        Position.Value = new Point(8, 8);
        Sigma.Value = new Size(6, 6);
        Color.Value = Media.Color.FromArgb(0x99, 0, 0, 0);
    }

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            if (ShadowOnly)
            {
                context.InnerShadowOnly(Position, Sigma, Color);
            }
            else
            {
                context.InnerShadow(Position, Sigma, Color);
            }
        }
    }
}
