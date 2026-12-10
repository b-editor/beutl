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
/// The drawables are rendered at one pixel per canvas unit, whatever the density of the scene, so a preview and an
/// export build the same solid. <see cref="AlphaOutlineTracer"/> outlines the render where its pixels are half
/// covered, between pixel centres, so a slanted side or a curve comes out smooth rather than in steps. Only what lies on
/// the canvas is traced.
/// </remarks>
internal static class TracedArea
{
    // Islands and holes smaller than this, in square canvas units, as of four units by four, are specks of noise in the
    // alpha, such as grain or a fringe a key left, rather than parts of the shape. Each would be extruded with walls and
    // a bevel of its own.
    internal const float MinArea = 16;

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

        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest
            {
                // The render is for the solid's shape, which preview and export share.
                Intent = RenderIntent.Delivery,
                TargetDomain = new Rect(canvasSize),
                OutputScale = 1,
                MaxWorkingScale = 1,
                CacheOptions = RenderCacheOptions.Disabled,
            });
        using RenderNodeRasterization raster = renderer.Rasterize();
        if (raster.Bitmap is not { } bitmap)
            return new PaintedPaths();

        IReadOnlyList<Point[]> outlines = AlphaOutlineTracer.Trace(bitmap);
        using var builder = new SKPathBuilder();
        float x = raster.Bounds.X, y = raster.Bounds.Y;
        foreach (Point[] outline in outlines)
        {
            if (Math.Abs(GetArea(outline)) < MinArea)
                continue;

            builder.MoveTo(outline[0].X + x, outline[0].Y + y);
            for (int i = 1; i < outline.Length; i++)
                builder.LineTo(outline[i].X + x, outline[i].Y + y);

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

    private static float GetArea(Point[] outline)
    {
        float twice = 0;
        for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
            twice += (outline[j].X * outline[i].Y) - (outline[i].X * outline[j].Y);
        return twice / 2;
    }
}
