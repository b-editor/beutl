using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Utilities;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.FlatShadow), ResourceType = typeof(GraphicsStrings))]
public partial class FlatShadow : FilterEffect
{
    public FlatShadow()
    {
        ScanProperties<FlatShadow>();
        Brush.Value = new SolidColorBrush(Colors.Gray);
    }

    [Display(Name = nameof(GraphicsStrings.Angle), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Angle { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.FlatShadow_Length), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Length { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Brush), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Brush?> Brush { get; } = Property.CreateExpression<Brush?>();

    [Display(Name = nameof(GraphicsStrings.ShadowOnly), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ShadowOnly { get; } = Property.CreateAnimatable(false);

    private static Rect TransformBounds(
        (
            float Angle,
            float Length,
            Brush.Resource? Brush,
            bool ShadowOnly,
            TargetAnalysisCache<TracedOutline> Outlines
        ) data,
        Rect rect
    )
    {
        float length = data.Length;
        float radian = MathUtilities.Deg2Rad(data.Angle);
        float x = length * MathF.Cos(radian);
        float y = length * MathF.Sin(radian);
        float xAbs = Math.Abs(x);
        float yAbs = Math.Abs(y);

        float width = rect.Width + xAbs;
        float height = rect.Height + yAbs;

        return new Rect(rect.X - (xAbs - x) / 2, rect.Y - (yAbs - y) / 2, width, height);
    }

    private static void Apply(
        (
            float Angle,
            float Length,
            Brush.Resource? Brush,
            bool ShadowOnly,
            TargetAnalysisCache<TracedOutline> Outlines
        ) data,
        CustomFilterEffectContext context
    )
    {
        Brush.Resource? brush = data.Brush;
        float length = data.Length;
        float radian = MathUtilities.Deg2Rad(data.Angle);
        float x1 = MathF.Cos(radian);
        float y1 = MathF.Sin(radian);
        int unit = Math.Sign(length);

        for (int ii = 0; ii < context.Targets.Count; ii++)
        {
            var target = context.Targets[ii];
            // Read before the target is replaced. A target the renderer can tell holds what it held is not traced again.
            object? identity = context.GetInputIdentity(ii);
            // The outline is in device px, so the shadow is extruded in device space.
            float w = context.WorkingScale;
            // The output grows by whole device pixels, so the content is copied pixel for pixel and stays where it is.
            Rect bounds = CustomFilterEffectContext.GrowToWholePixels(
                target.Bounds,
                TransformBounds(data, target.Bounds),
                w
            );
            var contentOffset = new Point(
                MathF.Round((target.Bounds.X - bounds.X) * w),
                MathF.Round((target.Bounds.Y - bounds.Y) * w)
            );
            EffectTarget newTarget = context.CreateTarget(bounds, target);
            if (newTarget.IsEmpty)
            {
                newTarget.Dispose();
                continue;
            }

            float lenAbs = Math.Abs(length) * w;
            SKPath? shadow =
                lenAbs > 0 && float.IsFinite(lenAbs)
                    ? data
                        .Outlines.GetOrAnalyze(ii, identity, () => TracedOutline.Trace(target.RenderTarget!))
                        .GetShadow(x1 * unit, y1 * unit, lenAbs)
                    : null;

            using (var brushPaint = new SKPaint())
            using (ImmediateCanvas newCanvas = context.Open(newTarget))
            {
                newCanvas.Clear();
                // CreateTarget may clamp below w; compensate with Scale(wOut / w).
                float wOut = newTarget.Placement.Scale.Value;

                if (shadow != null)
                {
                    using var paint = new SKPaint
                    {
                        Color = SKColors.White,
                        IsAntialias = true,
                        Style = SKPaintStyle.Fill,
                    };
                    using (newCanvas.PushDeviceSpace())
                    using (w == wOut ? default : newCanvas.PushTransform(Matrix.CreateScale(wOut / w, wOut / w)))
                    using (newCanvas.PushTransform(Matrix.CreateTranslation(contentOffset.X, contentOffset.Y)))
                    {
                        newCanvas.Canvas.DrawPath(shadow, paint);
                    }
                }

                // SrcIn brush at the buffer's real density (wOut), over the bounds of the content's shadow, laid out
                // from their origin by moving the canvas there. The target may hold the content inside the whole
                // pixels it touches.
                Rect shadowBounds = TransformBounds(data, target.ContentBounds ?? target.Bounds)
                    .Translate(new Vector(-bounds.X, -bounds.Y));
                context
                    .CreateBrushConstructor(new Rect(shadowBounds.Size), brush, BlendMode.SrcIn, wOut)
                    .ConfigurePaint(brushPaint);
                using (newCanvas.PushTransform(Matrix.CreateTranslation(shadowBounds.X, shadowBounds.Y)))
                {
                    newCanvas.Canvas.DrawRect(
                        SKRect.Create(
                            -shadowBounds.X,
                            -shadowBounds.Y,
                            newTarget.Bounds.Width,
                            newTarget.Bounds.Height
                        ),
                        brushPaint
                    );
                }

                if (!data.ShadowOnly)
                {
                    using (newCanvas.PushDeviceSpace())
                    using (w == wOut ? default : newCanvas.PushTransform(Matrix.CreateScale(wOut / w, wOut / w)))
                    {
                        newCanvas.DrawRenderTarget(target.RenderTarget!, contentOffset);
                    }
                }
            }

            newTarget.ContentBounds = target.ContentBounds is { } content ? TransformBounds(data, content) : null;
            context.Targets[ii] = newTarget;
        }

        data.Outlines.Trim(context.Targets.Count);
    }

    /// <summary>
    /// The outlines of a target's content in its device px, and the shadow the last angle and length made of them.
    /// </summary>
    /// <remarks>
    /// Tracing reads the target back, which waits for the GPU, so the outlines are kept as long as the target is the one
    /// they were traced from (<see cref="TargetAnalysisCache{T}"/>), and a shadow that changes is made from them again.
    /// </remarks>
    internal sealed class TracedOutline(IReadOnlyList<Point[]> outlines) : IDisposable
    {
        private SKPath? _shadow;
        private (float Dx, float Dy, float Length) _shadowKey;

        public static TracedOutline Trace(RenderTarget source)
        {
            using Bitmap alpha = source.SnapshotAlpha();
            return new TracedOutline(AlphaOutlineTracer.Trace(alpha));
        }

        /// <summary>Gets the shadow along the unit vector (dx, dy) out to <paramref name="length"/> device px.</summary>
        /// <returns>A path this outline owns, valid until the next call with another shadow or until it is disposed.</returns>
        public SKPath GetShadow(float dx, float dy, float length)
        {
            if (_shadow == null || _shadowKey != (dx, dy, length))
            {
                SKPath shadow = CreateShadowPath(outlines, dx, dy, length);
                _shadow?.Dispose();
                _shadow = shadow;
                _shadowKey = (dx, dy, length);
            }

            return _shadow;
        }

        public void Dispose() => _shadow?.Dispose();
    }

    // The region the content covers as it moves along the unit vector (dx, dy) from one device pixel out to length, in
    // the source's device px. One fill draws it, however long the shadow is.
    private static SKPath CreateShadowPath(IReadOnlyList<Point[]> outlines, float dx, float dy, float length)
    {
        // The shadow starts a pixel out, even when it is shorter than that: any nearer, it would show through the
        // content's anti-aliased edge on the side facing away, which a length growing from zero would flash for a frame.
        var origin = new Vector(dx, dy);
        float travel = MathF.Max(length - 1, 0);
        var sweep = new Vector(dx * travel, dy * travel);

        using var builder = new SKPathBuilder();
        foreach (Point[] outline in outlines)
            ContourPaths.AddClosedPolyline(builder, outline, origin);

        // A point the moving content reaches is first reached by an edge that faces the way it moves, so the content at
        // its first position and the strips those edges sweep make up the whole shadow. The non-zero fill unites them.
        foreach (Point[] outline in outlines)
            AddSweptRuns(builder, outline, origin, sweep);

        return builder.Detach();
    }

    // Adds the strip each run of consecutive edges facing the sweep passes over.
    private static void AddSweptRuns(SKPathBuilder builder, Point[] outline, Vector origin, Vector sweep)
    {
        int count = outline.Length;
        // Start after an edge that does not face the sweep, so no run wraps past the end. A closed outline has one, as
        // its edges add up to nothing.
        int first = -1;
        for (int i = 0; i < count; i++)
        {
            if (!Faces(outline[i], outline[(i + 1) % count], sweep))
            {
                first = i + 1;
                break;
            }
        }

        if (first < 0)
            return;

        int k = 0;
        while (k < count)
        {
            int from = first + k;
            while (k < count && Faces(outline[(first + k) % count], outline[(first + k + 1) % count], sweep))
                k++;

            if (first + k > from)
                AddStrip(builder, outline, from, first + k, origin, sweep);

            k++;
        }
    }

    // Outlines run clockwise on screen and holes counter-clockwise, so the content lies to the right of each edge, and
    // an edge faces the sweep when the sweep points to its left.
    private static bool Faces(Point p, Point q, Vector sweep) => (q.X - p.X) * sweep.Y - (q.Y - p.Y) * sweep.X < 0;

    // The strip the outline's points from..to (indices wrapping past the end) pass over. Along a run the points advance
    // across the sweep in one direction, so the strip does not fold over itself, and it runs clockwise on screen like
    // the outlines.
    private static void AddStrip(SKPathBuilder builder, Point[] outline, int from, int to, Vector origin, Vector sweep)
    {
        int count = outline.Length;
        Point p = outline[from % count];
        builder.MoveTo(p.X + origin.X, p.Y + origin.Y);
        for (int i = from; i <= to; i++)
        {
            p = outline[i % count];
            builder.LineTo(p.X + origin.X + sweep.X, p.Y + origin.Y + sweep.Y);
        }

        for (int i = to; i > from; i--)
        {
            p = outline[i % count];
            builder.LineTo(p.X + origin.X, p.Y + origin.Y);
        }

        builder.Close();
    }

    public new partial class Resource
    {
        // Lives as long as the resource, so content that stays the same is traced once rather than every frame.
        private readonly TargetAnalysisCache<TracedOutline> _outlines = new();

        internal TargetAnalysisCache<TracedOutline> Outlines => _outlines;

        protected override void ApplyTo(FilterEffectContext context)
        {
            context.CustomEffect(
                (Angle, Length, Brush, ShadowOnly, _outlines),
                Apply,
                TransformBounds,
                CustomFilterEffectOptions.KeepsPlacement | CustomFilterEffectOptions.ReusesWorkForUnchangedInput
            );
        }

        partial void PostDispose(bool disposing) => _outlines.Dispose();
    }
}
