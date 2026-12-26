using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Source;

namespace Beutl.Graphics.Rendering;

public sealed class ImageSourceRenderNode(ImageSource.Resource source, Brush.Resource? fill, Pen.Resource? pen)
    : BrushRenderNode(fill, pen)
{
    public (ImageSource.Resource Resource, int Version)? Source { get; private set; } = source.Capture();

    public Rect Bounds { get; private set; } = PenHelper.GetBounds(new Rect(default, source.FrameSize.ToSize(1)), pen);

    public bool Update(ImageSource.Resource source, Brush.Resource? fill, Pen.Resource? pen)
    {
        bool changed = Update(fill, pen);
        if (!source.Compare(Source))
        {
            Source = source.Capture();
            changed = true;
        }

        if (changed && Source.HasValue)
        {
            Bounds = PenHelper.GetBounds(new Rect(default, Source.Value.Resource.FrameSize.ToSize(1)), Pen?.Resource);
        }

        if (changed)
        {
            MarkChanged();
        }

        return changed;
    }

    public override void Process(RenderNodeContext context)
    {
        if (Source is not { } sourceSnapshot)
            return;

        Rect bounds = Bounds;
        if (bounds.Width == 0 || bounds.Height == 0)
            return;

        ImageSource.Resource source = sourceSnapshot.Resource;
        Brush.Resource? fill = Fill?.Resource;
        Pen.Resource? pen = Pen?.Resource;
        RenderResource<ImageSource.Resource> sourceResource = context.Borrow(source);
        // An SVG is painted again at any density, and its shapes can overlap each other.
        bool isDrawing = source.Picture != null;

        context.Publish(
            context.PaintedSource(
                state: source,
                draw: static (canvas, fill, pen, state) => canvas.DrawImageSource(state, fill, pen),
                fill: fill,
                pen: pen,
                outputBounds: bounds,
                hitTest: RenderHitTestContract.Custom(HitTest),
                scale: isDrawing ? RenderScaleContract.Vector : RenderScaleContract.Custom(static _ => 1f),
                directReplayAtExactIntegerReduction: !isDrawing,
                supportsDirectDstOut: !isDrawing,
                resources: [sourceResource],
                supportsDirectOpacity: !isDrawing
            )
        );
    }

    private bool HitTest(RenderHitTestContext _, Point point)
    {
        if (Source is not { } source)
            return false;
        Rect fillBounds = new(default, source.Resource.FrameSize.ToSize(1));
        return PenHelper.HitTestFramedContent(fillBounds, Fill?.Resource is not null, Pen?.Resource, point);
    }
}
