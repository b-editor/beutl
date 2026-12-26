using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.PathFollowEffect), ResourceType = typeof(GraphicsStrings))]
public sealed partial class PathFollowEffect : FilterEffect
{
    public PathFollowEffect()
    {
        ScanProperties<PathFollowEffect>();
        Geometry.Value = new PathGeometry();
    }

    [Display(Name = nameof(GraphicsStrings.PathFollowEffect_Geometry), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Geometry?> Geometry { get; } = Property.CreateExpression<Geometry?>();

    [Display(Name = nameof(GraphicsStrings.PathFollowEffect_Progress), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Progress { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.PathFollowEffect_FollowRotation), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> FollowRotation { get; } = Property.CreateAnimatable(false);

    /// <summary>
    /// Moves each target by the offset along the path, turning it about its own centre to the path's tangent
    /// when the effect follows rotation.
    /// </summary>
    private static void FollowPath(
        (float offsetX, float offsetY, float rotationAngle) data,
        CustomFilterEffectContext effectContext
    )
    {
        effectContext.ForEach(
            (_, target) =>
            {
                var translate = Matrix.CreateTranslation(data.offsetX, data.offsetY);
                Matrix m1,
                    m2;
                if (data.rotationAngle != 0)
                {
                    var center = new Vector(target.Bounds.Width / 2, target.Bounds.Height / 2);
                    var rotate = Matrix.CreateRotation(data.rotationAngle);

                    var offset1 = Matrix.CreateTranslation(center + target.Bounds.Position);
                    var offset2 = Matrix.CreateTranslation(center);
                    m1 = -offset1 * rotate * offset1 * translate;
                    m2 = -offset2 * rotate * offset2 * translate;
                }
                else
                {
                    m1 = m2 = translate;
                }

                return TransformEffect.RedrawTransformed(effectContext, target, target.Bounds.TransformToAABB(m1), m2)
                    ?? target;
            }
        );
    }

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            if (Geometry == null)
                return;

            SKPath skPath = Geometry.GetCachedPath();
            if (skPath.IsEmpty)
                return;

            float progress = Math.Clamp(Progress, 0f, 100f) / 100f;

            using var pathMeasure = new SKPathMeasure(skPath);
            float totalLength = pathMeasure.Length;
            if (totalLength <= 0)
                return;

            float distance = totalLength * progress;

            if (!pathMeasure.GetPositionAndTangent(distance, out SKPoint position, out SKPoint tangent))
                return;

            if (!pathMeasure.GetPosition(0, out SKPoint startPosition))
                return;

            float offsetX = position.X - startPosition.X;
            float offsetY = position.Y - startPosition.Y;

            float rotationAngle = 0f;
            if (FollowRotation)
            {
                rotationAngle = MathF.Atan2(tangent.Y, tangent.X);
            }

            context.CustomEffect((offsetX, offsetY, rotationAngle), FollowPath);
        }
    }
}
