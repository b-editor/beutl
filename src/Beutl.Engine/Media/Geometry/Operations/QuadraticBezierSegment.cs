using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;

namespace Beutl.Media;

[Display(Name = nameof(GraphicsStrings.QuadraticBezierSegment), ResourceType = typeof(GraphicsStrings))]
public sealed partial class QuadraticBezierSegment : PathSegment
{
    public QuadraticBezierSegment()
    {
        ScanProperties<QuadraticBezierSegment>();
    }

    public QuadraticBezierSegment(Point controlPoint, Point endPoint)
        : this()
    {
        ControlPoint.Value = controlPoint;
        EndPoint.Value = endPoint;
    }

    [Display(
        Name = nameof(GraphicsStrings.QuadraticBezierSegment_ControlPoint),
        ResourceType = typeof(GraphicsStrings)
    )]
    public IExpressionProperty<Point> ControlPoint { get; } = Property.CreateAnimatable<Point>();

    [Display(Name = nameof(GraphicsStrings.EndPoint), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Point> EndPoint { get; } = Property.CreateAnimatable<Point>();

    public override IExpressionProperty<Point> GetEndPoint()
    {
        return EndPoint;
    }

    public partial class Resource
    {
        public override void ApplyTo(IGeometryContext context)
        {
            context.QuadraticTo(ControlPoint, EndPoint);
        }

        public override Point? GetEndPoint()
        {
            return EndPoint;
        }
    }
}
