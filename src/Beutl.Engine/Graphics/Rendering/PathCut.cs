using System.Numerics;
using Beutl.Graphics3D.Meshes;
using Clipper2Lib;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

/// <summary>
/// Cuts the area a path fills to where another path fills, or to where it does not, as closed polylines.
/// </summary>
/// <remarks>
/// As in <see cref="PathUnion"/>, the curves are flattened first and the points put on a grid of whole numbers, on which
/// Clipper2 decides exactly what crosses what. Skia's path operations decide that on floats, and cutting the band a pen
/// draws along the letters of a line of text, or along the outline traced from it, goes wrong for a few lines without
/// saying so (#5316, #5511).
/// </remarks>
internal static class PathCut
{
    /// <param name="path">The path to cut.</param>
    /// <param name="by">The path to cut it by. An inverse fill type is read as its plain counterpart, in both.</param>
    /// <param name="keepInside">
    /// Whether to keep the part within <paramref name="by"/> rather than the part outside it.
    /// </param>
    /// <param name="tolerance">The largest distance between a curve and the polyline that replaces it.</param>
    /// <returns>The cut area, filled by the non-zero rule, or null when Clipper2 fails.</returns>
    public static SKPath? Cut(SKPath path, SKPath by, bool keepInside, float tolerance)
    {
        var contours = new List<PathUnion.Contour>();
        Add(contours, 0, path, tolerance);
        Add(contours, 1, by, tolerance);

        using var builder = new SKPathBuilder();
        // Contours apart from each other are cut alone, and what is cut of each group lies apart from the others. The
        // cost of a cut grows faster than what goes into it, and the letters of a text are mostly apart.
        foreach (List<PathUnion.Contour> group in PathUnion.GroupByBounds(contours))
        {
            if (!group.Exists(contour => contour.Path == 0))
                continue;

            double scale = PathUnion.GetGridScale(group);
            if (ToNonZero(group, 0, scale) is not { } subject || ToNonZero(group, 1, scale) is not { } clip)
                return null;

            var clipper = new Clipper64();
            clipper.AddSubject(subject);
            clipper.AddClip(clip);
            var cut = new Paths64();
            if (!clipper.Execute(keepInside ? ClipType.Intersection : ClipType.Difference, FillRule.NonZero, cut))
                return null;

            foreach (Path64 ring in cut)
            {
                builder.MoveTo((float)(ring[0].X / scale), (float)(ring[0].Y / scale));
                for (int i = 1; i < ring.Count; i++)
                    builder.LineTo((float)(ring[i].X / scale), (float)(ring[i].Y / scale));

                builder.Close();
            }
        }

        return builder.Detach();
    }

    private static void Add(List<PathUnion.Contour> contours, int index, SKPath path, float tolerance)
    {
        FillRule rule = path.FillType is SKPathFillType.EvenOdd or SKPathFillType.InverseEvenOdd
            ? FillRule.EvenOdd
            : FillRule.NonZero;
        foreach (Vector2[] points in ExtrusionOutline.Flatten(path, tolerance))
        {
            if (points.Length >= 3)
                contours.Add(new PathUnion.Contour(index, rule, points));
        }
    }

    // The group's contours of one path on the grid, wound so the non-zero rule fills what their own rule does: a cut
    // reads both paths by one rule.
    private static Paths64? ToNonZero(List<PathUnion.Contour> group, int index, double scale)
    {
        var contours = new Paths64();
        FillRule rule = FillRule.NonZero;
        foreach (PathUnion.Contour contour in group)
        {
            if (contour.Path != index)
                continue;

            contours.Add(PathUnion.ToGrid(contour.Points, scale));
            rule = contour.Rule;
        }

        return rule == FillRule.NonZero || contours.Count == 0 ? contours : PathUnion.Execute(contours, rule);
    }
}
