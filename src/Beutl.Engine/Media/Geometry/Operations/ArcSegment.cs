using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;

namespace Beutl.Media;

[Display(Name = nameof(GraphicsStrings.ArcSegment), ResourceType = typeof(GraphicsStrings))]
public sealed partial class ArcSegment : PathSegment
{
    public ArcSegment()
    {
        ScanProperties<ArcSegment>();
    }

    [Display(Name = nameof(GraphicsStrings.Radius), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Size> Radius { get; } = Property.CreateAnimatable<Size>();

    [Display(Name = nameof(GraphicsStrings.ArcSegment_RotationAngle), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<float> RotationAngle { get; } = Property.CreateAnimatable<float>(0);

    [Display(Name = nameof(GraphicsStrings.ArcSegment_IsLargeArc), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> IsLargeArc { get; } = Property.CreateAnimatable<bool>(false);

    [Display(Name = nameof(GraphicsStrings.ArcSegment_SweepClockwise), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> SweepClockwise { get; } = Property.CreateAnimatable<bool>(true);

    [Display(Name = nameof(GraphicsStrings.ArcSegment_Point), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Point> Point { get; } = Property.CreateAnimatable<Point>();

    public override IExpressionProperty<Point> GetEndPoint()
    {
        return Point;
    }

    public partial class Resource
    {
        public override void ApplyTo(IGeometryContext context)
        {
            context.ArcTo(Radius, RotationAngle, IsLargeArc, SweepClockwise, Point);
        }

        public override Point? GetEndPoint()
        {
            return Point;
        }
    }
}
