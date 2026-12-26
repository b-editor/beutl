using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Serialization;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.StrokeEffect), ResourceType = typeof(GraphicsStrings))]
public partial class StrokeEffect : FilterEffect
{
    public StrokeEffect()
    {
        ScanProperties<StrokeEffect>();
        Pen.Value = new Pen();
    }

    [Display(Name = nameof(GraphicsStrings.Stroke), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Pen?> Pen { get; } = Property.CreateExpression<Pen?>();

    [Display(Name = nameof(GraphicsStrings.Offset), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Point> Offset { get; } = Property.CreateAnimatable(default(Point));

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);

        // The pen's stroke order replaced a Style member, saved as 0 for drawing the stroke over the content and 1
        // for drawing it under. Only its value carries over: the stroke order is not animatable.
        if (
            context is IJsonSerializationContext jsonContext
            && jsonContext.GetNode("Style") is JsonValue style
            && style.TryGetValue(out int value)
            && value == 1
            && Pen.Value is { } pen
        )
        {
            pen.StrokeOrder.Value = StrokeOrder.BelowFill;
        }
    }

    // How far past the outline the output allows a mitered corner to reach, in multiples of what the pen reaches
    // past a straight side. A miter reaches that far at a corner of about 39 degrees and further at a sharper one,
    // up to the pen's miter limit. Allowing for all of it would grow the output, and with it the area that selects
    // the element, by five times the pen's thickness at the default limit, so a sharper corner that points out of
    // the content's bounds is cut where the output ends. A star's 36 degree points lose next to nothing.
    private const float MiterReach = 3;

    private static Rect TransformBounds(
        (Point Offset, Pen.Resource? Pen, TargetAnalysisCache<StrokeOutline> Outlines) data,
        Rect rect
    )
    {
        Rect borderBounds = PenHelper.GetBounds(rect, data.Pen);
        if (data.Pen is { StrokeJoin: StrokeJoin.Miter } pen)
        {
            // GetBounds allows for one reach: the stroke past the outline and a positive pen offset, whose outline
            // is mitered too.
            float straight = PenHelper.GetRealThickness(pen.StrokeAlignment, pen.Thickness) + Math.Max(pen.Offset, 0);
            float reach = pen.MiterLimit > 1 ? Math.Min(pen.MiterLimit, MiterReach) : 1;
            borderBounds = borderBounds.Inflate(straight * (reach - 1));
        }

        // Inflate symmetrically by offset so the source stays centered.
        return borderBounds.Inflate(
            new Thickness(
                Math.Abs(data.Offset.X),
                Math.Abs(data.Offset.Y),
                Math.Abs(data.Offset.X),
                Math.Abs(data.Offset.Y)
            )
        );
    }

    private static void Apply(
        (Point Offset, Pen.Resource? Pen, TargetAnalysisCache<StrokeOutline> Outlines) data,
        CustomFilterEffectContext context
    )
    {
        if (data.Pen is { } pen)
        {
            for (int i = 0; i < context.Targets.Count; i++)
            {
                EffectTarget target = context.Targets[i];
                RenderTarget srcRenderTarget = target.RenderTarget!;
                float w = context.WorkingScale;
                // The stroke follows the outline of the target's alpha. It is traced only for a pen that paints, and not
                // again while the renderer can tell the target holds what it held.
                StrokeOutline? outline =
                    pen.Thickness > 0 ? data.Outlines.GetOrAnalyze(i, context.GetInputIdentity(i), () =>
                        {
                            using Bitmap alpha = srcRenderTarget.SnapshotAlpha();
                            return StrokeOutline.Trace(alpha, w);
                        }) : null;

                // The output grows by whole device pixels, so the content is copied pixel for pixel and stays where
                // it is.
                Rect transformedBounds = CustomFilterEffectContext.GrowToWholePixels(
                    target.Bounds,
                    TransformBounds(data, target.Bounds),
                    w
                );
                var origin = Matrix.CreateTranslation(
                    MathF.Round((target.Bounds.X - transformedBounds.X) * w) / w,
                    MathF.Round((target.Bounds.Y - transformedBounds.Y) * w) / w
                );

                EffectTarget newTarget = context.CreateTarget(transformedBounds, target);
                if (newTarget.IsEmpty)
                {
                    newTarget.Dispose();
                    continue;
                }

                // The content is the fill the stroke outlines, so the pen's stroke order decides which goes on top.
                bool strokeBeneath = PenHelper.DrawsBeneathFill(pen);
                using (ImmediateCanvas newCanvas = context.Open(newTarget))
                using (newCanvas.PushTransform(origin))
                {
                    newCanvas.Clear();
                    if (!strokeBeneath)
                    {
                        target.Draw(newCanvas);
                    }

                    if (outline != null)
                    {
                        using (newCanvas.PushTransform(Matrix.CreateTranslation(data.Offset.X, data.Offset.Y)))
                        {
                            newCanvas.DrawStrokePath(outline.GetStroke(pen), outline.Bounds, pen);
                        }
                    }

                    if (strokeBeneath)
                    {
                        target.Draw(newCanvas);
                    }
                }

                newTarget.ContentBounds = target.ContentBounds is { } content ? TransformBounds(data, content) : null;
                context.Targets[i] = newTarget;
            }

            data.Outlines.Trim(context.Targets.Count);
        }
        else
        {
            data.Outlines.Trim(0);
        }
    }

    public new partial class Resource
    {
        // Lives as long as the resource, so a caption that stays the same is outlined once rather than every frame.
        private readonly TargetAnalysisCache<StrokeOutline> _outlines = new();

        internal TargetAnalysisCache<StrokeOutline> Outlines => _outlines;

        protected override void ApplyTo(FilterEffectContext context)
        {
            context.CustomEffect(
                (Offset, Pen, _outlines),
                Apply,
                TransformBounds,
                CustomFilterEffectOptions.KeepsPlacement | CustomFilterEffectOptions.ReusesWorkForUnchangedInput
            );
        }

        partial void PostDispose(bool disposing) => _outlines.Dispose();
    }
}
