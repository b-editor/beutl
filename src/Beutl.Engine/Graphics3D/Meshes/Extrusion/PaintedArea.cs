using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The area 2D drawables paint, fill and stroke, on the canvas they are laid out on: the paths that paint it, or
/// those paths united into one.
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
    /// size draws them, and collects the paths they paint.
    /// </summary>
    /// <returns>The paths in canvas coordinates, which the caller disposes.</returns>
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

        return CollectPaths(root);
    }

    /// <summary>Collects the paths the nodes under <paramref name="root"/> paint, in its coordinates.</summary>
    /// <returns>
    /// The paths, which the caller disposes. Together they cover the painted area; a stroke that ends at the edge of a
    /// painted fill need not be among them as it is drawn.
    /// </returns>
    public static PaintedPaths CollectPaths(RenderNode root)
    {
        var painted = new List<(BrushRenderNode Node, Matrix Transform)>();
        Walk(root, Matrix.Identity, painted);

        // One node paints the stroke of a shape and another its fill where the strokes of a text lie below the fills.
        var filled = new HashSet<(object Shape, Matrix Transform)>();
        foreach ((BrushRenderNode node, Matrix transform) in painted)
        {
            if (node.Fill is not null)
                filled.Add((GetShape(node), transform));
        }

        var strokedTexts = new HashSet<(object Shape, Matrix Transform)>();
        var paths = new List<SKPath>();
        try
        {
            foreach ((BrushRenderNode node, Matrix transform) in painted)
            {
                bool isFilled = filled.Contains((GetShape(node), transform));
                switch (node)
                {
                    case GeometryRenderNode geometry:
                        AddGeometry(geometry, transform, isFilled, paths);
                        break;

                    case TextRenderNode text:
                        AddText(text, transform, isFilled, strokedTexts.Add((text.Text, transform)), paths);
                        break;

                    case RectangleRenderNode rectangle:
                        AddPrimitive(rectangle.Rect, oval: false, isFilled, rectangle.Pen?.Resource, transform, paths);
                        break;

                    case EllipseRenderNode ellipse:
                        AddPrimitive(ellipse.Rect, oval: true, isFilled, ellipse.Pen?.Resource, transform, paths);
                        break;
                }
            }
        }
        catch
        {
            foreach (SKPath path in paths)
            {
                path.Dispose();
            }

            throw;
        }

        return new PaintedPaths(paths);
    }

    /// <summary>Collects the area the nodes under <paramref name="root"/> paint, in its coordinates.</summary>
    /// <returns>The area, or null when nothing is painted or the union fails.</returns>
    public static SKPath? Collect(RenderNode root)
    {
        using PaintedPaths paths = CollectPaths(root);
        return paths.Unite();
    }

    // What nodes that paint the same shape have in common.
    private static object GetShape(BrushRenderNode node) => node switch
    {
        GeometryRenderNode { Geometry: { } geometry } => geometry.Resource,
        TextRenderNode text => text.Text,
        _ => node,
    };

    // Lists the nodes that paint an area, with the transform each paints under.
    private static void Walk(RenderNode node, Matrix transform, List<(BrushRenderNode Node, Matrix Transform)> painted)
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

            case GeometryRenderNode or TextRenderNode or RectangleRenderNode or EllipseRenderNode:
                painted.Add(((BrushRenderNode)node, transform));
                return;

            // Its nodes are a track matte's matte, which only masks the content beside it.
            case TrackMatteSourceRenderNode:
                return;
        }

        foreach (RenderNode child in node.ChildNodes)
        {
            Walk(child, transform, painted);
        }
    }

    private static void AddGeometry(GeometryRenderNode node, Matrix transform, bool isFilled, List<SKPath> paths)
    {
        if (node.Geometry is not { Resource: { } geometry })
            return;

        if (node.Fill is not null)
            Add(geometry.GetCachedPath(), transform, paths);

        // A stroke is painted only when it has a thickness, as ImmediateCanvas.DrawGeometry decides.
        if (node.Pen?.Resource is not { Thickness: > 0 } pen)
            return;

        if (isFilled && EndsAtFill(pen))
            AddStrokeOverFill(geometry.GetCachedPath(), pen, geometry.Bounds, transform, paths);
        else
            Add(geometry.GetCachedStrokePath(pen), transform, paths);
    }

    private static void AddText(TextRenderNode node, Matrix transform, bool isFilled, bool addStroke, List<SKPath> paths)
    {
        // Glyphs without an outline are missing from the fill path, so they add nothing.
        SKPath fill = node.Text.GetFillPath();
        if (node.Fill is not null)
            Add(fill, transform, paths);

        // The stroke is the text's own pen's, as the 2D hit test reads it, whichever pass of the block painted it, so it
        // is added for the first one only. It exists only when that pen has a thickness.
        if (!addStroke || node.Text.Pen is not { Thickness: > 0 } pen)
            return;

        if (isFilled && EndsAtFill(pen))
            AddStrokeOverFill(fill, pen, fill.TightBounds.ToGraphicsRect(), transform, paths);
        else if (node.Text.GetStrokePath() is { } stroke)
            Add(stroke, transform, paths);
    }

    // Rectangles and ellipses are stroked as ImmediateCanvas strokes them, through PenHelper over the shape's path.
    private static void AddPrimitive(Rect rect, bool oval, bool isFilled, Pen.Resource? pen, Matrix transform, List<SKPath> paths)
    {
        using var builder = new SKPathBuilder();
        if (oval)
            builder.AddOval(rect.ToSKRect());
        else
            builder.AddRect(rect.ToSKRect());

        using SKPath path = builder.Detach();
        if (isFilled)
            Add(path, transform, paths);

        if (pen is not { Thickness: > 0 })
            return;

        Rect bounds = path.Bounds.ToGraphicsRect();
        if (isFilled && EndsAtFill(pen))
        {
            AddStrokeOverFill(path, pen, bounds, transform, paths);
        }
        else
        {
            using SKPath stroke = PenHelper.CreateStrokePath(path, pen, bounds);
            Add(stroke, transform, paths);
        }
    }

    // Whether the stroke ends exactly at the fill's edge: it is a band along that edge, less the fill or cut to it. An
    // offset moves the band, and where it is cut, away from the edge.
    private static bool EndsAtFill(Pen.Resource pen)
    {
        return pen.StrokeAlignment is StrokeAlignment.Outside or StrokeAlignment.Inside && pen.Offset == 0;
    }

    // Adds what such a stroke paints beyond the fill, which is among the paths too. Uniting two paths along an edge they
    // share is slow, and for text it often leaves out areas or fails. So a stroke outside is added as the whole band,
    // which covers the same area together with the fill, and one inside, which lies within the fill, is not added.
    private static void AddStrokeOverFill(SKPath fill, Pen.Resource pen, Rect bounds, Matrix transform, List<SKPath> paths)
    {
        if (pen.StrokeAlignment == StrokeAlignment.Inside)
            return;

        using SKPath band = PenHelper.CreateUncutStrokePath(fill, pen, bounds);
        Add(band, transform, paths);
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
}
