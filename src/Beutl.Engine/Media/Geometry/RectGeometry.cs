using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;

namespace Beutl.Media;

[Display(Name = nameof(GraphicsStrings.RectGeometry), ResourceType = typeof(GraphicsStrings))]
public sealed partial class RectGeometry : Geometry
{
    public RectGeometry()
    {
        ScanProperties<RectGeometry>();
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

            context.MoveTo(new Point(0, 0));
            context.LineTo(new Point(width, 0));
            context.LineTo(new Point(width, height));
            context.LineTo(new Point(0, height));
            context.LineTo(new Point(0, 0));
            context.Close();
        }
    }
}
