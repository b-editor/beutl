using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics;
using SkiaSharp;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// A closed ring of an <see cref="ExtrusionOutline"/>: the <see cref="Count"/> points of
/// <see cref="ExtrusionOutline.Points"/> from <see cref="Start"/>, the last one joined back to the first.
/// </summary>
/// <param name="Start">The index of the ring's first point.</param>
/// <param name="Count">The number of points in the ring.</param>
/// <param name="IsHole">Whether the ring bounds a hole in the area of the outer ring before it.</param>
internal readonly record struct ExtrusionRing(int Start, int Count, bool IsHole);

/// <summary>
/// An edge from one point of an outline to another, as the tables of edges hold it.
/// </summary>
/// <remarks>
/// The two numbers are not packed into a <see cref="long"/>, whose hash code is one half exclusive-or the other.
/// The edges of a ring join points numbered next to each other, so the thousands of edges a long ring has would
/// share about a dozen hash codes.
/// </remarks>
/// <param name="From">The number of the point the edge starts at.</param>
/// <param name="To">The number of the point the edge ends at.</param>
internal readonly record struct ExtrusionEdge(int From, int To)
{
    /// <summary>
    /// Gets the same edge run the other way.
    /// </summary>
    public ExtrusionEdge Reversed => new(To, From);
}

/// <summary>
/// The area a path fills, as closed polyline rings and triangles that cover the area, in the path's
/// coordinates.
/// </summary>
/// <remarks>
/// <para>
/// Every ring runs with the filled area on its left as seen on the canvas (+Y down): outer rings run
/// counter-clockwise and holes clockwise, so the shoelace sum of x_i * y_(i+1) - x_(i+1) * y_i is negative for
/// an outer ring and positive for a hole. Every triangle runs counter-clockwise, like an outer ring.
/// </para>
/// <para>
/// Rings cross neither each other nor themselves, but they may touch at a point. Each outer ring is
/// triangulated together with its holes and uses only their points, and the triangulation is conforming:
/// every ring edge is the edge of exactly one triangle and no point lies inside a triangle edge, so walls
/// built on the ring edges close the solid without T-junctions.
/// </para>
/// </remarks>
internal sealed class ExtrusionOutline
{
    /// <summary>
    /// The largest distance, in path units, between a curve and the polyline that replaces it when no other is
    /// given.
    /// </summary>
    public const float DefaultTolerance = 0.1f;

    // A curve is halved at most this many times, which bounds the work for one that cannot meet the tolerance.
    private const int MaxSubdivisionDepth = 16;

    // A ring whose area is below this fraction of its squared extent is a sliver of rounding, not a shape.
    private const double NegligibleAreaRatio = 1e-9;

    // Points closer than this fraction of the largest coordinate to a ring or an edge count as touching it:
    // a union can place a point where two rings touch a few float steps off the other ring's edge.
    private const double TouchTolerance = 1e-6;

    private ExtrusionOutline(Vector2[] points, ExtrusionRing[] rings, int[] triangles, Rect bounds)
    {
        Points = points;
        Rings = rings;
        Triangles = triangles;
        Bounds = bounds;
    }

    /// <summary>
    /// Gets the points of all rings, ring after ring. The band of a bevel can have points after them that lie
    /// inside it, on no ring. The array is shared; do not modify it.
    /// </summary>
    public Vector2[] Points { get; }

    /// <summary>
    /// Gets the rings, each outer ring followed by its holes. The array is shared; do not modify it.
    /// </summary>
    public ExtrusionRing[] Rings { get; }

    /// <summary>
    /// Gets the triangles as triplets of indices into <see cref="Points"/>. The array is shared; do not modify
    /// it.
    /// </summary>
    public int[] Triangles { get; }

    /// <summary>
    /// Gets the bounds of <see cref="Points"/>.
    /// </summary>
    public Rect Bounds { get; }

    /// <summary>
    /// Creates this outline with other triangles, which may use points inside it that belong to no ring.
    /// </summary>
    /// <param name="points">The points of the rings as they are, followed by the points inside.</param>
    /// <param name="triangles">The triangles on <paramref name="points"/>. They cover the same area.</param>
    internal ExtrusionOutline WithPointsInside(Vector2[] points, int[] triangles)
    {
        return new ExtrusionOutline(points, Rings, triangles, Bounds);
    }

    /// <summary>
    /// Creates the outline of the area <paramref name="path"/> fills.
    /// </summary>
    /// <param name="path">The path. Open contours are closed, as filling does, and an inverse fill type is read as its
    /// plain counterpart, since the area outside a path has no outline.</param>
    /// <param name="tolerance">The largest distance between a curve and the polyline that replaces it.</param>
    /// <returns>The outline, or null when the path fills nothing.</returns>
    public static ExtrusionOutline? Create(SKPath path, float tolerance = DefaultTolerance)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Create([path], tolerance);
    }

    /// <summary>
    /// Creates the outline of the area <paramref name="paths"/> fill together, each by its own rule.
    /// </summary>
    /// <param name="paths">The paths, read as <see cref="Create(SKPath, float)"/> reads one.</param>
    /// <param name="tolerance">The largest distance between a curve and the polyline that replaces it.</param>
    /// <returns>The outline, or null when the paths fill nothing.</returns>
    public static ExtrusionOutline? Create(IReadOnlyList<SKPath> paths, float tolerance = DefaultTolerance)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!(tolerance > 0) || !float.IsFinite(tolerance))
            throw new ArgumentOutOfRangeException(
                nameof(tolerance),
                tolerance,
                "The tolerance must be positive and finite."
            );

        // Triangulating paths that may still cross would give overlapping or missing faces.
        return PathUnion.Unite(paths, tolerance) is { } rings ? Build(rings) : null;
    }

    /// <summary>
    /// Creates the outline of the area <paramref name="path"/> fills, whose contours cross neither each other nor
    /// themselves, as those a path operation returns do not.
    /// </summary>
    internal static ExtrusionOutline? CreateFromResolved(SKPath path)
    {
        return Build(Flatten(path, DefaultTolerance));
    }

    /// <summary>
    /// Replaces every contour of <paramref name="path"/> with a polyline that starts at the contour's start and
    /// ends at its end, whose points lie on the path, and from which no point of the path lies farther than
    /// <paramref name="tolerance"/>. Every polyline is closed implicitly and has no consecutive duplicate points.
    /// </summary>
    /// <remarks>Skia keeps no path with a point that is not finite, so every point here is finite.</remarks>
    internal static List<Vector2[]> Flatten(SKPath path, float tolerance)
    {
        var contours = new List<Vector2[]>();
        var current = new List<Vector2>();
        using SKPath.RawIterator iterator = path.CreateRawIterator();
        Span<SKPoint> points = stackalloc SKPoint[4];
        SKPathVerb verb;
        while ((verb = iterator.Next(points)) != SKPathVerb.Done)
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    EndContour(current, contours);
                    Append(current, Point(points[0]));
                    break;
                case SKPathVerb.Line:
                    Append(current, Point(points[1]));
                    break;
                case SKPathVerb.Quad:
                    AppendConic(current, Point(points[0]), Point(points[1]), Point(points[2]), 1, tolerance, 0);
                    break;
                case SKPathVerb.Conic:
                    AppendConic(
                        current,
                        Point(points[0]),
                        Point(points[1]),
                        Point(points[2]),
                        iterator.ConicWeight(),
                        tolerance,
                        0
                    );
                    break;
                case SKPathVerb.Cubic:
                    AppendCubic(
                        current,
                        Point(points[0]),
                        Point(points[1]),
                        Point(points[2]),
                        Point(points[3]),
                        tolerance,
                        0
                    );
                    break;
                case SKPathVerb.Close:
                    EndContour(current, contours);
                    break;
            }
        }

        EndContour(current, contours);
        return contours;

        static DPoint Point(SKPoint point) => new(point.X, point.Y);
    }

    // Halves the conic until each piece lies within the tolerance of its chord. A point of the piece is
    // A * P0 + B * P2 + G * P1 with weights that sum to 1, so it differs from the point
    // (A + G / 2) * P0 + (B + G / 2) * P2 of the chord by G * (P1 - (P0 + P2) / 2), and G peaks at w / (1 + w).
    // A quadratic is the conic with w = 1.
    private static void AppendConic(
        List<Vector2> output,
        DPoint p0,
        DPoint p1,
        DPoint p2,
        double w,
        double tolerance,
        int depth
    )
    {
        double distance = w / (1 + w) * (p1 - (p0 + p2) * 0.5).Length;
        if (depth >= MaxSubdivisionDepth || distance <= tolerance)
        {
            Append(output, p2);
            return;
        }

        // The halves at t = 1/2 are conics again, with weight sqrt((1 + w) / 2), as in SkConic::chop.
        double scale = 1 / (1 + w);
        DPoint left = (p0 + p1 * w) * scale;
        DPoint right = (p1 * w + p2) * scale;
        DPoint middle = (left + right) * 0.5;
        double weight = Math.Sqrt(0.5 + w * 0.5);
        AppendConic(output, p0, left, middle, weight, tolerance, depth + 1);
        AppendConic(output, middle, right, p2, weight, tolerance, depth + 1);
    }

    // Halves the cubic until each piece lies within the tolerance of its chord. B(t) - L(t), with L(t) the point
    // (1 - t) * P0 + t * P3 of the chord, is t * (1 - t) * ((1 - t) * U + t * V) for U = 3 * P1 - 2 * P0 - P3 and
    // V = 3 * P2 - P0 - 2 * P3, so no point of the piece is farther than max(|U|, |V|) / 4 from the chord.
    private static void AppendCubic(
        List<Vector2> output,
        DPoint p0,
        DPoint p1,
        DPoint p2,
        DPoint p3,
        double tolerance,
        int depth
    )
    {
        DPoint u = p1 * 3 - p0 * 2 - p3;
        DPoint v = p2 * 3 - p0 - p3 * 2;
        if (depth >= MaxSubdivisionDepth || Math.Max(u.LengthSquared, v.LengthSquared) <= 16 * tolerance * tolerance)
        {
            Append(output, p3);
            return;
        }

        DPoint p01 = (p0 + p1) * 0.5;
        DPoint p12 = (p1 + p2) * 0.5;
        DPoint p23 = (p2 + p3) * 0.5;
        DPoint p012 = (p01 + p12) * 0.5;
        DPoint p123 = (p12 + p23) * 0.5;
        DPoint middle = (p012 + p123) * 0.5;
        AppendCubic(output, p0, p01, p012, middle, tolerance, depth + 1);
        AppendCubic(output, middle, p123, p23, p3, tolerance, depth + 1);
    }

    private static void Append(List<Vector2> output, DPoint point)
    {
        Append(output, new Vector2((float)point.X, (float)point.Y));
    }

    private static void Append(List<Vector2> output, Vector2 point)
    {
        if (output.Count == 0 || output[^1] != point)
            output.Add(point);
    }

    private static void EndContour(List<Vector2> current, List<Vector2[]> contours)
    {
        if (current.Count > 1 && current[^1] == current[0])
            current.RemoveAt(current.Count - 1);
        if (current.Count > 0)
            contours.Add([.. current]);
        current.Clear();
    }

    internal static void AppendContour(SKPathBuilder builder, ReadOnlySpan<Vector2> points, bool closed = true)
    {
        builder.MoveTo(points[0].X, points[0].Y);
        for (int i = 1; i < points.Length; i++)
            builder.LineTo(points[i].X, points[i].Y);
        if (closed)
            builder.Close();
    }

    /// <summary>
    /// Adds the contours of <paramref name="resolved"/> to <paramref name="builder"/>, each turned so that the
    /// filled area is on its left.
    /// </summary>
    /// <remarks>
    /// Under the winding rule the contours then fill what <paramref name="resolved"/> fills, and paths added one
    /// after another fill all that any of them does: every one winds the same way around its area.
    /// </remarks>
    /// <param name="builder">The builder of a path filled by the winding rule.</param>
    /// <param name="resolved">A path of lines whose contours cross neither each other nor themselves.</param>
    internal static void AppendTurned(SKPathBuilder builder, SKPath resolved)
    {
        List<Ring> rings = CreateRings(Flatten(resolved, DefaultTolerance), out double touchDistance);
        Classify(rings, touchDistance);
        foreach (Ring ring in rings)
            AppendContour(builder, CollectionsMarshal.AsSpan(ring.Points));
    }

    private static ExtrusionOutline? Build(List<Vector2[]> contours)
    {
        List<Ring> rings = CreateRings(contours, out double touchDistance);
        return rings.Count == 0 ? null : Build(rings, touchDistance, bandRings: null);
    }

    // The contours that enclose an area, without the points that are in line with their neighbours.
    private static List<Ring> CreateRings(List<Vector2[]> contours, out double touchDistance)
    {
        var rings = new List<Ring>(contours.Count);
        double scale = 1;
        foreach (Vector2[] contour in contours)
        {
            List<Vector2> ringPoints = RemoveCollinearPoints(contour);
            if (ringPoints.Count < 3)
                continue;

            var ring = new Ring(ringPoints);
            if (Math.Abs(ring.Area) <= NegligibleAreaRatio * ring.Extent * ring.Extent)
                continue;

            rings.Add(ring);
            scale = Math.Max(scale, ring.MaxAbsoluteCoordinate);
        }

        touchDistance = scale * TouchTolerance;
        return rings;
    }

    /// <summary>
    /// Creates the outline of the band between two outlines: the area of <paramref name="outer"/> that
    /// <paramref name="inner"/>, which lies inside it, leaves.
    /// </summary>
    /// <remarks>
    /// The band's rings are the rings of both outlines, point for point, and its triangles use only those points.
    /// A mesh on the band therefore meets the walls on <paramref name="outer"/> and the faces of
    /// <paramref name="inner"/> edge to edge. Each triangle has a point of both outlines wherever the points allow
    /// one, so the band spans from one outline to the other and not along either.
    /// </remarks>
    /// <param name="outer">The outline the band is cut from.</param>
    /// <param name="inner">An outline inside <paramref name="outer"/> that touches none of its rings.</param>
    /// <param name="innerRings">For each ring of the band, whether it is a ring of <paramref name="inner"/>.</param>
    /// <returns>
    /// The band, or null when <paramref name="inner"/> does not lie inside <paramref name="outer"/> clear of its
    /// rings, or the band cannot be triangulated on the points of the two.
    /// </returns>
    internal static ExtrusionOutline? CreateBand(ExtrusionOutline outer, ExtrusionOutline inner, out bool[] innerRings)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(inner);
        innerRings = [];

        // A point of both would be one point of the band, which could not tell the outlines apart there.
        var outerPoints = new HashSet<Vector2>(outer.Points);
        foreach (Vector2 point in inner.Points)
        {
            if (outerPoints.Contains(point))
                return null;
        }

        // The rings go in as they are: a point dropped here would be missing where the band meets the walls.
        var rings = new List<Ring>(outer.Rings.Length + inner.Rings.Length);
        double scale = 1;
        foreach ((ExtrusionOutline outline, bool isInner) in new[] { (outer, false), (inner, true) })
        {
            foreach (ExtrusionRing ring in outline.Rings)
            {
                var bandRing = new Ring([.. outline.Points.AsSpan(ring.Start, ring.Count)])
                {
                    IsInner = isInner,
                    // The band lies inside the outer outline and outside the inner one.
                    IsHoleOfBand = ring.IsHole != isInner,
                };
                rings.Add(bandRing);
                scale = Math.Max(scale, bandRing.MaxAbsoluteCoordinate);
            }
        }

        var flags = new List<bool>(rings.Count);
        ExtrusionOutline? band = Build(rings, scale * TouchTolerance, flags);
        if (band != null)
            innerRings = [.. flags];
        return band;
    }

    // Triangulates the rings. With bandRings they are the rings of a band, which must come out as they went in and
    // nested as the band nests them: bandRings then receives, for each ring of the result, whether it is a ring of
    // the inner outline, and anything else gives null.
    private static ExtrusionOutline? Build(List<Ring> rings, double touchDistance, List<bool>? bandRings)
    {
        Classify(rings, touchDistance);
        if (bandRings != null)
        {
            foreach (Ring ring in rings)
            {
                if (ring.IsHole != ring.IsHoleOfBand)
                    return null;
            }
        }

        var points = new List<Vector2>();
        var outlineRings = new List<ExtrusionRing>();
        var triangles = new List<int>();
        foreach (Ring ring in rings)
        {
            if (ring.IsHole)
                continue;

            var polygon = new Polygon(ring, touchDistance);
            polygon.Triangulate();
            if (bandRings == null)
            {
                polygon.AppendTo(points, outlineRings, triangles);
                continue;
            }

            // Turning edges keeps a triangulation closed by its rings, and relies on it being so.
            if (!polygon.IsClosedByItsRings())
                return null;

            polygon.SpanSides();
            int first = outlineRings.Count;
            polygon.AppendTo(points, outlineRings, triangles);
            if (outlineRings.Count != first + 1 + ring.Holes.Count)
                return null;

            for (int i = 0; i <= ring.Holes.Count; i++)
            {
                Ring source = i == 0 ? ring : ring.Holes[i - 1];
                // A ring that gained a point touches another, which the walls and the faces on it would not know.
                if (outlineRings[first + i].Count != source.Points.Count)
                    return null;

                bandRings.Add(source.IsInner);
            }
        }

        if (triangles.Count == 0)
            return null;

        float minX = float.PositiveInfinity,
            minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity,
            maxY = float.NegativeInfinity;
        foreach (Vector2 point in points)
        {
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }

        return new ExtrusionOutline(
            [.. points],
            [.. outlineRings],
            [.. triangles],
            new Rect(minX, minY, maxX - minX, maxY - minY)
        );
    }

    // Drops the points earcut's FilterPoints would drop before clipping: repeats of the next point and points in
    // line with both neighbours, by the same expression, so a ring keeps only the points earcut keeps.
    private static List<Vector2> RemoveCollinearPoints(Vector2[] contour)
    {
        var result = new List<Vector2>(contour.Length);
        foreach (Vector2 point in contour)
        {
            while (result.Count >= 2 && Area(result[^2], result[^1], point) == 0)
                result.RemoveAt(result.Count - 1);
            if (result.Count == 0 || result[^1] != point)
                result.Add(point);
        }

        bool removed = true;
        while (removed && result.Count >= 3)
        {
            removed = false;
            if (result[^1] == result[0] || Area(result[^2], result[^1], result[0]) == 0)
            {
                result.RemoveAt(result.Count - 1);
                removed = true;
            }
            else if (Area(result[^1], result[0], result[1]) == 0)
            {
                result.RemoveAt(0);
                removed = true;
            }
        }

        return result;
    }

    // Earcut's area: zero when the three points are in line.
    internal static double Area(Vector2 p, Vector2 q, Vector2 r)
    {
        return ((double)q.Y - p.Y) * ((double)r.X - q.X) - ((double)q.X - p.X) * ((double)r.Y - q.Y);
    }

    // Twice the signed area of the triangle: positive when it runs clockwise on the canvas.
    private static double Cross(Vector2 a, Vector2 b, Vector2 c)
    {
        return ((double)b.X - a.X) * ((double)c.Y - a.Y) - ((double)b.Y - a.Y) * ((double)c.X - a.X);
    }

    // Sets each ring's nesting depth and the nearest ring around it, and turns the rings so that the filled
    // area is on their left. The rings do not cross, so the ones around a ring are nested in each other.
    private static void Classify(List<Ring> rings, double touchDistance)
    {
        // The rings around a ring are larger, so they come before it.
        rings.Sort(static (a, b) => Math.Abs(b.Area).CompareTo(Math.Abs(a.Area)));
        for (int i = 0; i < rings.Count; i++)
        {
            Ring ring = rings[i];
            for (int j = 0; j < i; j++)
            {
                Ring other = rings[j];
                if (
                    Math.Abs(other.Area) > Math.Abs(ring.Area)
                    && other.BoundsContain(ring)
                    && Contains(other, ring, touchDistance)
                )
                {
                    ring.Depth++;
                    // The later a ring around it comes, the smaller and nearer it is.
                    ring.Parent = other;
                }
            }

            if (ring.IsHole)
            {
                Debug.Assert(ring.Parent is { IsHole: false });
                ring.Parent!.Holes.Add(ring);
            }

            // Outer rings run counter-clockwise on the canvas, where the shoelace sum is negative.
            if (ring.IsHole == ring.Area < 0)
                ring.Reverse();
        }
    }

    // Whether the ring lies inside the container. They do not cross, so any point of the ring off the
    // container's boundary decides; a point where they touch decides nothing and is skipped.
    private static bool Contains(Ring container, Ring ring, double touchDistance)
    {
        List<Vector2> points = ring.Points;
        foreach (Vector2 point in points)
        {
            if (container.Locate(new DPoint(point.X, point.Y), touchDistance) is { } inside)
                return inside;
        }

        // Every point touches the container, as a hole whose corners touch each side of a square does, so the
        // middle of an edge decides.
        for (int i = 0; i < points.Count; i++)
        {
            Vector2 a = points[i];
            Vector2 b = points[(i + 1) % points.Count];
            if (
                container.Locate(new DPoint(((double)a.X + b.X) / 2, ((double)a.Y + b.Y) / 2), touchDistance) is
                { } inside
            )
                return inside;
        }

        return false;
    }

    private readonly record struct DPoint(double X, double Y)
    {
        public double LengthSquared => X * X + Y * Y;

        public double Length => Math.Sqrt(LengthSquared);

        public static DPoint operator +(DPoint a, DPoint b) => new(a.X + b.X, a.Y + b.Y);

        public static DPoint operator -(DPoint a, DPoint b) => new(a.X - b.X, a.Y - b.Y);

        public static DPoint operator *(DPoint a, double s) => new(a.X * s, a.Y * s);
    }

    private sealed class Ring
    {
        public Ring(List<Vector2> points)
        {
            Points = points;
            MinX = MinY = float.PositiveInfinity;
            MaxX = MaxY = float.NegativeInfinity;
            Vector2 origin = points[0];
            double sum = 0;
            for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
            {
                Vector2 p = points[j];
                Vector2 q = points[i];
                // Relative to the first point, so that far coordinates do not cancel out the area.
                sum +=
                    ((double)p.X - origin.X) * ((double)q.Y - origin.Y)
                    - ((double)q.X - origin.X) * ((double)p.Y - origin.Y);
                MinX = Math.Min(MinX, q.X);
                MinY = Math.Min(MinY, q.Y);
                MaxX = Math.Max(MaxX, q.X);
                MaxY = Math.Max(MaxY, q.Y);
            }

            Area = sum / 2;
        }

        public List<Vector2> Points { get; }

        // Half the shoelace sum: negative when the ring runs counter-clockwise on the canvas.
        public double Area { get; private set; }

        public float MinX { get; }

        public float MinY { get; }

        public float MaxX { get; }

        public float MaxY { get; }

        public double Extent => Math.Max((double)MaxX - MinX, (double)MaxY - MinY);

        public double MaxAbsoluteCoordinate =>
            Math.Max(Math.Max(Math.Abs(MinX), Math.Abs(MaxX)), Math.Max(Math.Abs(MinY), Math.Abs(MaxY)));

        // The number of rings around this one: even for an outer ring, odd for a hole.
        public int Depth { get; set; }

        public bool IsHole => Depth % 2 == 1;

        public Ring? Parent { get; set; }

        public List<Ring> Holes { get; } = [];

        // For a ring of a band: whether it comes from the inner outline, and whether the band must nest it as a hole.
        public bool IsInner { get; init; }

        public bool IsHoleOfBand { get; init; }

        public bool BoundsContain(Ring other)
        {
            return MinX <= other.MinX && MinY <= other.MinY && MaxX >= other.MaxX && MaxY >= other.MaxY;
        }

        public void Reverse()
        {
            Points.Reverse();
            Area = -Area;
        }

        // Whether the point is inside the ring, or null when it is within touchDistance of the ring.
        public bool? Locate(DPoint point, double touchDistance)
        {
            bool inside = false;
            double limit = touchDistance * touchDistance;
            for (int i = 0, j = Points.Count - 1; i < Points.Count; j = i++)
            {
                var a = new DPoint(Points[j].X, Points[j].Y);
                var b = new DPoint(Points[i].X, Points[i].Y);
                if (DistanceSquared(point, a, b) <= limit)
                    return null;

                if ((a.Y > point.Y) != (b.Y > point.Y) && point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X)
                {
                    inside = !inside;
                }
            }

            return inside;
        }
    }

    // The squared distance from the point to the segment from a to b.
    private static double DistanceSquared(DPoint point, DPoint a, DPoint b)
    {
        DPoint edge = b - a;
        double length = edge.LengthSquared;
        double t = length > 0 ? Math.Clamp(((point.X - a.X) * edge.X + (point.Y - a.Y) * edge.Y) / length, 0, 1) : 0;
        return (point - (a + edge * t)).LengthSquared;
    }

    // An outer ring and its holes, triangulated together. Points are kept as ids of their positions, so where
    // rings touch they share the point.
    private sealed class Polygon
    {
        // Rounds of Conform at most; each one settles every mismatch it can see.
        private const int MaxConformRounds = 32;

        private readonly double _touchDistance;
        private readonly Dictionary<Vector2, int> _ids = [];
        private readonly List<Vector2> _positions = [];
        private readonly List<List<int>> _rings = [];
        private readonly List<int> _triangles = [];

        // For each point, whether a ring of a band's inner outline brought it.
        private readonly List<bool> _inner = [];

        public Polygon(Ring outer, double touchDistance)
        {
            _touchDistance = touchDistance;
            AddRing(outer);
            foreach (Ring hole in outer.Holes)
                AddRing(hole);
        }

        public void Triangulate()
        {
            int count = 0;
            foreach (List<int> ring in _rings)
                count += ring.Count;

            var data = new double[count * 2];
            var ids = new int[count];
            var holeIndices = new int[_rings.Count - 1];
            int k = 0;
            for (int r = 0; r < _rings.Count; r++)
            {
                if (r > 0)
                    holeIndices[r - 1] = k;
                foreach (int id in _rings[r])
                {
                    data[k * 2] = _positions[id].X;
                    data[k * 2 + 1] = _positions[id].Y;
                    ids[k++] = id;
                }
            }

            List<int> triangles = Earcut.Triangulate(data, holeIndices);
            for (int t = 0; t < triangles.Count; t += 3)
            {
                int a = ids[triangles[t]];
                int b = ids[triangles[t + 1]];
                int c = ids[triangles[t + 2]];
                double cross = Cross(_positions[a], _positions[b], _positions[c]);
                // A triangle without area covers nothing; Conform closes the gap it leaves in the edges.
                if (cross == 0)
                    continue;
                if (cross > 0)
                    (b, c) = (c, b);
                _triangles.Add(a);
                _triangles.Add(b);
                _triangles.Add(c);
            }

            Conform();
        }

        public void AppendTo(List<Vector2> points, List<ExtrusionRing> rings, List<int> triangles)
        {
            if (_triangles.Count == 0)
                return;

            var indices = new int[_positions.Count];
            Array.Fill(indices, -1);
            for (int r = 0; r < _rings.Count; r++)
            {
                List<int> ring = _rings[r];
                rings.Add(new ExtrusionRing(points.Count, ring.Count, r > 0));
                foreach (int id in ring)
                {
                    if (indices[id] < 0)
                        indices[id] = points.Count;
                    points.Add(_positions[id]);
                }
            }

            foreach (int id in _triangles)
            {
                Debug.Assert(indices[id] >= 0, "Every corner of a triangle is a ring point.");
                triangles.Add(indices[id]);
            }
        }

        // Makes the triangles of a band span from one outline to the other, where earcut leaves them to run along
        // one. Earcut clips ears off a ring for as long as no point lies in them, so along a curve it leaves
        // triangles whose corners are all on one outline, reaching up to the band's width into it: a flat ledge
        // where the band should slope. Ring edges are never turned, so the band stays closed by its rings.
        public void SpanSides()
        {
            var owners = new Dictionary<ExtrusionEdge, int>(_triangles.Count);
            var pending = new Stack<ExtrusionEdge>();
            for (int t = 0; t < _triangles.Count; t += 3)
            {
                for (int e = 0; e < 3; e++)
                {
                    int from = _triangles[t + e];
                    int to = _triangles[t + (e + 1) % 3];
                    owners[new(from, to)] = t;
                    pending.Push(new(from, to));
                }
            }

            // First toward the Delaunay triangulation, which pairs the points of two rings that run side by side
            // and so undoes the fans earcut draws from one point. An edge is turned when the corners opposite it
            // see it under more than half a turn together. Every such turn brings the triangulation nearer, so
            // they end; the count only bounds what rounding could add.
            for (int turns = _triangles.Count * 8; turns > 0 && pending.TryPop(out ExtrusionEdge edge); )
            {
                if (FindQuad(edge, out Quad quad) && OppositeAnglesExceedHalfATurn(quad) && Turn(quad))
                    turns--;
            }

            // Then every edge that still joins two points of one outline is turned when that joins the two
            // outlines instead: the Delaunay triangulation keeps a triangle on a tight curve's points when the
            // other outline is farther from them than they are from each other. Each turn leaves one such edge
            // fewer, so these end too.
            pending.Clear();
            foreach (ExtrusionEdge edge in owners.Keys)
            {
                if (_inner[edge.From] == _inner[edge.To])
                    pending.Push(edge);
            }

            while (pending.TryPop(out ExtrusionEdge edge))
            {
                if (
                    _inner[edge.From] == _inner[edge.To]
                    && FindQuad(edge, out Quad quad)
                    && _inner[quad.W] != _inner[quad.X]
                )
                    Turn(quad);
            }

            // The two triangles on the edge from u to v, which run u, v, w and v, u, x.
            bool FindQuad(ExtrusionEdge edge, out Quad quad)
            {
                int u = edge.From;
                int v = edge.To;
                // A ring edge has no triangle on its other side, and an edge turned earlier is gone.
                if (!owners.TryGetValue(edge, out int t) || !owners.TryGetValue(edge.Reversed, out int other))
                {
                    quad = default;
                    return false;
                }

                quad = new Quad(u, v, Third(t, u, v), Third(other, u, v), t, other);
                return true;
            }

            bool OppositeAnglesExceedHalfATurn(Quad quad)
            {
                Vector2 u = _positions[quad.U],
                    v = _positions[quad.V],
                    w = _positions[quad.W],
                    x = _positions[quad.X];
                double sineAtW = Math.Abs(Cross(w, u, v)),
                    cosineAtW = Dot(w, u, v);
                double sineAtX = Math.Abs(Cross(x, u, v)),
                    cosineAtX = Dot(x, u, v);
                double lengths = Math.Sqrt(
                    ((sineAtW * sineAtW) + (cosineAtW * cosineAtW)) * ((sineAtX * sineAtX) + (cosineAtX * cosineAtX))
                );
                // The sine of the two angles' sum, with a margin so that points on one circle are left alone.
                return (sineAtW * cosineAtX) + (cosineAtW * sineAtX) < -1e-9 * lengths;
            }

            // Turns the edge from u to v into one from w to x when the triangles then keep their turn, which they
            // do when the four corners, which run u, x, v, w, bound a convex area.
            bool Turn(Quad quad)
            {
                (int u, int v, int w, int x) = (quad.U, quad.V, quad.W, quad.X);
                if (
                    owners.ContainsKey(new(w, x))
                    || owners.ContainsKey(new(x, w))
                    || !(Cross(_positions[u], _positions[x], _positions[w]) < 0)
                    || !(Cross(_positions[x], _positions[v], _positions[w]) < 0)
                )
                {
                    return false;
                }

                owners.Remove(new(u, v));
                owners.Remove(new(v, u));
                Set(quad.T, u, x, w);
                Set(quad.Other, x, v, w);
                return true;
            }

            void Set(int t, int a, int b, int c)
            {
                _triangles[t] = a;
                _triangles[t + 1] = b;
                _triangles[t + 2] = c;
                for (int e = 0; e < 3; e++)
                {
                    int from = _triangles[t + e];
                    int to = _triangles[t + (e + 1) % 3];
                    owners[new(from, to)] = t;
                    pending.Push(new(from, to));
                }
            }

            int Third(int t, int u, int v)
            {
                return _triangles[t] != u && _triangles[t] != v ? _triangles[t]
                    : _triangles[t + 1] != u && _triangles[t + 1] != v ? _triangles[t + 1]
                    : _triangles[t + 2];
            }

            static double Dot(Vector2 corner, Vector2 a, Vector2 b)
            {
                return (((double)a.X - corner.X) * ((double)b.X - corner.X))
                    + (((double)a.Y - corner.Y) * ((double)b.Y - corner.Y));
            }
        }

        // Two triangles that share the edge from U to V: T runs U, V, W and Other runs V, U, X.
        private readonly record struct Quad(int U, int V, int W, int X, int T, int Other);

        // Whether the triangles cover the polygon exactly: no two run an edge the same way, and the edges that only
        // one triangle runs are the ring edges, each in the ring's direction.
        public bool IsClosedByItsRings()
        {
            var faceEdges = new HashSet<ExtrusionEdge>(_triangles.Count);
            for (int t = 0; t < _triangles.Count; t += 3)
            {
                for (int e = 0; e < 3; e++)
                {
                    if (!faceEdges.Add(new(_triangles[t + e], _triangles[t + (e + 1) % 3])))
                        return false;
                }
            }

            int ringEdges = 0;
            foreach (List<int> ring in _rings)
            {
                for (int i = 0; i < ring.Count; i++)
                {
                    int from = ring[i];
                    int to = ring[(i + 1) % ring.Count];
                    if (!faceEdges.Contains(new(from, to)) || faceEdges.Contains(new(to, from)))
                        return false;

                    ringEdges++;
                }
            }

            int unpaired = 0;
            foreach (ExtrusionEdge edge in faceEdges)
            {
                if (!faceEdges.Contains(edge.Reversed))
                    unpaired++;
            }

            return unpaired == ringEdges;
        }

        private void AddRing(Ring source)
        {
            var ring = new List<int>(source.Points.Count);
            foreach (Vector2 point in source.Points)
            {
                if (!_ids.TryGetValue(point, out int id))
                {
                    id = _positions.Count;
                    _ids.Add(point, id);
                    _positions.Add(point);
                    _inner.Add(source.IsInner);
                }

                ring.Add(id);
            }

            _rings.Add(ring);
        }

        // Makes the triangulation conforming. Earcut drops points that come in line with their neighbours as it
        // clips, which leaves them inside a triangle edge, and Simplify can leave a point of one ring inside an
        // edge of another where they touch. Each round compares the edges the triangles leave unpaired with the
        // ring edges, and splits the edges of either kind that a point of the other lies inside.
        private void Conform()
        {
            for (int round = 0; round < MaxConformRounds; round++)
            {
                var faceEdges = new Dictionary<ExtrusionEdge, int>(_triangles.Count);
                for (int t = 0; t < _triangles.Count; t += 3)
                {
                    for (int e = 0; e < 3; e++)
                        faceEdges.TryAdd(new(_triangles[t + e], _triangles[t + (e + 1) % 3]), t);
                }

                var ringEdges = new HashSet<ExtrusionEdge>();
                foreach (List<int> ring in _rings)
                {
                    for (int i = 0; i < ring.Count; i++)
                        ringEdges.Add(new(ring[i], ring[(i + 1) % ring.Count]));
                }

                var unpairedFaceEdges = new List<ExtrusionEdge>();
                foreach (ExtrusionEdge edge in faceEdges.Keys)
                {
                    if (!faceEdges.ContainsKey(edge.Reversed) && !ringEdges.Contains(edge))
                        unpairedFaceEdges.Add(edge);
                }

                var unpairedRingEdges = new HashSet<ExtrusionEdge>();
                foreach (ExtrusionEdge edge in ringEdges)
                {
                    if (!faceEdges.ContainsKey(edge))
                        unpairedRingEdges.Add(edge);
                }

                if (unpairedFaceEdges.Count == 0 && unpairedRingEdges.Count == 0)
                    return;

                // A point inside an unpaired edge is the end of an unpaired edge on the other side of it.
                var candidates = new HashSet<int>();
                foreach (ExtrusionEdge edge in unpairedFaceEdges.Concat(unpairedRingEdges))
                {
                    candidates.Add(edge.From);
                    candidates.Add(edge.To);
                }

                bool changed = SplitRingEdges(unpairedRingEdges, candidates);
                changed |= SplitTriangles(unpairedFaceEdges, faceEdges, candidates);
                if (!changed)
                    return;
            }
        }

        private bool SplitRingEdges(HashSet<ExtrusionEdge> edges, HashSet<int> candidates)
        {
            bool changed = false;
            var inside = new List<(double T, int Id)>();
            for (int r = 0; r < _rings.Count; r++)
            {
                List<int> ring = _rings[r];
                List<int>? split = null;
                for (int i = 0; i < ring.Count; i++)
                {
                    int a = ring[i];
                    int b = ring[(i + 1) % ring.Count];
                    split?.Add(a);
                    if (!edges.Contains(new(a, b)))
                        continue;

                    FindInside(a, b, candidates, inside);
                    if (inside.Count == 0)
                        continue;

                    split ??= ring.GetRange(0, i + 1);
                    foreach ((_, int id) in inside)
                        split.Add(id);
                    changed = true;
                }

                if (split != null)
                    _rings[r] = split;
            }

            return changed;
        }

        private bool SplitTriangles(
            List<ExtrusionEdge> edges,
            Dictionary<ExtrusionEdge, int> owners,
            HashSet<int> candidates
        )
        {
            bool changed = false;
            // A triangle is split once a round; the next round sees its pieces.
            var split = new HashSet<int>();
            var inside = new List<(double T, int Id)>();
            foreach (ExtrusionEdge edge in edges)
            {
                int t = owners[edge];
                if (split.Contains(t))
                    continue;

                int u = edge.From;
                int v = edge.To;
                FindInside(u, v, candidates, inside);
                if (inside.Count == 0)
                    continue;

                int w =
                    _triangles[t] != u && _triangles[t] != v ? _triangles[t]
                    : _triangles[t + 1] != u && _triangles[t + 1] != v ? _triangles[t + 1]
                    : _triangles[t + 2];

                // (u, v, w) keeps the triangle's turn, and so do the pieces (u, p1, w), (p1, p2, w) ... (pn, v, w).
                int from = u;
                bool first = true;
                foreach (int to in inside.Select(static p => p.Id).Append(v))
                {
                    if (first)
                    {
                        _triangles[t] = from;
                        _triangles[t + 1] = to;
                        _triangles[t + 2] = w;
                        first = false;
                    }
                    else
                    {
                        _triangles.Add(from);
                        _triangles.Add(to);
                        _triangles.Add(w);
                    }

                    from = to;
                }

                split.Add(t);
                changed = true;
            }

            return changed;
        }

        // Collects the candidates that lie inside the edge from a to b, ordered from a.
        private void FindInside(int a, int b, HashSet<int> candidates, List<(double T, int Id)> inside)
        {
            inside.Clear();
            var start = new DPoint(_positions[a].X, _positions[a].Y);
            var end = new DPoint(_positions[b].X, _positions[b].Y);
            DPoint edge = end - start;
            double length = edge.LengthSquared;
            double limit = _touchDistance * _touchDistance;
            foreach (int id in candidates)
            {
                if (id == a || id == b)
                    continue;

                var point = new DPoint(_positions[id].X, _positions[id].Y);
                double t = ((point.X - start.X) * edge.X + (point.Y - start.Y) * edge.Y) / length;
                if (t > 0 && t < 1 && (point - (start + edge * t)).LengthSquared <= limit)
                    inside.Add((t, id));
            }

            inside.Sort(static (x, y) => x.T.CompareTo(y.T));
        }
    }
}
