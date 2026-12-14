using Beutl.Engine;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

/// <summary>
/// Paints an <see cref="SvgDrawable"/>'s recorded picture. The callback redraws the picture itself, so the
/// drawable repaints crisply at any density instead of sampling a rasterization.
/// </summary>
public sealed class SvgRenderNode(SvgDrawable.Resource drawable) : RenderNode
{
    public (SvgDrawable.Resource Resource, int Version)? Drawable { get; private set; } = drawable.Capture();

    public bool Update(SvgDrawable.Resource drawable)
    {
        if (!drawable.Compare(Drawable))
        {
            Drawable = drawable.Capture();
            MarkChanged();
            return true;
        }

        return false;
    }

    public override void Process(RenderNodeContext context)
    {
        if (Drawable is not { } drawableSnapshot)
        {
            return;
        }

        SvgDrawable.Resource drawable = drawableSnapshot.Resource;
        SKPicture? picture = drawable.Picture;
        Size natural = drawable.NaturalSize;
        if (picture is null || natural.Width <= 0 || natural.Height <= 0)
        {
            return;
        }

        Rect bounds = new(default, natural);
        RenderResource<SvgDrawable.Resource> drawableResource = context.Borrow(drawable);

        context.Publish(context.PaintedSource(
            state: drawable,
            draw: static (canvas, fill, pen, state) => canvas.DrawSvg(state),
            fill: null,
            pen: null,
            outputBounds: bounds,
            hitTest: RenderHitTestContract.Custom(HitTest),
            scale: RenderScaleContract.Vector,
            directReplayAtExactIntegerReduction: false,
            supportsDirectDstOut: false,
            resources: [drawableResource],
            supportsDirectOpacity: false));
    }

    private bool HitTest(RenderHitTestContext _, Point point)
    {
        if (Drawable is not { } drawable)
        {
            return false;
        }

        return new Rect(default, drawable.Resource.NaturalSize).ContainsExclusive(point);
    }
}
