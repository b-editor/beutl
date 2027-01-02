using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.Clipping), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Clipping : FilterEffect
{
    public Clipping()
    {
        ScanProperties<Clipping>();
    }

    [Display(Name = nameof(GraphicsStrings.Clipping_Left), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Left { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Clipping_Top), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Top { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Clipping_Right), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Right { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Clipping_Bottom), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Bottom { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Clipping_AutoCenter), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> AutoCenter { get; } = Property.CreateAnimatable(false);

    [Display(Name = nameof(GraphicsStrings.Clipping_AutoClip), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> AutoClip { get; } = Property.CreateAnimatable(false);

    private static Rect TransformBounds(
        (Thickness thickness, bool autoCenter, bool autoClip, TargetAnalysisCache<Thickness> edges) data,
        Rect rect)
    {
        if (data.autoClip) return Rect.Invalid;

        var result = rect.Deflate(data.thickness).Normalize();
        if (data.autoCenter)
        {
            result = rect.CenterRect(result);
        }

        return result;
    }

    private static Thickness FindRectAndReturnThickness(Bitmap bitmap)
    {
        int x0 = bitmap.Width;
        int y0 = bitmap.Height;
        int x1 = 0;
        int y1 = 0;

        for (int y = 0; y < bitmap.Height; y++)
        {
            var row = bitmap.GetRow(y);
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (row[x] != 0)
                {
                    if (x0 > x) x0 = x;
                    if (y0 > y) y0 = y;
                    if (x1 < x) x1 = x;
                    if (y1 < y) y1 = y;
                }
            }
        }

        return new Thickness(x0, y0, bitmap.Width - x1 - 1, bitmap.Height - y1 - 1);
    }

    private static void Apply(
        (Thickness thickness, bool autoCenter, bool autoClip, TargetAnalysisCache<Thickness> edges) data,
        CustomFilterEffectContext context)
    {
        Thickness originalThickness = data.thickness;
        bool autoCenter = data.autoCenter;
        // A target may be removed, so what each one holds is read before any of them is.
        int count = context.Targets.Count;
        object?[]? identities = data.autoClip ? context.GetInputIdentities() : null;

        for (int i = 0, original = 0; i < context.Targets.Count; i++, original++)
        {
            Thickness thickness = originalThickness;
            var target = context.Targets[i];
            float w = context.WorkingScale;
            if (target.CompleteBounds is { } complete && ReadsInPlace(originalThickness, autoCenter, data.autoClip))
            {
                if (!TryClipPart(context, i, target, complete, thickness, w))
                    i--;
                continue;
            }

            if (identities != null)
            {
                // Detected in device px, and not again while the renderer can tell the target holds what it held.
                Thickness detected = data.edges.GetOrAnalyze(original, identities[original], () =>
                {
                    using Bitmap bitmap = target.RenderTarget!.SnapshotAlpha();
                    return FindRectAndReturnThickness(bitmap);
                });
                thickness += new Thickness(detected.Left / w, detected.Top / w, detected.Right / w, detected.Bottom / w);
            }

            Rect originalRect = target.Bounds.WithX(0).WithY(0);
            Rect clipRect = originalRect.Deflate(thickness).Normalize();
            Rect intersect = originalRect.Intersect(clipRect);

            if (intersect.IsEmpty || clipRect.Width == 0 || clipRect.Height == 0)
            {
                context.Targets.RemoveAt(i);
                i--;
            }
            else
            {
                float pointX = MathF.CopySign(MathF.Ceiling(thickness.Left) - thickness.Left, thickness.Left);
                float pointY = MathF.CopySign(MathF.Ceiling(thickness.Top) - thickness.Top, thickness.Top);

                var newBounds = clipRect
                    .WithX(target.Bounds.X + thickness.Left - pointX)
                    .WithY(target.Bounds.Y + thickness.Top - pointY);
                if (thickness.Left > 0)
                {
                    newBounds = newBounds.WithX(target.Bounds.X + ToWholePixel(thickness.Left, w));
                    pointX = 0;
                }

                if (thickness.Top > 0)
                {
                    newBounds = newBounds.WithY(target.Bounds.Y + ToWholePixel(thickness.Top, w));
                    pointY = 0;
                }

                Rect targetBounds = autoCenter
                    ? originalRect.CenterRect(clipRect).Translate(target.Bounds.Position)
                    : newBounds;
                EffectTarget newTarget = context.CreateTarget(targetBounds, target);
                if (newTarget.IsEmpty)
                {
                    newTarget.Dispose();
                    continue;
                }

                // Crop offset and source blit are device px; enter device space.
                using (ImmediateCanvas newCanvas = context.Open(newTarget))
                using (newCanvas.PushDeviceSpace())
                using (newCanvas.PushTransform(Matrix.CreateTranslation(pointX * w, pointY * w)))
                {
                    newCanvas.Clear();
                    newCanvas.DrawRenderTarget(target.RenderTarget!,
                        new((target.Bounds.X - newBounds.X) * w, (target.Bounds.Y - newBounds.Y) * w));
                }

                context.Targets[i] = newTarget;
            }
        }

        data.edges.Trim(data.autoClip ? count : 0);
    }

    /// <summary>
    /// Clips a target that holds only the part of a value the request needs, as the whole value would be clipped: the
    /// margins are counted from the edges of the value, not from those of the part.
    /// </summary>
    /// <returns><see langword="false"/> when nothing of the value is left and the target was removed.</returns>
    private static bool TryClipPart(
        CustomFilterEffectContext context, int index, EffectTarget part, Rect complete, Thickness thickness, float w)
    {
        // The flush laid the part on whole pixels when it knows where the content lies in it. The whole value would have
        // been laid on the same pixels.
        Rect laidOut = complete;
        if (part.ContentBounds is not null)
        {
            Vector offset = part.Allocation.DeviceGridOffset;
            laidOut = CustomFilterEffectContext.DeviceBufferBounds(complete.Translate(offset), w)
                .ToRect(w)
                .Translate(-offset);
        }

        Size size = laidOut.Size.Deflate(thickness);
        if (size.Width == 0 || size.Height == 0)
        {
            context.Targets.RemoveAt(index);
            return false;
        }

        var clipped = new Rect(
            new Point(laidOut.X + ToWholePixel(thickness.Left, w), laidOut.Y + ToWholePixel(thickness.Top, w)),
            size);
        Rect bounds = clipped.Intersect(part.Bounds);
        bool holdsContent = bounds.Width > 0 && bounds.Height > 0;
        if (!holdsContent)
        {
            // The part lies in the margins. It still stands for the rest of the value, so a clear corner replaces it.
            bounds = new Rect(
                clipped.Position, new Size(MathF.Min(1 / w, clipped.Width), MathF.Min(1 / w, clipped.Height)));
        }

        EffectTarget newTarget = context.CreateTarget(bounds, part);
        if (newTarget.IsEmpty)
        {
            newTarget.Dispose();
            return true;
        }

        using (ImmediateCanvas canvas = context.Open(newTarget))
        using (canvas.PushDeviceSpace())
        {
            canvas.Clear();
            if (holdsContent)
            {
                canvas.DrawRenderTarget(part.RenderTarget!, new Point(
                    MathF.Round((part.Bounds.X - bounds.X) * w), MathF.Round((part.Bounds.Y - bounds.Y) * w)));
            }
        }

        // An edge the clipping leaves alone goes back to the content's own, as the executor puts the whole value's back.
        Rect restored = new FilterEffectExecutor.AlignedPlacement([new(complete, laidOut)]).Restore(clipped);
        if (restored != clipped)
            newTarget.ContentBounds = bounds.Intersect(restored);
        newTarget.CompleteBounds = restored;
        newTarget.HasOwnCompleteBounds = true;
        context.Targets[index] = newTarget;
        return true;
    }

    // Whether clipping moves nothing and only takes away, so that each pixel it draws is the one it reads.
    private static bool ReadsInPlace(Thickness thickness, bool autoCenter, bool autoClip)
        => !autoCenter && !autoClip
           && thickness is { Left: >= 0, Top: >= 0, Right: >= 0, Bottom: >= 0 };

    // The start of the device pixel that a cut falls in. A margin counted in device pixels can come back from logical units
    // just under the whole number it was, and is still that pixel.
    private static float ToWholePixel(float cut, float w)
        => CustomFilterEffectContext.StartPastRounding((int)MathF.Floor(cut * w), cut, w) / w;

    public new partial class Resource
    {
        // How far in from each side of each target its content starts, in the target's device px. Lives as long as
        // the resource, so content that stays the same is measured once rather than every frame.
        private readonly TargetAnalysisCache<Thickness> _edges = new();

        internal TargetAnalysisCache<Thickness> Edges => _edges;

        protected override void ApplyTo(FilterEffectContext context)
        {
            var thickness = new Thickness(Left, Top, Right, Bottom);
            // Cropping in whole device pixels moves nothing, so the content stays where it is drawn without the
            // effect. Centring the result moves it. Only clipping to the content measures it, and so keeps work.
            CustomFilterEffectOptions options = AutoCenter
                ? CustomFilterEffectOptions.None
                : CustomFilterEffectOptions.KeepsPlacement;
            if (AutoClip)
                options |= CustomFilterEffectOptions.ReusesWorkForUnchangedInput;

            // Content can reach far past the frame, as particles that fell out of it do. Clipping in place asks for no more
            // of it than the frame shows, and a pixel for rounding.
            context.CustomEffect((thickness, AutoCenter, AutoClip, _edges), Apply, TransformBounds, options,
                ReadsInPlace(thickness, AutoCenter, AutoClip) ? static (_, output) => output.Inflate(1) : null);
        }

        partial void PostDispose(bool disposing) => _edges.Dispose();
    }
}
