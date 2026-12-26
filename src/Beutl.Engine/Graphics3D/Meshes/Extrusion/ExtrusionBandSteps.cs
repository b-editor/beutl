using System.Numerics;
using System.Runtime.InteropServices;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The band of a bevel cut along lines of equal height, for a bevel with a rounded profile: the vertices the
/// curve needs on one side of the solid, and which of them each corner of each triangle takes. Like
/// <see cref="ExtrusionBandCorners"/>, it holds what the outlines decide and the depths do not.
/// </summary>
/// <remarks>
/// <para>
/// A rounded bevel is a quarter of an ellipse across the band: it leaves the wall along the wall at the outline
/// and arrives on the face along the face, <see cref="ExtrusionBevel.Size"/> inside the outline. Flat triangles
/// follow that curve in <see cref="Count"/> steps. Every triangle of the band is cut where its height passes a
/// level, and the levels lie at equal angles of the ellipse, closer together toward the outline, where the curve
/// turns fastest across the band. They depend on the size alone, so the cut is made once for the bevel's outlines
/// and a change of a depth only moves its vertices.
/// </para>
/// <para>
/// A cut adds points on the edges inside the band and nowhere else. An edge along a ring has one height from end
/// to end, so the rings keep their points and the band still meets the walls and the flat face point for point.
/// </para>
/// <para>
/// A vertex on a cut lies between two of <see cref="ExtrusionBandCorners.Vertices"/> and takes its normal on the
/// canvas from them. Where two triangles share those two, as along a curve, they share the vertices between them
/// and the bevel is smooth; where they do not, as on the two sides of a corner or a ridge, the crease stays.
/// </para>
/// <para>
/// On the outline the curve faces along the canvas, so a normal there has no part along Z that would keep it on the
/// outside of a triangle it fits badly. A corner there takes its triangle's own slope, or none when the triangle is
/// level, where the normal the chamfer has does not point its way, as beside a notch that is too sharp for a crease.
/// </para>
/// </remarks>
internal sealed class ExtrusionBandSteps
{
    /// <summary>
    /// The number of flat steps the curve is built from between the outline and the full size. Six keep the
    /// steps within a hundredth of the size of the curve.
    /// </summary>
    public const int Count = 6;

    // A level this share of the size from an end of an edge would cut a sliver off that end, as at a point of a
    // ridge that happens to lie at a level's height. The end stands for the level there.
    private const double NearAnEnd = 1e-4;

    // A normal on the outline fits a triangle when its cosine to the way the triangle descends is above this.
    private const double PointsItsWay = 1e-4;

    private ExtrusionBandSteps(Vertex[] vertices, int[] corners)
    {
        Vertices = vertices;
        Corners = corners;
    }

    /// <summary>Gets the vertices: those of the band's own corners first, then the ones on the cuts.</summary>
    public Vertex[] Vertices { get; }

    /// <summary>Gets the one of <see cref="Vertices"/> at each corner of each triangle, three by three. The
    /// triangles wind as the band's do.</summary>
    public int[] Corners { get; }

    /// <summary>
    /// Cuts the band of <paramref name="bevel"/>.
    /// </summary>
    public static ExtrusionBandSteps Create(ExtrusionBevel bevel)
    {
        ArgumentNullException.ThrowIfNull(bevel);
        var builder = new Builder(bevel);
        int[] corners = builder.BandCorners;
        for (int t = 0; t < corners.Length; t += 3)
            builder.Cut(corners[t], corners[t + 1], corners[t + 2]);

        return new ExtrusionBandSteps([.. builder.Vertices], [.. builder.Corners]);
    }

    /// <summary>
    /// A vertex of a rounded bevel.
    /// </summary>
    /// <param name="Position">Where it lies on the canvas.</param>
    /// <param name="NormalX">The X of the bevel's normal on the canvas there, away from the outline's area, or zero
    /// with <paramref name="NormalY"/> where the bevel is level.</param>
    /// <param name="NormalY">The Y of that normal.</param>
    /// <param name="Run">The distance on the canvas over which a flat chamfer would descend by the bevel's depth
    /// there.</param>
    /// <param name="Outward">The cosine of the angle of the ellipse the vertex lies at: one on the outline, where
    /// the bevel faces the way the wall does, and zero at the full size, where it faces the way the face does.</param>
    /// <param name="TowardFace">The sine of that angle, which is also the share of the bevel's depth the vertex
    /// has risen toward the face.</param>
    public readonly record struct Vertex(
        Vector2 Position,
        double NormalX,
        double NormalY,
        double Run,
        double Outward,
        double TowardFace
    );

    private sealed class Builder
    {
        private readonly Vector2[] _points;
        private readonly List<ExtrusionBandCorners.Vertex> _source;

        // The height of each vertex: of the point of each of the band's own, then of the level of each on a cut.
        private readonly List<double> _heights;

        // The heights of the levels between the outline and the full size, and the angle of each on the ellipse.
        private readonly double[] _levels = new double[Count - 1];
        private readonly double[] _cosines = new double[Count - 1];
        private readonly double[] _sines = new double[Count - 1];
        private readonly double _nearAnEnd;

        // The first vertex on the cuts of the edge between two of the band's own vertices.
        private readonly Dictionary<long, int> _cuts;

        public Builder(ExtrusionBevel bevel)
        {
            ExtrusionBandCorners corners = bevel.BandCorners;
            _points = bevel.Band.Points;
            _source = [.. corners.Vertices];
            BandCorners = [.. corners.Corners];
            FitTheOutline(bevel);
            double size = bevel.Size;
            _nearAnEnd = size * NearAnEnd;
            for (int k = 0; k < _levels.Length; k++)
            {
                double angle = (k + 1) * Math.PI / (2 * Count);
                _cosines[k] = Math.Cos(angle);
                _sines[k] = Math.Sin(angle);
                _levels[k] = size * (1 - _cosines[k]);
            }

            _heights = new List<double>(_source.Count * Count);
            Vertices = new List<Vertex>(_source.Count * Count);
            Corners = new List<int>(corners.Corners.Length * ((2 * Count) - 1));
            _cuts = new Dictionary<long, int>(corners.Corners.Length / 2);
            for (int i = 0; i < _source.Count; i++)
            {
                ExtrusionBandCorners.Vertex vertex = _source[i];
                int point = vertex.Point;
                double height = GetHeight(bevel, point);
                _heights.Add(height);

                // From the share of the size the point still lacks, not from the cosine: a size far beyond the
                // shape leaves that share too small to tell the cosine from one.
                double share = height / size;
                Vertices.Add(
                    new Vertex(
                        _points[point],
                        vertex.NormalX,
                        vertex.NormalY,
                        vertex.Run,
                        1 - share,
                        Math.Sqrt(share * (2 - share))
                    )
                );
            }
        }

        public List<Vertex> Vertices { get; }

        public List<int> Corners { get; }

        // The vertex at each corner of each of the band's triangles: those of the chamfer, but for the corners on
        // the outline whose normal does not fit the triangle.
        public int[] BandCorners { get; }

        private static double GetHeight(ExtrusionBevel bevel, int point)
        {
            return point >= bevel.BandCorners.RingPoints ? Math.Clamp(bevel.BandHeights![point], 0, bevel.Size)
                : bevel.BandCorners.PointsAreInner[point] ? bevel.Size
                : 0;
        }

        private static bool IsOnTheOutline(ExtrusionBevel bevel, int point)
        {
            return point < bevel.BandCorners.RingPoints && !bevel.BandCorners.PointsAreInner[point];
        }

        // Gives the corners on the outline whose normal does not point the way their triangle descends a vertex of
        // their own.
        private void FitTheOutline(ExtrusionBevel bevel)
        {
            for (int t = 0; t < BandCorners.Length; t += 3)
            {
                int a = _source[BandCorners[t]].Point;
                int b = _source[BandCorners[t + 1]].Point;
                int c = _source[BandCorners[t + 2]].Point;
                if (!IsOnTheOutline(bevel, a) && !IsOnTheOutline(bevel, b) && !IsOnTheOutline(bevel, c))
                    continue;

                (double X, double Y)? rise = ExtrusionBandRoof.Rise(
                    _points[a],
                    _points[b],
                    _points[c],
                    GetHeight(bevel, a),
                    GetHeight(bevel, b),
                    GetHeight(bevel, c)
                );
                if (rise is not { } up)
                    continue;

                double steepness = Math.Sqrt((up.X * up.X) + (up.Y * up.Y));
                (double x, double y) = steepness > 1e-9 ? (-up.X / steepness, -up.Y / steepness) : (0, 0);
                for (int i = t; i < t + 3; i++)
                {
                    ExtrusionBandCorners.Vertex vertex = _source[BandCorners[i]];
                    if (
                        !IsOnTheOutline(bevel, vertex.Point)
                        || (vertex.NormalX * x) + (vertex.NormalY * y) > PointsItsWay
                    )
                    {
                        continue;
                    }

                    BandCorners[i] = _source.Count;
                    _source.Add(vertex with { NormalX = x, NormalY = y });
                }
            }
        }

        // Adds the triangle with these three of the band's own vertices at its corners, in the pieces the levels
        // cut it into.
        public void Cut(int a, int b, int c)
        {
            // From the lowest corner to the highest. An exchange of two turns the triangle over.
            int low = a,
                middle = b,
                high = c;
            bool turned = false;
            if (_heights[low] > _heights[middle])
            {
                (low, middle) = (middle, low);
                turned = !turned;
            }

            if (_heights[middle] > _heights[high])
            {
                (middle, high) = (high, middle);
                turned = !turned;
            }

            if (_heights[low] > _heights[middle])
            {
                (low, middle) = (middle, low);
                turned = !turned;
            }

            // The two ways from the lowest corner up to the highest: along the edge that joins them, and by way of
            // the third corner.
            Span<int> direct = stackalloc int[Count + 1];
            Span<int> around = stackalloc int[(2 * Count) + 1];
            int directCount = 0,
                aroundCount = 0;
            direct[directCount++] = low;
            AppendCuts(low, high, direct, ref directCount);
            if (directCount == 1)
            {
                // No level passes through the triangle.
                Corners.Add(a);
                Corners.Add(b);
                Corners.Add(c);
                return;
            }

            direct[directCount++] = high;
            around[aroundCount++] = low;
            AppendCuts(low, middle, around, ref aroundCount);
            around[aroundCount++] = middle;
            AppendCuts(middle, high, around, ref aroundCount);
            around[aroundCount++] = high;

            // Upward along both ways at once, a triangle for each step on either, always taking the lower step
            // first. Every vertex lies on the outside of the triangle that is cut, so no piece folds over.
            int i = 0,
                j = 0;
            while (i < directCount - 1 || j < aroundCount - 1)
            {
                int from = direct[i],
                    across = around[j],
                    next;
                if (i < directCount - 1 && (j == aroundCount - 1 || _heights[direct[i + 1]] <= _heights[around[j + 1]]))
                    next = direct[++i];
                else
                    next = around[++j];

                // The two ways start and end at one vertex. Where the triangle has no area, as one along a crease
                // with its third corner on the edge across, their vertices also meet at one point between.
                if (
                    from == across
                    || next == from
                    || next == across
                    || IsOnePoint(from, across)
                    || IsOnePoint(next, from)
                    || IsOnePoint(next, across)
                )
                {
                    continue;
                }

                Corners.Add(turned ? across : from);
                Corners.Add(turned ? from : across);
                Corners.Add(next);
            }
        }

        private bool IsOnePoint(int first, int second)
        {
            return Vertices[first].Position == Vertices[second].Position && _heights[first] == _heights[second];
        }

        // The vertices on the cuts of the edge from the lower of two of the band's own vertices to the higher,
        // upward.
        private void AppendCuts(int low, int high, Span<int> way, ref int count)
        {
            double from = _heights[low],
                to = _heights[high];
            int first = 0;
            while (first < _levels.Length && _levels[first] <= from + _nearAnEnd)
                first++;

            int end = first;
            while (end < _levels.Length && _levels[end] < to - _nearAnEnd)
                end++;

            if (end == first)
                return;

            long key = ExtrusionBandRoof.Undirected(low, high);
            ref int start = ref CollectionsMarshal.GetValueRefOrAddDefault(_cuts, key, out bool exists);
            if (!exists)
            {
                start = Vertices.Count;
                ExtrusionBandCorners.Vertex lower = _source[low],
                    higher = _source[high];
                Vector2 p = _points[lower.Point],
                    q = _points[higher.Point];
                for (int k = first; k < end; k++)
                {
                    // Always from the lower point, so the two sides of a crease, which have vertices of their own
                    // at the same two points, put their vertices at the same floats.
                    double t = (_levels[k] - from) / (to - from);
                    var position = new Vector2(
                        (float)(p.X + (((double)q.X - p.X) * t)),
                        (float)(p.Y + (((double)q.Y - p.Y) * t))
                    );
                    double x = lower.NormalX + ((higher.NormalX - lower.NormalX) * t);
                    double y = lower.NormalY + ((higher.NormalY - lower.NormalY) * t);
                    double length = Math.Sqrt((x * x) + (y * y));
                    // Normals that point apart have no direction between them.
                    (x, y) = length > 1e-9 ? (x / length, y / length) : (0, 0);
                    Vertices.Add(
                        new Vertex(position, x, y, lower.Run + ((higher.Run - lower.Run) * t), _cosines[k], _sines[k])
                    );
                    _heights.Add(_levels[k]);
                }
            }

            for (int k = first; k < end; k++)
                way[count++] = start + (k - first);
        }
    }
}
