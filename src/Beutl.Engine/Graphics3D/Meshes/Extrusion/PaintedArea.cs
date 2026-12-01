using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The area 2D drawables paint, fill and stroke, as one path on the canvas they are laid out on.
/// </summary>
/// <remarks>
/// It is the area the 2D hit test answers for, taken before filter effects. Transforms place what is painted;
/// every other scope (blend modes, opacity, filter effects, layers, clips and masks) is looked through without being
/// applied. Images, video, backdrops and glyphs without an outline, such as color emoji, paint no area.
/// </remarks>
internal static class PaintedArea
{
    /// <summary>
    /// Records <paramref name="drawables"/> on a canvas of <paramref name="canvasSize"/>, as a 2D scene of that
    /// size draws them, and collects the area they paint.
    /// </summary>
    /// <returns>The area in canvas coordinates, or null when nothing is painted or the union fails.</returns>
    public static SKPath? Collect(IReadOnlyList<Drawable.Resource> drawables, Size canvasSize)
    {
        using var root = new ContainerRenderNode();
        using (var context = new GraphicsContext2D(root, canvasSize, 1f))
        {
            foreach (Drawable.Resource drawable in drawables)
            {
                context.DrawDrawable(drawable);
            }
        }

        return Collect(root);
    }

    /// <summary>Collects the area the nodes under <paramref name="root"/> paint, in its coordinates.</summary>
    /// <returns>The area, or null when nothing is painted or the union fails.</returns>
    public static SKPath? Collect(RenderNode root)
    {
        var paths = new List<SKPath>();
        try
        {
            Walk(root, Matrix.Identity, paths);
            return Union(paths);
        }
        finally
        {
            foreach (SKPath path in paths)
            {
                path.Dispose();
            }
        }
    }

    private static void Walk(RenderNode node, Matrix transform, List<SKPath> paths)
    {
        switch (node)
        {
            // Composed as ImmediateCanvas.PushTransform composes them, over the identity base of the canvas.
            case TransformRenderNode scope:
                transform = scope.TransformOperator switch
                {
                    TransformOperator.Prepend => transform.Prepend(scope.Transform),
                    TransformOperator.Append => transform.Append(scope.Transform),
                    _ => scope.Transform,
                };
                break;

            case GeometryRenderNode shape:
                AddGeometry(shape, transform, paths);
                return;

            case TextRenderNode text:
                AddText(text, transform, paths);
                return;

            case RectangleRenderNode rectangle:
                AddPrimitive(
                    rectangle.Rect, oval: false, rectangle.Fill is not null, rectangle.Pen?.Resource, transform, paths);
                return;

            case EllipseRenderNode ellipse:
                AddPrimitive(
                    ellipse.Rect, oval: true, ellipse.Fill is not null, ellipse.Pen?.Resource, transform, paths);
                return;

            // Its nodes are a track matte's matte, which only masks the content beside it.
            case TrackMatteSourceRenderNode:
                return;
        }

        foreach (RenderNode child in node.ChildNodes)
        {
            Walk(child, transform, paths);
        }
    }

    private static void AddGeometry(GeometryRenderNode node, Matrix transform, List<SKPath> paths)
    {
        if (node.Geometry is not { Resource: { } geometry })
            return;

        if (node.Fill is not null)
            Add(geometry.GetCachedPath(), transform, paths);

        // A stroke is painted only when it has a thickness, as ImmediateCanvas.DrawGeometry decides.
        if (node.Pen?.Resource is { Thickness: > 0 } pen)
            Add(geometry.GetCachedStrokePath(pen), transform, paths);
    }

    private static void AddText(TextRenderNode node, Matrix transform, List<SKPath> paths)
    {
        // Glyphs without an outline are missing from the fill path, so they add nothing.
        if (node.Fill is not null)
            Add(node.Text.GetFillPath(), transform, paths);

        // The stroke is the text's own pen's, as the 2D hit test reads it, whichever pass of the block painted it. It
        // exists only when that pen has a thickness.
        if (node.Text.GetStrokePath() is { } stroke)
            Add(stroke, transform, paths);
    }

    // Rectangles and ellipses are stroked as ImmediateCanvas strokes them, through PenHelper over the shape's path.
    private static void AddPrimitive(Rect rect, bool oval, bool filled, Pen.Resource? pen, Matrix transform, List<SKPath> paths)
    {
        using var builder = new SKPathBuilder();
        if (oval)
            builder.AddOval(rect.ToSKRect());
        else
            builder.AddRect(rect.ToSKRect());

        using SKPath path = builder.Detach();
        if (filled)
            Add(path, transform, paths);

        if (pen is { Thickness: > 0 })
        {
            using SKPath stroke = PenHelper.CreateStrokePath(path, pen, path.Bounds.ToGraphicsRect());
            Add(stroke, transform, paths);
        }
    }

    // Adds a copy in canvas coordinates; the path may be a resource's cached path, which must stay as it is.
    private static void Add(SKPath path, Matrix transform, List<SKPath> paths)
    {
        if (path.IsEmpty)
            return;

        var copy = new SKPath(path);
        copy.Transform(transform.ToSKMatrix());
        paths.Add(copy);
    }

    // Each path keeps its own fill type until the union resolves it. A single path is left for ExtrusionOutline to
    // resolve, which spares the union's simplification.
    private static SKPath? Union(List<SKPath> paths)
    {
        if (paths.Count == 0)
            return null;

        if (paths.Count == 1)
        {
            SKPath only = paths[0];
            paths.Clear();
            return only;
        }

        using var builder = new SKPath.OpBuilder();
        foreach (SKPath path in paths)
        {
            builder.Add(path, SKPathOp.Union);
        }

        var result = new SKPath();
        if (builder.Resolve(result))
            return result;

        result.Dispose();
        return null;
    }
}
