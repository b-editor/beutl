using System.Numerics;
using Clipper2Lib;
using SkiaSharp;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// Unites the areas paths fill, each by its own rule, into closed polylines that cross neither each other nor
/// themselves.
/// </summary>
/// <remarks>
/// The curves are flattened first and the points put on a grid of whole numbers, on which Clipper2 decides exactly what
/// crosses what. Skia's path operations decide that on floats. They leave out areas or fail for some paths, often where
/// two paths have an edge in common, and do not say when they are wrong.
/// </remarks>
internal static class PathUnion
{
    // A float holds every whole number of this many bits, so a point of the grid is not rounded again when it is scaled
    // back by a power of two.
    private const int GridBits = 24;

    /// <param name="paths">
    /// The paths. Open contours are closed, as filling does, and an inverse fill type is read as its plain counterpart.
    /// </param>
    /// <param name="tolerance">The largest distance between a curve and the polyline that replaces it.</param>
    /// <returns>
    /// The rings around the united area and its holes, none when the paths fill nothing, or null when the union fails.
    /// </returns>
    public static List<Vector2[]>? Unite(IReadOnlyList<SKPath> paths, float tolerance)
    {
        var contours = new List<Contour>();
        for (int i = 0; i < paths.Count; i++)
            AddContours(contours, i, paths[i], tolerance);

        var rings = new List<Vector2[]>();
        // Contours apart from each other fill their areas alone, so each group of them is united by itself. The cost of a
        // union grows faster than what goes into it, and most letters of a text are apart.
        foreach (List<Contour> group in GroupByBounds(contours))
        {
            double scale = GetGridScale(group);
            var areas = new Paths64();
            int pathCount = 0;
            foreach (IGrouping<int, Contour> path in group.GroupBy(contour => contour.Path))
            {
                pathCount++;
                foreach (List<Contour> apart in GroupByBounds([.. path]))
                {
                    if (
                        Execute([.. apart.Select(contour => ToGrid(contour.Points, scale))], apart[0].Rule)
                        is not { } area
                    )
                        return null;

                    areas.AddRange(area);
                }
            }

            // What each path fills is wound the same way now, so any number of them can be united at once.
            if (pathCount > 1)
            {
                if (Execute(areas, FillRule.NonZero) is not { } united)
                    return null;

                areas = united;
            }

            foreach (Path64 ring in areas)
                rings.Add([.. ring.Select(point => new Vector2((float)(point.X / scale), (float)(point.Y / scale)))]);
        }

        return rings;
    }

    // Adds the contours of the path that enclose an area, as path number index, each with the path's fill rule.
    internal static void AddContours(List<Contour> contours, int index, SKPath path, float tolerance)
    {
        FillRule rule = path.FillType is SKPathFillType.EvenOdd or SKPathFillType.InverseEvenOdd
            ? FillRule.EvenOdd
            : FillRule.NonZero;
        foreach (Vector2[] points in ExtrusionOutline.Flatten(path, tolerance))
        {
            if (points.Length >= 3)
                contours.Add(new Contour(index, rule, points));
        }
    }

    // The finest grid on which every point of the contours is a whole number of GridBits bits.
    internal static double GetGridScale(List<Contour> contours)
    {
        // Not zero, which has no exponent: contours of nothing but the origin fill nothing on any grid.
        float extent = float.Epsilon;
        foreach (Contour contour in contours)
        {
            Vector2 far = Vector2.Max(Vector2.Abs(contour.Min), Vector2.Abs(contour.Max));
            extent = Math.Max(extent, Math.Max(far.X, far.Y));
        }

        return Math.ScaleB(1, GridBits - Math.ILogB(extent) - 1);
    }

    internal static Path64 ToGrid(Vector2[] points, double scale)
    {
        var path = new Path64(points.Length);
        foreach (Vector2 point in points)
            path.Add(new Point64((long)Math.Round(point.X * scale), (long)Math.Round(point.Y * scale)));
        return path;
    }

    internal static Paths64? Execute(Paths64 contours, FillRule rule)
    {
        var clipper = new Clipper64();
        clipper.AddSubject(contours);
        var united = new Paths64();
        return clipper.Execute(ClipType.Union, rule, united) ? united : null;
    }

    // The contours in groups whose bounds are apart, in the order they came in.
    internal static IEnumerable<List<Contour>> GroupByBounds(List<Contour> contours)
    {
        if (contours.Count <= 1)
            return contours.Count == 0 ? [] : [contours];

        int[] byLeft = [.. Enumerable.Range(0, contours.Count).OrderBy(i => contours[i].Min.X)];
        int[] groups = [.. Enumerable.Range(0, contours.Count)];
        var open = new List<int>();
        foreach (int i in byLeft)
        {
            Contour contour = contours[i];
            open.RemoveAll(j => contours[j].Max.X < contour.Min.X);
            foreach (int j in open)
            {
                if (contours[j].Min.Y <= contour.Max.Y && contour.Min.Y <= contours[j].Max.Y)
                    groups[Find(i)] = Find(j);
            }

            open.Add(i);
        }

        return Enumerable.Range(0, contours.Count).GroupBy(Find, i => contours[i]).Select(group => group.ToList());

        int Find(int i)
        {
            while (groups[i] != i)
                i = groups[i] = groups[groups[i]];
            return i;
        }
    }

    internal readonly struct Contour
    {
        public Contour(int path, FillRule rule, Vector2[] points)
        {
            Path = path;
            Rule = rule;
            Points = points;
            Min = Max = points[0];
            foreach (Vector2 point in points)
            {
                Min = Vector2.Min(Min, point);
                Max = Vector2.Max(Max, point);
            }
        }

        // The number of the path it belongs to.
        public int Path { get; }

        public FillRule Rule { get; }

        public Vector2[] Points { get; }

        public Vector2 Min { get; }

        public Vector2 Max { get; }
    }
}
