using System.Runtime.InteropServices;
using SkiaSharp;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The paths 2D drawables paint, fill and stroke, in the order they paint them and in the coordinates of the canvas
/// they are laid out on.
/// </summary>
/// <remarks>
/// <see cref="PaintedArea"/> collects them. They stay apart until <see cref="Unite"/>, so what is painted now can be
/// compared with what was painted before without uniting either.
/// </remarks>
internal sealed class PaintedPaths : IDisposable
{
    private readonly List<SKPath> _paths;

    /// <summary>Creates the paths of drawables that paint nothing.</summary>
    public PaintedPaths()
        : this([])
    {
    }

    /// <param name="paths">The paths, which this instance takes over and disposes.</param>
    internal PaintedPaths(List<SKPath> paths)
    {
        _paths = paths;
    }

    /// <summary>
    /// Gets whether <paramref name="other"/> holds the same paths in the same order: the same fill type, verbs,
    /// points and conic weights, bit for bit.
    /// </summary>
    public bool Matches(PaintedPaths other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (_paths.Count != other._paths.Count)
            return false;

        for (int i = 0; i < _paths.Count; i++)
        {
            if (!AreSame(_paths[i], other._paths[i]))
                return false;
        }

        return true;
    }

    /// <summary>Unites the paths into the area they paint together.</summary>
    /// <returns>A path the caller owns, or null when nothing is painted or the union fails.</returns>
    public SKPath? Unite()
    {
        return Unite(static (a, b) => a.Op(b, SKPathOp.Union));
    }

    /// <param name="unite">
    /// Returns the union of two paths, each read with its own fill type, or null when it cannot.
    /// </param>
    internal SKPath? Unite(Func<SKPath, SKPath, SKPath?> unite)
    {
        ArgumentNullException.ThrowIfNull(unite);
        return _paths.Count == 0 ? null : Unite(0, _paths.Count, unite);
    }

    // The union of the count paths from start, as the union of its two halves. Uniting the paths one after another
    // would run every operation over all that is united so far, which takes seconds for a few hundred paths.
    // SKPath.OpBuilder is not used: unless the bounds of a path that is not convex meet those of a path before it,
    // it rewinds every path and resolves them appended to each other, which fills the holes of a glyph that hold
    // further contours and lets a convex path cut what it overlaps.
    private SKPath? Unite(int start, int count, Func<SKPath, SKPath, SKPath?> unite)
    {
        // Each path keeps its own fill type until an operation resolves it. A single path is left for
        // ExtrusionOutline to resolve, which spares a simplification.
        if (count == 1)
            return new SKPath(_paths[start]);

        int half = count / 2;
        using SKPath? first = Unite(start, half, unite);
        if (first == null)
            return null;

        using SKPath? second = Unite(start + half, count - half, unite);
        if (second == null)
            return null;

        return Unite(first, second, unite);
    }

    // A path operation on two paths can fail where it succeeds once each path's own overlaps are resolved, as
    // ExtrusionBevel found on strokes that overlap themselves in many small loops.
    private static SKPath? Unite(SKPath first, SKPath second, Func<SKPath, SKPath, SKPath?> unite)
    {
        if (unite(first, second) is { } united)
            return united;

        using SKPath? resolvedFirst = first.Simplify();
        using SKPath? resolvedSecond = second.Simplify();
        return resolvedFirst != null && resolvedSecond != null ? unite(resolvedFirst, resolvedSecond) : null;
    }

    public void Dispose()
    {
        foreach (SKPath path in _paths)
        {
            path.Dispose();
        }

        _paths.Clear();
    }

    // SkiaSharp gives a path's verbs and conic weights only through an iterator, so the two are walked side by side.
    private static bool AreSame(SKPath a, SKPath b)
    {
        if (a.FillType != b.FillType || a.VerbCount != b.VerbCount || a.PointCount != b.PointCount)
            return false;

        using SKPath.RawIterator left = a.CreateRawIterator();
        using SKPath.RawIterator right = b.CreateRawIterator();
        Span<SKPoint> leftPoints = stackalloc SKPoint[4];
        Span<SKPoint> rightPoints = stackalloc SKPoint[4];
        while (true)
        {
            SKPathVerb verb = left.Next(leftPoints);
            if (right.Next(rightPoints) != verb)
                return false;

            // A verb fills only the points it has; the others are left over from the verbs before it.
            int count = verb switch
            {
                SKPathVerb.Move => 1,
                SKPathVerb.Line => 2,
                SKPathVerb.Quad or SKPathVerb.Conic => 3,
                SKPathVerb.Cubic => 4,
                _ => 0,
            };
            if (!MemoryMarshal.AsBytes(leftPoints[..count]).SequenceEqual(MemoryMarshal.AsBytes(rightPoints[..count])))
                return false;

            if (verb == SKPathVerb.Conic
                && BitConverter.SingleToInt32Bits(left.ConicWeight()) != BitConverter.SingleToInt32Bits(right.ConicWeight()))
            {
                return false;
            }

            if (verb == SKPathVerb.Done)
                return true;
        }
    }
}
