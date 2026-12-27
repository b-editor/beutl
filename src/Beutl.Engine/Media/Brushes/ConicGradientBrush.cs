using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;

namespace Beutl.Media;

/// <summary>
/// Paints an area with a swept circular gradient.
/// </summary>
[Display(Name = nameof(GraphicsStrings.ConicGradientBrush), ResourceType = typeof(GraphicsStrings))]
public sealed partial class ConicGradientBrush : GradientBrush
{
    public ConicGradientBrush()
    {
        ScanProperties<ConicGradientBrush>();
    }

    /// <summary>
    /// Gets or sets the center point of the gradient.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.ConicGradientBrush_Center), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<RelativePoint> Center { get; } = Property.CreateAnimatable(RelativePoint.Center);

    /// <summary>
    /// Gets or sets the angle of the start and end of the sweep, measured from above the center point.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Angle), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<float> Angle { get; } = Property.CreateAnimatable(0f);
}
