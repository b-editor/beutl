using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;

namespace Beutl.Media;

[Display(Name = nameof(GraphicsStrings.EllipseGeometry), ResourceType = typeof(GraphicsStrings))]
public sealed partial class EllipseGeometry : Geometry
{
    public EllipseGeometry()
    {
        ScanProperties<EllipseGeometry>();
    }

    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings), IsSeparatedByDefault = true)]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable<float>();

    public partial class Resource
    {
        public override void ApplyTo(IGeometryContext context)
        {
            float width = Width;
            float height = Height;
            if (float.IsInfinity(width))
                width = 0;

            if (float.IsInfinity(height))
                height = 0;

            float radiusX = width / 2;
            float radiusY = height / 2;
            var radius = new Size(radiusX, radiusY);

            context.MoveTo(new Point(radiusX, 0));
            context.ArcTo(radius, 0, true, false, new Point(radiusX, height));
            context.ArcTo(radius, 0, true, false, new Point(radiusX, 0));
            context.Close();
        }
    }
}
