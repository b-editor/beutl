using System.Numerics;
using SkiaSharp;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The outlines of a bevel cut inward from the edge of an <see cref="ExtrusionOutline"/>: the area the bevel
/// leaves flat, and the band between that area and the outline, which the bevel slopes across.
/// </summary>
/// <remarks>
/// <para>
/// The flat area is what lies farther than <see cref="Size"/> from the outline's rings. Parts of the outline
/// narrower than twice the size have none, so the band covers them from side to side. There the bevels of the two
/// sides meet in a ridge before they reach their size, and the band has points along it: see
/// <see cref="ExtrusionBandRoof"/>.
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

    // A corner of the flat area inside a concave corner of the outline stays sharp while the outline turns by less
    // than about 151 degrees there, and is cut off beyond that, as a stroke's miter is.
    private const float MiterLimit = 4;

    private ExtrusionBevel(
        float size, ExtrusionOutline? inner, ExtrusionOutline band, bool[] bandRingsAreInner, ExtrusionBandRoof? roof)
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

        using SKPath innerPath = CreateInnerPath(outline, size);

        // The path comes from a path operation, which leaves nothing to resolve.
        ExtrusionOutline? inner = innerPath.IsEmpty
            ? null
            : ExtrusionOutline.Create(innerPath, ExtrusionOutline.DefaultTolerance, static path => path);
        if (inner == null)
            return Create(size, null, outline, new bool[outline.Rings.Length]);

        ExtrusionOutline? band = ExtrusionOutline.CreateBand(outline, inner, out bool[] innerRings);
        return band == null ? null : Create(size, inner, band, innerRings);
    }

    private static ExtrusionBevel Create(float size, ExtrusionOutline? inner, ExtrusionOutline band, bool[] innerRings)
    {
        return new ExtrusionBevel(size, inner, band, innerRings, ExtrusionBandRoof.Create(band, innerRings, size));
    }

    // The area farther than the size from the outline's rings: each outer ring with its holes, less a stroke of
    // twice the size along them. The outline's polygons are stroked, not the curves they came from, so the result
    // follows the points the walls stand on.
    private static SKPath CreateInnerPath(ExtrusionOutline outline, float size)
    {
        using var result = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        ExtrusionRing[] rings = outline.Rings;
        for (int first = 0; first < rings.Length;)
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
                using SKPath? inner = Inset(polygon, size) ?? InsetInTwoSteps(polygon, size);
                if (inner != null)
                    result.AddPath(inner);
            }

            first = end;
        }

        return result.Detach();
    }

    // The area of the polygon farther than the size from its contours, or null when the path operations fail.
    private static SKPath? Inset(SKPath polygon, float size)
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
        using SKPath stroke = builder.Detach();

        // A stroke thicker than the features it runs along overlaps itself in many small loops, which a path
        // operation on two paths fails on far more often than one that only resolves the stroke. So the stroke is
        // resolved first, and taken as it is when that fails.
        using SKPath? resolved = stroke.Simplify();
        return (resolved != null ? polygon.Op(resolved, SKPathOp.Difference) : null)
            ?? polygon.Op(stroke, SKPathOp.Difference);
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
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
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
            ReadOnlySpan<Vector2> points = outline.Points.AsSpan(ring.Start, ring.Count);
            builder.MoveTo(points[0].X, points[0].Y);
            for (int i = 1; i < points.Length; i++)
                builder.LineTo(points[i].X, points[i].Y);
            builder.Close();
        }

        return builder.Detach();
    }
}
