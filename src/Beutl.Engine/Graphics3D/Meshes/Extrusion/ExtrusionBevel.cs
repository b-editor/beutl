using System.Numerics;
using SkiaSharp;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The outlines of a bevel cut inward from the edge of an <see cref="ExtrusionOutline"/>: the area the bevel
/// leaves flat, and the band between that area and the outline, which the bevel slopes across.
/// </summary>
/// <remarks>
/// <para>
/// The flat area is what a mitred inward offset of the outline by <see cref="Size"/> leaves: the offset whose
/// creases <see cref="ExtrusionRoof"/> follows. Parts of the outline narrower than twice the size have none, so the
/// band covers them from side to side. There the bevels of the two sides meet in a ridge before they reach their
/// size, and the band has points along it: see <see cref="ExtrusionBandRoof"/>.
/// </para>
/// <para>
/// The outline's own rings bound the band on the outside, so the silhouette of a bevelled solid is the outline's.
/// </para>
/// </remarks>
internal sealed class ExtrusionBevel
{
    private ExtrusionBandSteps? _bandSteps;

    /// <summary>
    /// The smallest size a bevel is built for. A smaller one would bring the flat area's rings within rounding of
    /// the outline's, and is far below what shows.
    /// </summary>
    public const float MinSize = 0.05f;

    // A corner of the flat area inside a concave corner of the outline stays sharp however far its miter reaches, as
    // the roof's creases do, or the two disagree beside a sharp notch. The stroke cuts a miter off only where the
    // outline turns back to within about a tenth of a degree.
    private const float MiterLimit = 1000;

    // The edges of a ring that are stroked together when the stroke along the whole ring does not resolve.
    private const int EdgesPerPiece = 4;

    private ExtrusionBevel(
        float size,
        ExtrusionOutline? inner,
        ExtrusionOutline band,
        bool[] bandRingsAreInner,
        ExtrusionBandRoof? roof
    )
    {
        Size = size;
        Inner = inner;
        Band = roof?.Band ?? band;
        BandRingsAreInner = bandRingsAreInner;
        BandHeights = roof?.Heights;
        BandCorners = ExtrusionBandCorners.Create(Band, bandRingsAreInner, size, roof);
    }

    /// <summary>
    /// Gets how far the bevel reaches inward from the outline, in the outline's units.
    /// </summary>
    public float Size { get; }

    /// <summary>
    /// Gets the area the bevel leaves flat, or null when no point of the outline lies that far inside it.
    /// </summary>
    public ExtrusionOutline? Inner { get; }

    /// <summary>
    /// Gets the band between the outline and <see cref="Inner"/>. Its rings are the rings of both, point for
    /// point, and without <see cref="Inner"/> those of the outline. Where the bevels meet below their size it
    /// has points inside it as well, after the rings'.
    /// </summary>
    public ExtrusionOutline Band { get; }

    /// <summary>
    /// Gets, for each ring of <see cref="Band"/>, whether it is a ring of <see cref="Inner"/> and not of the
    /// outline. The array is shared; do not modify it.
    /// </summary>
    public bool[] BandRingsAreInner { get; }

    /// <summary>
    /// Gets the height of each point of <see cref="Band"/>, from zero on the outline to <see cref="Size"/> on
    /// <see cref="Inner"/>, or null when every point of the band is on one of the two. The array is shared; do not
    /// modify it.
    /// </summary>
    public float[]? BandHeights { get; }

    /// <summary>
    /// Gets the vertices the bevels of <see cref="Band"/> are built from, with their normals on the canvas. They
    /// are chosen here, with the outlines, so a change of a depth only moves them.
    /// </summary>
    public ExtrusionBandCorners BandCorners { get; }

    /// <summary>
    /// Gets the vertices the bevels of <see cref="Band"/> are built from when their profile is rounded. Only a
    /// rounded bevel needs them, so they are made when one first asks, and kept: like <see cref="BandCorners"/>,
    /// they follow from the outlines and the size alone.
    /// </summary>
    public ExtrusionBandSteps BandSteps => _bandSteps ??= ExtrusionBandSteps.Create(this);

    /// <summary>
    /// Creates the outlines of a bevel of <paramref name="size"/> on <paramref name="outline"/>.
    /// </summary>
    /// <returns>
    /// The bevel, or null when the size is below <see cref="MinSize"/> or not a number, or the outlines cannot be
    /// built, in which case the solid is built without a bevel.
    /// </returns>
    public static ExtrusionBevel? Create(ExtrusionOutline outline, float size)
    {
        ArgumentNullException.ThrowIfNull(outline);
        if (!(size >= MinSize))
            return null;

        // The flat face is where the mitred offset that makes the creases reaches the full size, so the two agree.
        // A stroke cut off the outline gives nearly the same face, but measures from the edges where the offset
        // measures from their lines, and the two part beside a short edge. It stands in where the offset cannot be
        // followed.
        if (TryCreateInnerFromRoof(outline, size, out ExtrusionOutline? roofInner))
        {
            if (roofInner == null)
                return Create(size, null, outline, new bool[outline.Rings.Length]);

            ExtrusionOutline? roofBand = ExtrusionOutline.CreateBand(outline, roofInner, out bool[] roofRings);
            if (roofBand != null)
                return Create(size, roofInner, roofBand, roofRings);
        }

        using SKPath innerPath = CreateInnerPath(outline, size);

        // The path comes from a path operation, which leaves nothing to resolve.
        ExtrusionOutline? inner = innerPath.IsEmpty ? null : ExtrusionOutline.CreateFromResolved(innerPath);
        if (inner == null)
            return Create(size, null, outline, new bool[outline.Rings.Length]);

        ExtrusionOutline? band = ExtrusionOutline.CreateBand(outline, inner, out bool[] innerRings);
        return band == null ? null : Create(size, inner, band, innerRings);
    }

    private static ExtrusionBevel Create(float size, ExtrusionOutline? inner, ExtrusionOutline band, bool[] innerRings)
    {
        return new ExtrusionBevel(size, inner, band, innerRings, ExtrusionBandRoof.Create(band, innerRings, size));
    }

    // The area the mitred inward offset of the outline leaves at the size: the rings its front makes there, or null
    // when nothing reaches the size. False when the offset cannot be followed.
    private static bool TryCreateInnerFromRoof(ExtrusionOutline outline, float size, out ExtrusionOutline? inner)
    {
        inner = null;
        var all = new bool[outline.Rings.Length];
        Array.Fill(all, true);
        if (ExtrusionRoof.Create(outline, all, size) is not { TopRings: { } rings } roof)
            return false;

        using var builder = new SKPathBuilder { FillType = SKPathFillType.Winding };
        foreach (int[] ring in rings)
        {
            // Less than three points enclose nothing.
            if (ring.Length < 3)
                continue;

            builder.MoveTo(roof.Tops[ring[0]].X, roof.Tops[ring[0]].Y);
            for (int i = 1; i < ring.Length; i++)
                builder.LineTo(roof.Tops[ring[i]].X, roof.Tops[ring[i]].Y);
            builder.Close();
        }

        using SKPath path = builder.Detach();
        if (path.IsEmpty)
            return true;

        // The rings may touch where the front split at the size, which the union resolves.
        if (PathUnion.Unite([path], ExtrusionOutline.DefaultTolerance) is not { } united)
            return false;
        if (united.Count == 0)
            return true;

        using var resolved = new SKPathBuilder { FillType = SKPathFillType.Winding };
        foreach (Vector2[] ring in united)
        {
            KeepPointsInLine(ring);
            ExtrusionOutline.AppendContour(resolved, ring);
        }

        using SKPath resolvedPath = resolved.Detach();
        inner = ExtrusionOutline.CreateFromResolved(resolvedPath);
        return inner != null;
    }

    // An outline leaves out a point exactly in line with its neighbours, as earcut does, but a point of the front
    // there is where creases end, as where a crease meets a level edge of the flat face far from the origin, where
    // the floats of the edge's points are equal. Each such point moves off the line by about the least a float can,
    // across a level line and along X otherwise, so the creases find it.
    internal static void KeepPointsInLine(Vector2[] ring)
    {
        for (int i = 0; i < ring.Length; i++)
        {
            Vector2 previous = ring[(i + ring.Length - 1) % ring.Length],
                point = ring[i],
                next = ring[(i + 1) % ring.Length];
            // As the outline tells points in line: zero exactly when they are.
            if (point == previous || point == next || ExtrusionOutline.Area(previous, point, next) != 0)
                continue;

            // Beside zero the least step of a float is lost against the neighbours' coordinates, so the step is at
            // least that of the largest of them.
            float scale = Math.Max(
                Math.Max(
                    Math.Max(Math.Abs(previous.X), Math.Abs(previous.Y)),
                    Math.Max(Math.Abs(point.X), Math.Abs(point.Y))
                ),
                Math.Max(Math.Abs(next.X), Math.Abs(next.Y))
            );
            float least = MathF.ScaleB(scale, -22);
            ring[i] =
                previous.Y == point.Y
                    ? new Vector2(point.X, Math.Max(MathF.BitIncrement(point.Y), point.Y + least))
                    : new Vector2(Math.Max(MathF.BitIncrement(point.X), point.X + least), point.Y);
        }
    }

    // Where the offset cannot be followed: the area farther than the size from the outline's rings, each outer ring
    // with its holes less a stroke of twice the size along them. The outline's polygons are stroked, not the curves
    // they came from, so the result follows the points the walls stand on.
    private static SKPath CreateInnerPath(ExtrusionOutline outline, float size)
    {
        using var result = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        ExtrusionRing[] rings = outline.Rings;
        for (int first = 0; first < rings.Length; )
        {
            int end = first + 1;
            while (end < rings.Length && rings[end].IsHole)
                end++;

            // Nothing lies farther from an outer ring than half its smaller extent. Leaving such a part out here
            // also keeps a size beyond any shape, as an expression can give, away from the stroker.
            if (IsWiderThan(outline.Points.AsSpan(rings[first].Start, rings[first].Count), size * 2))
            {
                using SKPath polygon = CreatePath(outline, first, end);
                // A part whose path operations all fail gets no flat face. They fail where the stroke is thick
                // against the part's features, which is where the bevel leaves little or nothing flat anyway.
                using SKPath? inner = (end > first + 1 ? InsetRingByRing(polygon, outline, first, end, size) : null)
                    ?? Inset(polygon, size)
                    ?? InsetInTwoSteps(polygon, size);
                if (inner != null)
                    result.AddPath(inner);
            }

            first = end;
        }

        return result.Detach();
    }

    // As Inset, with the stroke along each ring resolved by itself. Resolved in one operation, the strokes along many
    // holes take far longer, and at times come back with parts missing although the operation reports no failure.
    private static SKPath? InsetRingByRing(
        SKPath polygon,
        ExtrusionOutline outline,
        int firstRing,
        int endRing,
        float size
    )
    {
        using var builder = new SKPathBuilder { FillType = SKPathFillType.Winding };
        for (int r = firstRing; r < endRing; r++)
        {
            ExtrusionRing ring = outline.Rings[r];
            if (!AppendStroke(builder, outline.Points.AsSpan(ring.Start, ring.Count), size))
                return null;
        }

        // The strokes of rings that lie close still overlap, which the difference resolves.
        using SKPath strokes = builder.Detach();
        return polygon.Op(strokes, SKPathOp.Difference);
    }

    // Adds the stroke along the ring, resolved. A stroke thicker than the ring's features overlaps itself in many small
    // loops and may not resolve. Then the ring is stroked in pieces of a few edges, which have hardly any.
    private static bool AppendStroke(SKPathBuilder builder, ReadOnlySpan<Vector2> ring, float size)
    {
        if (AppendStroke(builder, ring, closed: true, size))
            return true;

        // Each piece shares an edge with the next, so every corner has its join in one of them.
        Vector2[] points = [.. ring, ring[0], ring[1]];
        for (int first = 0; first < points.Length - 2; first += EdgesPerPiece - 1)
        {
            int end = Math.Min(first + EdgesPerPiece + 1, points.Length);
            if (!AppendStroke(builder, points.AsSpan(first..end), closed: false, size))
                return false;
        }

        return true;
    }

    private static bool AppendStroke(SKPathBuilder builder, ReadOnlySpan<Vector2> points, bool closed, float size)
    {
        using var line = new SKPathBuilder();
        ExtrusionOutline.AppendContour(line, points, closed);
        using SKPath path = line.Detach();
        using SKPath stroke = Stroke(path, size);
        using SKPath? resolved = stroke.Simplify();
        if (resolved == null)
            return false;

        ExtrusionOutline.AppendTurned(builder, resolved);
        return true;
    }

    // The area of the polygon farther than the size from its contours, or null when the path operations fail.
    private static SKPath? Inset(SKPath polygon, float size)
    {
        using SKPath stroke = Stroke(polygon, size);

        // A stroke thicker than the features it runs along overlaps itself in many small loops, which a path
        // operation on two paths fails on far more often than one that only resolves the stroke. So the stroke is
        // resolved first, and taken as it is when that fails.
        using SKPath? resolved = stroke.Simplify();
        return (resolved != null ? polygon.Op(resolved, SKPathOp.Difference) : null)
            ?? polygon.Op(stroke, SKPathOp.Difference);
    }

    private static SKPath Stroke(SKPath polygon, float size)
    {
        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = size * 2,
            // A miter keeps the flat area's corner sharp inside a concave corner of the outline, as it is inside a
            // convex one, where the two bevels meet in a crease. A round join would turn that crease into a fan.
            StrokeJoin = SKStrokeJoin.Miter,
            StrokeMiter = MiterLimit,
        };
        using var builder = new SKPathBuilder();
        paint.GetFillPath(polygon, builder);
        return builder.Detach();
    }

    // Half the size twice. The strokes are thinner against the features, so this can succeed where one step fails;
    // it differs from one step only where a corner is too sharp to stay sharp.
    private static SKPath? InsetInTwoSteps(SKPath polygon, float size)
    {
        using SKPath? half = Inset(polygon, size / 2);
        if (half == null)
            return null;

        return half.IsEmpty ? new SKPath() : Inset(half, size / 2);
    }

    private static bool IsWiderThan(ReadOnlySpan<Vector2> ring, float width)
    {
        float minX = float.PositiveInfinity,
            minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity,
            maxY = float.NegativeInfinity;
        foreach (Vector2 point in ring)
        {
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }

        return Math.Min(maxX - minX, maxY - minY) > width;
    }

    private static SKPath CreatePath(ExtrusionOutline outline, int firstRing, int endRing)
    {
        using var builder = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        for (int r = firstRing; r < endRing; r++)
        {
            ExtrusionRing ring = outline.Rings[r];
            ExtrusionOutline.AppendContour(builder, outline.Points.AsSpan(ring.Start, ring.Count));
        }

        return builder.Detach();
    }
}
