using Beutl.Graphics.Rendering;
using Beutl.Media;

namespace Beutl.Graphics.Transitions;

/// <summary>
/// One frame of a clip boundary transition: the evaluated content of both sides, how far the transition
/// has played, and the drawing steps the built-in transitions are made of.
/// </summary>
/// <remarks>
/// A transition draws itself by overriding <see cref="ClipTransition.Resource.Draw"/> and drawing
/// <see cref="From"/> and <see cref="To"/> into <see cref="Graphics"/>, either through the steps here or
/// directly.
/// </remarks>
public readonly struct ClipTransitionContext
{
    // A wipe edge of zero width still gets a one-unit ramp so it stays antialiased.
    private const float WipeEdgeWidth = 1;

    // An iris mask stays opaque to this fraction of its radius and ramps to clear at the rim, which keeps
    // the rim antialiased without softening it much as the circle grows.
    internal const float IrisSolidFraction = 0.995f;

    // How far a cross zoom magnifies: the outgoing clip zooms in to this scale and the incoming clip
    // settles from it.
    internal const float ZoomScale = 2;

    private readonly GraphicsContext2D graphics;
    private readonly IReadOnlyList<Drawable.Resource> from;
    private readonly IReadOnlyList<Drawable.Resource> to;
    private readonly float progress;

    internal ClipTransitionContext(
        GraphicsContext2D graphics,
        IReadOnlyList<Drawable.Resource> from,
        IReadOnlyList<Drawable.Resource> to,
        float progress
    )
    {
        this.graphics = graphics;
        this.from = from;
        this.to = to;
        this.progress = progress;
    }

    /// <summary>The context the transition draws into, covering the whole frame.</summary>
    public GraphicsContext2D Graphics => graphics;

    /// <summary>The outgoing side's drawables, bottom first; empty when nothing comes before.</summary>
    /// <remarks>
    /// Between two elements that both draw a backdrop, each side starts with the layers beneath the boundary as
    /// they are at that side's time, and those layers are not drawn beneath the transition.
    /// </remarks>
    public IReadOnlyList<Drawable.Resource> From => from;

    /// <summary>The incoming side's drawables, bottom first; empty when nothing comes after.</summary>
    /// <remarks>Between two backdrops it starts with the layers beneath, as <see cref="From"/> does.</remarks>
    public IReadOnlyList<Drawable.Resource> To => to;

    /// <summary>How far the transition has played, from 0 to 1, after its easing.</summary>
    public float Progress => progress;

    public static Vector GetDirection(ClipTransitionDirection direction)
    {
        return direction switch
        {
            ClipTransitionDirection.RightToLeft => new Vector(-1, 0),
            ClipTransitionDirection.TopToBottom => new Vector(0, 1),
            ClipTransitionDirection.BottomToTop => new Vector(0, -1),
            _ => new Vector(1, 0),
        };
    }

    public void DrawCrossDissolve()
    {
        DrawWeighted(1 - progress, progress);
    }

    // Summing premultiplied colour keeps two opaque clips opaque whenever the weights add up to one;
    // drawing one over the other would let the layers beneath show through the middle.
    public void DrawWeighted(float fromWeight, float toWeight)
    {
        using (PushIsolation())
        {
            DrawSide(from, fromWeight, BlendMode.SrcOver);
            DrawSide(to, toWeight, BlendMode.Plus);
        }
    }

    // The outgoing clip gives way to the fill over the first half and the fill to the incoming clip over
    // the second; without a fill the layers beneath show through at the midpoint, unless the sides are two
    // backdrops holding those layers themselves.
    public void DrawThrough(Brush.Resource? fill)
    {
        bool firstHalf = progress < 0.5f;
        float clipWeight = firstHalf ? 1 - (progress * 2) : (progress * 2) - 1;

        using (PushIsolation())
        {
            DrawSide(firstHalf ? from : to, clipWeight, BlendMode.SrcOver);

            if (fill != null && clipWeight < 1)
            {
                using (graphics.PushBlendMode(BlendMode.Plus))
                using (graphics.PushOpacity(1 - clipWeight))
                {
                    graphics.DrawRectangle(new Rect(graphics.Size), fill, null);
                }
            }
        }
    }

    // The mask ramps across a square the width of the edge, centred on it, and pads outside it: behind
    // the edge it is opaque and ahead of it clear. The edge starts with its ramp ahead of the frame and
    // ends with it behind.
    public void DrawWipe(Brush.Resource mask, ClipTransitionDirection direction)
    {
        var bounds = new Rect(graphics.Size);
        Vector vector = GetDirection(direction);
        float extent = MathF.Abs(bounds.Width * vector.X) + MathF.Abs(bounds.Height * vector.Y);
        Point center = bounds.Center + vector * ((progress - 0.5f) * (extent + WipeEdgeWidth));
        DrawMasked(
            mask,
            new Rect(center.X - WipeEdgeWidth / 2, center.Y - WipeEdgeWidth / 2, WipeEdgeWidth, WipeEdgeWidth)
        );
    }

    // Opening reveals the incoming side inside a growing disc; closing reveals it outside a shrinking disc.
    public void DrawIris(Brush.Resource mask) => DrawIris(mask, close: false);

    public void DrawIris(Brush.Resource mask, bool close)
    {
        if (DrawSettledSide())
            return;

        var bounds = new Rect(graphics.Size);
        float halfDiagonal = MathF.Sqrt((bounds.Width * bounds.Width) + (bounds.Height * bounds.Height)) / 2;
        float radius = (close ? 1 - progress : progress) * (halfDiagonal + 1) / IrisSolidFraction;
        Point center = bounds.Center;
        DrawMasked(mask, new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2), close);
    }

    // The incoming clip shows inside a band through the centre of the frame that widens until it fills
    // the frame, and the outgoing clip outside it.
    public void DrawSplit(ClipTransitionOrientation orientation)
    {
        var bounds = new Rect(graphics.Size);
        Rect band =
            orientation == ClipTransitionOrientation.Vertical
                ? new Rect(
                    bounds.X,
                    bounds.Center.Y - (bounds.Height * progress / 2),
                    bounds.Width,
                    bounds.Height * progress
                )
                : new Rect(
                    bounds.Center.X - (bounds.Width * progress / 2),
                    bounds.Y,
                    bounds.Width * progress,
                    bounds.Height
                );

        using (PushIsolation())
        {
            if (from.Count > 0)
            {
                using (graphics.PushClip(band, ClipOperation.Difference))
                {
                    DrawClip(from);
                }
            }

            if (to.Count > 0)
            {
                using (graphics.PushBlendMode(BlendMode.Plus))
                using (graphics.PushClip(band))
                {
                    DrawClip(to);
                }
            }
        }
    }

    // Both clips move together, the incoming one entering the frame as the outgoing one leaves it.
    public void DrawPush(ClipTransitionDirection direction)
    {
        Vector travel = GetTravel(direction);
        using (PushIsolation())
        {
            DrawPicture(from, Matrix.CreateTranslation(travel * progress), 1, BlendMode.SrcOver);
            DrawPicture(to, Matrix.CreateTranslation(travel * (progress - 1)), 1, BlendMode.Plus);
        }
    }

    // The incoming clip enters the frame over the outgoing clip, which stays where it is.
    public void DrawSlide(ClipTransitionDirection direction)
    {
        Vector travel = GetTravel(direction);
        using (PushIsolation())
        {
            DrawSide(from, 1, BlendMode.SrcOver);
            DrawPicture(to, Matrix.CreateTranslation(travel * (progress - 1)), 1, BlendMode.SrcOver);
        }
    }

    // Both sides dissolve around the centre, using reciprocal scales when zooming out.
    public void DrawZoom() => DrawZoom(zoomOut: false);

    public void DrawZoom(bool zoomOut) => DrawZoom(zoomOut, GradientSpreadMethod.Decal);

    public void DrawZoom(bool zoomOut, GradientSpreadMethod tileMode)
    {
        float scale = zoomOut ? 1 / ZoomScale : ZoomScale;
        using (PushIsolation())
        {
            DrawZoomSide(from, 1 + ((scale - 1) * progress), 1 - progress, BlendMode.SrcOver, tileMode);
            DrawZoomSide(to, scale - ((scale - 1) * progress), progress, BlendMode.Plus, tileMode);
        }
    }

    private void DrawZoomSide(
        IReadOnlyList<Drawable.Resource> drawables,
        float scale,
        float weight,
        BlendMode blendMode,
        GradientSpreadMethod tileMode
    )
    {
        // Keep the vector path when no pixels outside the frame are needed.
        if (tileMode == GradientSpreadMethod.Decal || scale >= 1)
            DrawPicture(drawables, ScaleAboutCenter(scale), weight, blendMode);
        else
            StylizedTransitionRenderer.DrawZoomSide(this, drawables, scale, weight, blendMode, tileMode);
    }

    // The incoming clip shows where the mask is opaque and the outgoing clip where it is clear; the two
    // are summed, so along a soft edge they still add up to the whole frame.
    private void DrawMasked(Brush.Resource mask, Rect maskBounds, bool invert = false)
    {
        using (PushIsolation())
        {
            if (from.Count > 0)
            {
                using (graphics.PushOpacityMask(mask, maskBounds, invert: !invert))
                {
                    DrawClip(from);
                }
            }

            if (to.Count > 0)
            {
                using (graphics.PushBlendMode(BlendMode.Plus))
                using (graphics.PushOpacityMask(mask, maskBounds, invert: invert))
                {
                    DrawClip(to);
                }
            }
        }
    }

    /// <summary>
    /// Reveals the incoming side inside <paramref name="clip"/> and the outgoing side outside it.
    /// Complementary clips keep both sides opaque along their shared antialiased edge.
    /// </summary>
    public void DrawClipped(Geometry.Resource clip)
    {
        using (PushIsolation())
        {
            if (from.Count > 0)
            {
                using (graphics.PushClip(clip, ClipOperation.Difference))
                {
                    DrawClip(from);
                }
            }

            if (to.Count > 0)
            {
                using (graphics.PushBlendMode(BlendMode.Plus))
                using (graphics.PushClip(clip))
                {
                    DrawClip(to);
                }
            }
        }
    }

    // The distance a clip moves to cross the frame in direction.
    private Vector GetTravel(ClipTransitionDirection direction)
    {
        Vector vector = GetDirection(direction);
        return vector * (MathF.Abs(graphics.Size.Width * vector.X) + MathF.Abs(graphics.Size.Height * vector.Y));
    }

    private Matrix ScaleAboutCenter(float scale)
    {
        Point center = new Rect(graphics.Size).Center;
        return Matrix.CreateTranslation(-center.X, -center.Y)
            * Matrix.CreateScale(scale, scale)
            * Matrix.CreateTranslation(center.X, center.Y);
    }

    // Draws a clip transformed as a picture: what lies outside the frame stays out of it as it moves.
    private void DrawPicture(
        IReadOnlyList<Drawable.Resource> drawables,
        Matrix transform,
        float weight,
        BlendMode blendMode
    )
    {
        if (drawables.Count == 0 || weight <= 0)
            return;

        using (graphics.PushBlendMode(blendMode))
        using (graphics.PushOpacity(Math.Min(weight, 1)))
        using (graphics.PushTransform(transform))
        using (graphics.PushClip(new Rect(graphics.Size)))
        {
            DrawClip(drawables);
        }
    }

    private void DrawSide(IReadOnlyList<Drawable.Resource> drawables, float weight, BlendMode blendMode)
    {
        if (drawables.Count == 0 || weight <= 0)
            return;

        using (graphics.PushBlendMode(blendMode))
        using (graphics.PushOpacity(Math.Min(weight, 1)))
        {
            DrawClip(drawables);
        }
    }

    // At either end the transition has settled on one side, which is drawn on its own. Returns whether it did.
    internal bool DrawSettledSide()
    {
        if (progress <= 0 || progress >= 1)
        {
            DrawClip(progress <= 0 ? from : to);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Draws one side as a single group, so an opacity, mask or blend mode pushed around it applies to the
    /// side as a whole rather than to each of its drawables.
    /// </summary>
    public void DrawClip(IReadOnlyList<Drawable.Resource> drawables)
    {
        // Unlike the two sides, the drawables of one side do make up each other's backdrop.
        using (ContentIsolationRenderNode.Push(graphics))
        {
            foreach (Drawable.Resource drawable in drawables)
            {
                graphics.DrawDrawable(drawable);
            }
        }
    }

    /// <summary>
    /// Composites everything drawn inside it into its own layer first, so a <see cref="BlendMode.Plus"/>
    /// blend combines the two sides with each other and not with the layers beneath.
    /// </summary>
    /// <remarks>
    /// What is drawn inside it stays out of the backdrop of what is drawn after it there, so an adjustment
    /// clip on one side processes the layers beneath the boundary rather than the other side.
    /// </remarks>
    public PushedState PushIsolation() => ContentIsolationRenderNode.Push(graphics, contributesToBackdrop: false);
}
