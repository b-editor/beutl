using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using SkiaSharp;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The area 2D drawables cover on the canvas they are laid out on, traced from a render of them: filter effects, masks,
/// images and video included.
/// </summary>
/// <remarks>
/// What the drawables draw is rendered at one pixel per canvas unit, also past the canvas's edges, whatever the density
/// of the scene, so a preview and an export build the same solid. Only a render longer than
/// <see cref="MaxTraceSize"/> pixels or larger than <see cref="MaxTracePixels"/> is scaled down to fit, by a scale
/// that follows from its size alone. <see cref="AlphaOutlineTracer"/> outlines the render where its pixels are half
/// covered, between pixel centres, so a slanted side or a curve comes out smooth rather than in steps.
/// </remarks>
internal static class TracedArea
{
    // Islands and holes smaller than this, in square canvas units, as of four units by four, are specks of noise in the
    // alpha, such as grain or a fringe a key left, rather than parts of the shape. Each would be extruded with walls and
    // a bevel of its own.
    internal const float MinArea = 16;

    // The longest side, in pixels, of the render that is traced. Desktop GPUs and SwiftShader attach a target this long;
    // a device that attaches less, which Vulkan allows down to 4096, traces within its own limit, so there alone the
    // scale differs rather than the layout failing.
    internal const int MaxTraceSize = 8192;

    // The most pixels of the render that is traced, as of 4096 by 4096. Drawables far past the canvas would otherwise
    // ask for a render that takes seconds to read back and trace. Like MaxTraceSize, a constant keeps one machine
    // tracing at the scale another does.
    internal const int MaxTracePixels = 4096 * 4096;

    /// <summary>
    /// Renders <paramref name="drawables"/> on a canvas of <paramref name="canvasSize"/>, as a 2D scene of that size
    /// draws them, and traces the area their pixels cover.
    /// </summary>
    /// <remarks>
    /// The render is read back, which waits for the GPU on the render thread; elsewhere it is rastered on the CPU.
    /// </remarks>
    /// <returns>
    /// The area as one path in canvas coordinates, filled by the non-zero rule, which the caller disposes.
    /// </returns>
    public static PaintedPaths CollectPaths(IReadOnlyList<Drawable.Resource> drawables, Size canvasSize)
    {
        using var root = new ContainerRenderNode();
        using (var context = new GraphicsContext2D(root, canvasSize, 1f))
        {
            foreach (Drawable.Resource drawable in drawables)
            {
                context.DrawDrawable(drawable);
            }
        }

        (RenderNodeRenderer measured, RenderNodeRenderRequest request, Rect bounds) = Measure(root, canvasSize);
        using RenderNodeRenderer renderer = measured;
        if (!float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height))
            bounds = bounds.Intersect(new Rect(canvasSize));

        if (bounds.IsInvalid || !(bounds.Width > 0) || !(bounds.Height > 0))
            return new PaintedPaths();

        int maxSize = Math.Min(MaxTraceSize, BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension);
        float scale = GetTraceScale(bounds, maxSize);
        using RenderNodeRasterization raster = renderer.Rasterize(
            request with
            {
                RequestedRegion = bounds,
                OutputScale = scale,
                MaxWorkingScale = scale,
            }
        );
        if (raster.Bitmap is not { } bitmap)
            return new PaintedPaths();

        IReadOnlyList<Point[]> outlines = AlphaOutlineTracer.Trace(bitmap);
        using var builder = new SKPathBuilder();
        float x = raster.Bounds.X,
            y = raster.Bounds.Y;
        float minArea = MinArea * scale * scale;
        foreach (Point[] outline in outlines)
        {
            if (Math.Abs(GetArea(outline)) < minArea)
                continue;

            builder.MoveTo(x + (outline[0].X / scale), y + (outline[0].Y / scale));
            for (int i = 1; i < outline.Length; i++)
                builder.LineTo(x + (outline[i].X / scale), y + (outline[i].Y / scale));

            builder.Close();
        }

        SKPath path = builder.Detach();
        if (path.IsEmpty)
        {
            path.Dispose();
            return new PaintedPaths();
        }

        return new PaintedPaths([path]);
    }

    /// <summary>The scale <paramref name="bounds"/> are traced at, one pixel per unit unless that is too large.</summary>
    /// <remarks>
    /// The render covers the bounds in whole pixels, rounded outward on either side, which makes it up to two pixels
    /// longer than the bounds at the scale; it is left room for them, so it stays within <paramref name="maxSize"/>.
    /// </remarks>
    internal static float GetTraceScale(Rect bounds, int maxSize = MaxTraceSize)
    {
        float longest = Math.Max(bounds.Width, bounds.Height);
        return Math.Min(
            Math.Min(1, (maxSize - 2) / longest),
            MathF.Sqrt(MaxTracePixels / (bounds.Width * bounds.Height))
        );
    }

    // What the drawables draw past the canvas's edges is part of the solid too, as their outlines are, and a target
    // domain would cut it off there, so they are measured without one. A graph that reads the whole target, such as a
    // backdrop, needs one, and gets the canvas. The render is for the solid's shape, which preview and export share.
    private static (RenderNodeRenderer Renderer, RenderNodeRenderRequest Request, Rect Bounds) Measure(
        RenderNode root,
        Size canvasSize
    )
    {
        var request = new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Delivery,
            // Video resources may already have been reconciled with an opaque preview proxy.
            RequireVideoAlpha = true,
            CacheOptions = RenderCacheOptions.Disabled,
        };
        var renderer = new RenderNodeRenderer(root, request);
        try
        {
            return (renderer, request, renderer.Measure().OutputBounds);
        }
        catch (RenderTargetDomainRequiredException)
        {
            renderer.Dispose();
        }
        catch
        {
            renderer.Dispose();
            throw;
        }

        request = request with { TargetDomain = new Rect(canvasSize) };
        renderer = new RenderNodeRenderer(root, request);
        try
        {
            return (renderer, request, renderer.Measure().OutputBounds);
        }
        catch
        {
            renderer.Dispose();
            throw;
        }
    }

    private static float GetArea(Point[] outline)
    {
        float twice = 0;
        for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
            twice += (outline[j].X * outline[i].Y) - (outline[i].X * outline[j].Y);
        return twice / 2;
    }
}
