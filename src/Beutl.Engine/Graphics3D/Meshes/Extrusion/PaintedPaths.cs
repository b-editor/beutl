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
        if (_paths.Count == 0)
            return null;

        // Each path keeps its own fill type until the union resolves it. A single path is left for ExtrusionOutline
        // to resolve, which spares the union's simplification.
        if (_paths.Count == 1)
            return new SKPath(_paths[0]);

        using var builder = new SKPath.OpBuilder();
        foreach (SKPath path in _paths)
        {
            builder.Add(path, SKPathOp.Union);
        }

        var result = new SKPath();
        if (builder.Resolve(result))
            return result;

        result.Dispose();
        return null;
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
