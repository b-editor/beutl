using System.Numerics;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The band of a bevel where the bevels of an outline's edges meet before they reach their full size: the band
/// with the points of an <see cref="ExtrusionRoof"/> inside it, and a height for each of its points.
/// </summary>
/// <remarks>
/// <para>
/// A band has points on the outline, at height zero, and on the inner outline, at the bevel's size. That is all a
/// bevel needs where the inner outline runs along the outline. Where a part of the outline is narrower than twice
/// the size there is no inner outline, and the bevels of its two sides meet in a ridge below the full size. The
/// ridge's points come from the roof, and so do the creases between the bevels of neighbouring edges, which
/// become edges of the band's triangles.
/// </para>
/// <para>
/// Only the inside of the band changes: a point goes into a triangle or onto an edge between two triangles, and an
/// edge between two triangles is turned. The rings and the edges along them stay, so the band still meets the
/// walls and the flat face point for point, whatever the roof gives.
/// </para>
/// </remarks>
internal sealed class ExtrusionBandRoof
{
    // A triangle whose slope is off a bevel's by more than this share is no slope of a bevel: it lies along the
    // outline where the band should cross to the inner outline, it has no inner outline to cross to, or it crosses
    // to a part of the inner outline that belongs to other edges.
    private const double SlopeTolerance = 0.1;

    // The share of the roof's scale within which two points are one.
    private const double Tolerance = 2e-3;

    private ExtrusionBandRoof(ExtrusionOutline band, float[] heights, (Vector2[] Slopes, int[] Groups) corners)
    {
        Band = band;
        Heights = heights;
        Slopes = corners.Slopes;
        CornerSlopes = corners.Groups;
    }

    /// <summary>Gets the band: the rings it had, and after their points the ones inside it.</summary>
    public ExtrusionOutline Band { get; }

    /// <summary>Gets the height of each point of <see cref="Band"/>: how far inside the outline the bevel reaches
    /// it, from zero on the outline to the size on the inner outline.</summary>
    public float[] Heights { get; }

    /// <summary>
    /// Gets the slopes at the points inside the band: how the height rises per unit of distance, for the triangles
    /// around a point that rise the same way.
    /// </summary>
    public Vector2[] Slopes { get; }

    /// <summary>
    /// Gets, for each corner of each triangle of <see cref="Band"/>, the one of <see cref="Slopes"/> it takes, or
    /// -1 for a corner at a point of a ring.
    /// </summary>
    public int[] CornerSlopes { get; }

    /// <summary>
    /// Gives the parts of <paramref name="band"/> that need them the points of their roof.
    /// </summary>
    /// <param name="band">The band of a bevel.</param>
    /// <param name="ringsAreInner">For each ring of the band, whether it is a ring of the inner outline.</param>
    /// <param name="size">The bevel's size.</param>
    /// <returns>The band with its roof, or null when every part of the band slopes as a bevel does already, or
    /// no roof can be made.</returns>
    public static ExtrusionBandRoof? Create(ExtrusionOutline band, bool[] ringsAreInner, float size)
    {
        ArgumentNullException.ThrowIfNull(band);
        ArgumentNullException.ThrowIfNull(ringsAreInner);
        if (!(size > 0) || !float.IsFinite(size))
            return null;

        bool[]? selected = SelectRings(band, ringsAreInner, size);
        if (selected == null)
            return null;

        ExtrusionRoof? roof = ExtrusionRoof.Create(band, selected, size);
        // A part exactly twice the size wide has no node, and its bevels still meet: at the full size.
        if (roof == null || (roof.Nodes.Count == 0 && roof.Tops.Count == 0))
            return null;

        var heights = new List<float>(band.Points.Length + roof.Nodes.Count);
        for (int r = 0; r < band.Rings.Length; r++)
        {
            for (int i = 0; i < band.Rings[r].Count; i++)
                heights.Add(ringsAreInner[r] ? size : 0);
        }

        var mesh = new Mesh(band, heights, roof.Scale * Tolerance);
        mesh.Embed(roof, size);
        // Nothing of the roof found a place: the band is what it was.
        if (mesh.Points.Count == band.Points.Length)
            return null;

        mesh.JoinTouchingPoints();
        float[] allHeights = [.. heights];
        return new ExtrusionBandRoof(
            band.WithPointsInside([.. mesh.Points], [.. mesh.Triangles]),
            allHeights,
            mesh.CreateCornerSlopes(band.Points.Length, allHeights)
        );
    }

    /// <summary>
    /// How the height rises across a triangle, per unit of distance on the canvas, or null for a triangle without
    /// area.
    /// </summary>
    public static (double X, double Y)? Rise(Vector2 a, Vector2 b, Vector2 c, double ha, double hb, double hc)
    {
        double ux = (double)b.X - a.X,
            uy = (double)b.Y - a.Y;
        double vx = (double)c.X - a.X,
            vy = (double)c.Y - a.Y;
        double determinant = (ux * vy) - (uy * vx);
        // Against the triangle's own size: the square of its longest side.
        double scale = Math.Max((ux * ux) + (uy * uy), (vx * vx) + (vy * vy));
        if (!(Math.Abs(determinant) > scale * 1e-9))
            return null;

        double p = hb - ha,
            q = hc - ha;
        return (((p * vy) - (q * uy)) / determinant, ((q * ux) - (p * vx)) / determinant);
    }

    // The outline's rings of the parts of the band that have a triangle which is no slope of a bevel. A part is an
    // outer ring of the outline with its holes and the inner outline's rings between them, which the triangles
    // join.
    private static bool[]? SelectRings(ExtrusionOutline band, bool[] ringsAreInner, float size)
    {
        Vector2[] points = band.Points;
        int[] triangles = band.Triangles;
        ExtrusionRing[] rings = band.Rings;
        var ringOf = new int[points.Length];
        for (int r = 0; r < rings.Length; r++)
            Array.Fill(ringOf, r, rings[r].Start, rings[r].Count);

        var parent = new int[rings.Length];
        for (int r = 0; r < parent.Length; r++)
            parent[r] = r;

        var outer = new bool[rings.Length];
        for (int r = 0; r < outer.Length; r++)
            outer[r] = !ringsAreInner[r];

        var flawed = new bool[rings.Length];
        bool any = false;
        // Against how deep the outline goes where the size is far beyond that, or a size large enough would pass
        // over every triangle of a small part.
        double scale = ExtrusionRoof.ScaleOf(band, outer, size);
        double negligible = scale * scale * 1e-4;
        for (int t = 0; t < triangles.Length; t += 3)
        {
            int a = triangles[t],
                b = triangles[t + 1],
                c = triangles[t + 2];
            int ra = Find(parent, ringOf[a]),
                rb = Find(parent, ringOf[b]),
                rc = Find(parent, ringOf[c]);
            if (ra != rb)
                parent[rb] = ra;
            rc = Find(parent, rc);
            if (rc != ra)
                parent[rc] = ra;

            double area = Math.Abs(
                (((double)points[b].X - points[a].X) * ((double)points[c].Y - points[a].Y))
                    - (((double)points[b].Y - points[a].Y) * ((double)points[c].X - points[a].X))
            );
            if (area < negligible)
                continue;

            (double X, double Y)? rise = Rise(
                points[a],
                points[b],
                points[c],
                ringsAreInner[ringOf[a]] ? size : 0,
                ringsAreInner[ringOf[b]] ? size : 0,
                ringsAreInner[ringOf[c]] ? size : 0
            );
            if (
                rise is not { } slope
                || Math.Abs(Math.Sqrt((slope.X * slope.X) + (slope.Y * slope.Y)) - 1) > SlopeTolerance
            )
            {
                flawed[ringOf[a]] = true;
                any = true;
            }
        }

        if (!any)
            return null;

        var flawedParts = new bool[rings.Length];
        for (int r = 0; r < rings.Length; r++)
        {
            if (flawed[r])
                flawedParts[Find(parent, r)] = true;
        }

        var selected = new bool[rings.Length];
        for (int r = 0; r < rings.Length; r++)
            selected[r] = !ringsAreInner[r] && flawedParts[Find(parent, r)];
        return selected;
    }

    private static int Find(int[] parent, int index)
    {
        while (parent[index] != index)
        {
            parent[index] = parent[parent[index]];
            index = parent[index];
        }

        return index;
    }

    // Mixed, so that the pairs of nearby numbers a band is made of do not share a few hash codes.
    private static long Key(int from, int to) => unchecked((((long)from << 32) | (uint)to) * -7046029254386353131L);

    internal static long Undirected(int a, int b) => a < b ? Key(a, b) : Key(b, a);

    // The band's triangles with their neighbours, which points go into and whose edges turn.
    private sealed class Mesh
    {
        private readonly List<float> _heights;
        private readonly double _near;

        // The corners of each triangle, three by three: counter-clockwise on the canvas, as the outline keeps
        // them.
        private readonly List<int> _corners;

        // The triangle across the edge that starts at each corner, or -1 where a ring runs along it.
        private readonly List<int> _neighbours;

        // A triangle at each point, or -1.
        private readonly List<int> _triangleAt;

        // The creases that are edges already, which no later crease may turn.
        private readonly HashSet<long> _creases = [];

        // Where rings touch, the next of the points at that place, in a circle: see PartTouchingPoints.
        private readonly Dictionary<int, int> _touching = [];

        // The point of the band each of those points stands in for.
        private readonly Dictionary<int, int> _joined = [];

        // The points by the cell of a grid they lie in: the first of a cell, and the next after each point.
        private readonly Dictionary<long, int> _firstInCell = [];
        private readonly List<int> _nextInCell;
        private readonly double _cellSize;

        private readonly List<int> _fan = [];
        private readonly List<(int Left, int Right)> _crossed = [];
        private readonly Queue<(int Left, int Right)> _toTurn = new();

        public Mesh(ExtrusionOutline band, List<float> heights, double near)
        {
            _heights = heights;
            _near = near;
            _cellSize = near * 4;
            Points = [.. band.Points];
            _corners = [.. band.Triangles];
            _neighbours = new List<int>(_corners.Count);
            _triangleAt = new List<int>(Points.Count);
            _nextInCell = new List<int>(Points.Count);
            for (int i = 0; i < Points.Count; i++)
            {
                _triangleAt.Add(-1);
                _nextInCell.Add(-1);
            }

            var edges = new Dictionary<long, int>(_corners.Count);
            for (int i = 0; i < _corners.Count; i++)
            {
                int t = i / 3;
                edges.TryAdd(Key(_corners[i], _corners[(t * 3) + ((i + 1) % 3)]), t);
                _triangleAt[_corners[i]] = t;
            }

            for (int i = 0; i < _corners.Count; i++)
            {
                int t = i / 3;
                _neighbours.Add(
                    edges.TryGetValue(Key(_corners[(t * 3) + ((i + 1) % 3)], _corners[i]), out int other) ? other : -1
                );
            }

            PartTouchingPoints();

            // Only points with a triangle: nothing leads to the others.
            for (int i = 0; i < Points.Count; i++)
            {
                if (_triangleAt[i] >= 0)
                    AddToGrid(i);
            }
        }

        public List<Vector2> Points { get; }

        public List<int> Triangles => _corners;

        // Puts the roof's nodes into the triangles and makes its arcs edges. An arc that cannot become one is left
        // out, which leaves the band what it was along that arc.
        public void Embed(ExtrusionRoof roof, float size)
        {
            var nodes = new int[roof.Nodes.Count];
            var tops = new int[roof.Tops.Count];
            Array.Fill(nodes, int.MinValue);
            Array.Fill(tops, int.MinValue);

            // An arc starts where an earlier one ended, so one pass places nearly every node. The arcs that start at
            // a node no arc had led to yet come again after it.
            List<ExtrusionRoof.Arc>? waiting = null;
            foreach (ExtrusionRoof.Arc arc in roof.Arcs)
            {
                if (!Embed(arc, roof, nodes, tops, size))
                    (waiting ??= []).Add(arc);
            }

            if (waiting != null)
            {
                foreach (ExtrusionRoof.Arc arc in waiting)
                    Embed(arc, roof, nodes, tops, size);
            }
        }

        // False while the arc starts at a node that has no place yet.
        private bool Embed(ExtrusionRoof.Arc arc, ExtrusionRoof roof, int[] nodes, int[] tops, float size)
        {
            int from = Resolve(arc.From, -1, roof, nodes, tops, size);
            if (from < 0)
                return from != int.MinValue;

            if (arc.To.Kind != ExtrusionRoof.EndKind.OutlinePoint)
            {
                from = Toward(
                    from,
                    arc.To.Kind == ExtrusionRoof.EndKind.Node
                        ? roof.Nodes[arc.To.Index].Position
                        : roof.Tops[arc.To.Index]
                );
            }

            int to = Resolve(arc.To, from, roof, nodes, tops, size);
            if (to >= 0 && to != from)
                MakeEdge(from, Toward(to, Points[from]), 0);
            return true;
        }

        // Where rings touch, the area comes to one point from several sides, which meet only there. The band has the
        // triangles of all of them on the first ring's point, and from the triangles of one side no way leads to those
        // of another. So each side gets a point to itself: those of the other rings at that place, which have no
        // triangles.
        private void PartTouchingPoints()
        {
            List<int>? unused = null;
            var started = new bool[Points.Count];
            for (int i = 0; i < _corners.Count; i++)
            {
                // Each side has one triangle with a ring's edge that starts at the point.
                int point = _corners[i];
                if (_neighbours[i] >= 0)
                    continue;

                if (!started[point])
                {
                    started[point] = true;
                    _triangleAt[point] = i / 3;
                    continue;
                }

                unused ??= [.. Enumerable.Range(0, Points.Count).Where(other => _triangleAt[other] < 0)];
                int found = unused.FindIndex(other => Distance(Points[other], Points[point]) <= _near);
                if (found < 0)
                    continue;

                int own = unused[found];
                unused.RemoveAt(found);
                for (int t = i / 3; t >= 0; )
                {
                    int k = IndexOf(t, point);
                    if (k < 0)
                        break;

                    _corners[(t * 3) + k] = own;
                    t = _neighbours[(t * 3) + ((k + 2) % 3)];
                }

                _triangleAt[own] = i / 3;
                _joined.Add(own, point);
                _touching[own] = _touching.GetValueOrDefault(point, point);
                _touching[point] = own;
            }
        }

        // Gives the triangles on every side of a place where rings touch the same point again, as they came.
        public void JoinTouchingPoints()
        {
            if (_joined.Count == 0)
                return;

            for (int i = 0; i < _corners.Count; i++)
            {
                if (_joined.TryGetValue(_corners[i], out int point))
                    _corners[i] = point;
            }
        }

        // Of the points at a place where rings touch, the one on the side the position lies on.
        private int Toward(int point, Vector2 position)
        {
            if (!_touching.ContainsKey(point))
                return point;

            int candidate = point;
            do
            {
                if (Walk(candidate, position, -1, null, out _) >= 0)
                    return candidate;

                candidate = _touching[candidate];
            } while (candidate != point);

            return point;
        }

        // The slopes at the corners that lie at points after the rings'.
        public (Vector2[] Slopes, int[] Groups) CreateCornerSlopes(int ringPoints, float[] heights)
        {
            var groups = new int[_corners.Count];
            Array.Fill(groups, -1);
            var slopes = new List<Vector2>();
            var rises = new List<(double X, double Y, double Length)>();
            for (int point = ringPoints; point < Points.Count; point++)
            {
                if (!CollectFan(point))
                    continue;

                rises.Clear();
                foreach (int t in _fan)
                {
                    int a = _corners[t * 3],
                        b = _corners[(t * 3) + 1],
                        c = _corners[(t * 3) + 2];
                    (double X, double Y)? rise = Rise(
                        Points[a],
                        Points[b],
                        Points[c],
                        heights[a],
                        heights[b],
                        heights[c]
                    );
                    double length = rise is { } r ? Math.Sqrt((r.X * r.X) + (r.Y * r.Y)) : 0;
                    rises.Add(length > 1e-9 ? (rise!.Value.X / length, rise.Value.Y / length, length) : (0, 0, 0));
                }

                int first = slopes.Count;
                for (int i = 0; i < _fan.Count; i++)
                {
                    (double x, double y, double length) = rises[i];
                    var slope = default(Vector2);
                    if (length > 0)
                    {
                        // The same triangles in the same order give the same floats, which is how the corners
                        // that share a slope are told below.
                        double sumX = 0,
                            sumY = 0,
                            sumLength = 0;
                        int count = 0;
                        foreach ((double ox, double oy, double other) in rises)
                        {
                            if (other > 0 && (x * ox) + (y * oy) > ExtrusionVector.SmoothTurnCosine)
                            {
                                sumX += ox;
                                sumY += oy;
                                sumLength += other;
                                count++;
                            }
                        }

                        double scale = sumLength / count / Math.Sqrt((sumX * sumX) + (sumY * sumY));
                        slope = new Vector2((float)(sumX * scale), (float)(sumY * scale));
                    }

                    int group = first;
                    while (group < slopes.Count && slopes[group] != slope)
                        group++;
                    if (group == slopes.Count)
                        slopes.Add(slope);

                    groups[(_fan[i] * 3) + IndexOf(_fan[i], point)] = group;
                }
            }

            return ([.. slopes], groups);
        }

        // The point an end of an arc is at, -1 when it has no place in the band, or int.MinValue while a node
        // waits for an arc that leads to it.
        private int Resolve(ExtrusionRoof.End end, int from, ExtrusionRoof roof, int[] nodes, int[] tops, float size)
        {
            switch (end.Kind)
            {
                case ExtrusionRoof.EndKind.OutlinePoint:
                    return _triangleAt[end.Index] >= 0 ? end.Index : Find(Points[end.Index]);
                case ExtrusionRoof.EndKind.Node:
                    if (nodes[end.Index] == int.MinValue && from >= 0)
                    {
                        ExtrusionRoof.Node node = roof.Nodes[end.Index];
                        nodes[end.Index] = double.IsNaN(node.Height)
                            ? -1
                            : Place(node.Position, (float)node.Height, from);
                    }

                    return nodes[end.Index];
                default:
                    if (tops[end.Index] == int.MinValue && from >= 0)
                        tops[end.Index] = float.IsNaN(roof.Tops[end.Index].X)
                            ? -1
                            : Place(roof.Tops[end.Index], size, from);
                    return tops[end.Index];
            }
        }

        // The point at the position: one that is there already, or a new one in the triangle the way from a point
        // leads to. -1 when the position is not inside the band.
        private int Place(Vector2 position, float height, int from)
        {
            int existing = Find(position);
            if (existing >= 0)
                return existing;

            int triangle = Walk(from, position, -1, null, out _);
            if (triangle < 0)
                return -1;

            double nearest = double.PositiveInfinity;
            int nearestEdge = -1;
            for (int k = 0; k < 3; k++)
            {
                int p = _corners[(triangle * 3) + k],
                    q = _corners[(triangle * 3) + ((k + 1) % 3)];
                double distance = Orient(Points[p], Points[q], position) / Distance(Points[p], Points[q]);
                if (distance < nearest)
                {
                    nearest = distance;
                    nearestEdge = k;
                }
            }

            if (!(nearest >= _near))
            {
                // On an edge: between two triangles the point parts both, and along a ring of its own height it is the
                // ring's.
                bool onRing = _neighbours[(triangle * 3) + nearestEdge] < 0;
                if (onRing && _heights[_corners[(triangle * 3) + nearestEdge]] == height)
                    return -1;

                int parted = onRing ? -1 : SplitEdge(triangle, nearestEdge, position, height);
                // A ring's edge stays whole, and the triangle across an edge can be so thin that the point lies beside
                // it. The point goes into the triangle that holds it then, however near the edge: without it, every
                // crease from here on would be missing.
                if (parted >= 0 || !(nearest > 0))
                    return parted;
            }

            return Insert(triangle, position, height);
        }

        private int AddPoint(Vector2 position, float height, int triangle)
        {
            int index = Points.Count;
            Points.Add(position);
            _heights.Add(height);
            _triangleAt.Add(triangle);
            _nextInCell.Add(-1);
            AddToGrid(index);
            return index;
        }

        private int Insert(int t, Vector2 position, float height)
        {
            int a = _corners[t * 3],
                b = _corners[(t * 3) + 1],
                c = _corners[(t * 3) + 2];
            int acrossBc = _neighbours[(t * 3) + 1],
                acrossCa = _neighbours[(t * 3) + 2];
            int n = AddPoint(position, height, t);
            int t1 = AddTriangle(b, c, n, acrossBc, -1, t);
            int t2 = AddTriangle(c, a, n, acrossCa, t, t1);
            _neighbours[(t1 * 3) + 1] = t2;
            _corners[(t * 3) + 2] = n;
            _neighbours[(t * 3) + 1] = t1;
            _neighbours[(t * 3) + 2] = t2;
            Repoint(acrossBc, c, b, t1);
            Repoint(acrossCa, a, c, t2);
            _triangleAt[c] = t1;
            return n;
        }

        // Parts the edge that starts at the triangle's corner k, and the two triangles along it, at the position.
        private int SplitEdge(int t, int k, Vector2 position, float height)
        {
            int o = _neighbours[(t * 3) + k];
            int a = _corners[(t * 3) + k],
                b = _corners[(t * 3) + ((k + 1) % 3)],
                c = _corners[(t * 3) + ((k + 2) % 3)];
            int ko = EdgeOf(o, b, a);
            if (ko < 0)
                return -1;

            int d = _corners[(o * 3) + ((ko + 2) % 3)];
            // Each of the four must keep its area on the same side.
            if (
                !(Orient(Points[a], position, Points[c]) > 0)
                || !(Orient(position, Points[b], Points[c]) > 0)
                || !(Orient(Points[b], position, Points[d]) > 0)
                || !(Orient(position, Points[a], Points[d]) > 0)
            )
            {
                return -1;
            }

            int acrossBc = _neighbours[(t * 3) + ((k + 1) % 3)],
                acrossCa = _neighbours[(t * 3) + ((k + 2) % 3)];
            int acrossAd = _neighbours[(o * 3) + ((ko + 1) % 3)],
                acrossDb = _neighbours[(o * 3) + ((ko + 2) % 3)];
            int n = AddPoint(position, height, t);
            int t2 = _corners.Count / 3,
                o2 = t2 + 1;
            SetTriangle(t, a, n, c, o2, t2, acrossCa);
            AddTriangle(n, b, c, o, acrossBc, t);
            SetTriangle(o, b, n, d, t2, o2, acrossDb);
            AddTriangle(n, a, d, t, acrossAd, o);
            Repoint(acrossBc, c, b, t2);
            Repoint(acrossAd, d, a, o2);
            _triangleAt[a] = t;
            _triangleAt[b] = t2;
            _triangleAt[c] = t;
            _triangleAt[d] = o;
            if (_creases.Remove(Undirected(a, b)))
            {
                _creases.Add(Undirected(a, n));
                _creases.Add(Undirected(n, b));
            }

            return n;
        }

        private int AddTriangle(int a, int b, int c, int acrossAb, int acrossBc, int acrossCa)
        {
            int t = _corners.Count / 3;
            _corners.Add(a);
            _corners.Add(b);
            _corners.Add(c);
            _neighbours.Add(acrossAb);
            _neighbours.Add(acrossBc);
            _neighbours.Add(acrossCa);
            return t;
        }

        private void SetTriangle(int t, int a, int b, int c, int acrossAb, int acrossBc, int acrossCa)
        {
            _corners[t * 3] = a;
            _corners[(t * 3) + 1] = b;
            _corners[(t * 3) + 2] = c;
            _neighbours[t * 3] = acrossAb;
            _neighbours[(t * 3) + 1] = acrossBc;
            _neighbours[(t * 3) + 2] = acrossCa;
        }

        // Tells the triangle that its edge from one point to the other now has another triangle across it.
        private void Repoint(int t, int from, int to, int across)
        {
            if (t < 0)
                return;

            int k = EdgeOf(t, from, to);
            if (k >= 0)
                _neighbours[(t * 3) + k] = across;
        }

        // Turns the edge that starts at the triangle's corner k to join the two corners across it.
        private bool Turn(int t, int k, out int c, out int d)
        {
            int o = _neighbours[(t * 3) + k];
            int a = _corners[(t * 3) + k],
                b = _corners[(t * 3) + ((k + 1) % 3)];
            c = _corners[(t * 3) + ((k + 2) % 3)];
            d = -1;
            if (o < 0)
                return false;

            int ko = EdgeOf(o, b, a);
            if (ko < 0)
                return false;

            d = _corners[(o * 3) + ((ko + 2) % 3)];
            // The two triangles must make a shape the other diagonal lies inside.
            double first = Orient(Points[a], Points[d], Points[c]),
                second = Orient(Points[d], Points[b], Points[c]);
            double smallest = Math.Min(first, second);
            if (!(smallest > 0) || smallest < 1e-12 * Math.Max(first, second))
                return false;

            int acrossBc = _neighbours[(t * 3) + ((k + 1) % 3)],
                acrossCa = _neighbours[(t * 3) + ((k + 2) % 3)];
            int acrossAd = _neighbours[(o * 3) + ((ko + 1) % 3)],
                acrossDb = _neighbours[(o * 3) + ((ko + 2) % 3)];
            SetTriangle(t, a, d, c, acrossAd, o, acrossCa);
            SetTriangle(o, d, b, c, acrossDb, acrossBc, t);
            Repoint(acrossAd, d, a, t);
            Repoint(acrossBc, c, b, o);
            _triangleAt[a] = t;
            _triangleAt[b] = o;
            _triangleAt[c] = t;
            _triangleAt[d] = t;
            return true;
        }

        // Makes the straight line between two points an edge by turning the edges that cross it.
        private bool MakeEdge(int from, int to, int depth)
        {
            if (from == to)
                return false;
            if (HasEdge(from, to))
            {
                _creases.Add(Undirected(from, to));
                return true;
            }

            _crossed.Clear();
            int reached = Walk(from, Points[to], to, _crossed, out int through);
            if (reached < 0)
                return false;

            // A point on the way parts the line in two.
            if (through >= 0)
                return depth < 4 && MakeEdge(from, through, depth + 1) && MakeEdge(through, to, depth + 1);

            _toTurn.Clear();
            foreach ((int Left, int Right) edge in _crossed)
            {
                if (_creases.Contains(Undirected(edge.Left, edge.Right)))
                    return false;

                _toTurn.Enqueue(edge);
            }

            Vector2 start = Points[from],
                end = Points[to];
            int budget = (_toTurn.Count * _toTurn.Count * 4) + 32;
            while (_toTurn.TryDequeue(out (int Left, int Right) edge))
            {
                if (--budget < 0)
                    return false;

                if (!FindEdge(edge.Right, edge.Left, out int t, out int k))
                    return false;

                if (!Turn(t, k, out int c, out int d))
                {
                    if (d < 0)
                        return false;

                    // Not yet: turning the others first makes room.
                    _toTurn.Enqueue(edge);
                    continue;
                }

                if (c == from || c == to || d == from || d == to)
                    continue;

                double sideOfC = Orient(start, end, Points[c]),
                    sideOfD = Orient(start, end, Points[d]);
                if (sideOfC > 0 && sideOfD < 0)
                    _toTurn.Enqueue((c, d));
                else if (sideOfC < 0 && sideOfD > 0)
                    _toTurn.Enqueue((d, c));
            }

            if (!HasEdge(from, to))
                return false;

            _creases.Add(Undirected(from, to));
            return true;
        }

        // Follows the straight line from a point toward a position through the triangles. Returns the triangle
        // that holds the position, or the one that has the target as a corner, and -1 when the line leaves the
        // band first. The edges it crosses go to crossed, each with its end on the left of the line first.
        private int Walk(int from, Vector2 position, int target, List<(int Left, int Right)>? crossed, out int through)
        {
            through = -1;
            if (!CollectFan(from))
                return -1;

            Vector2 start = Points[from];
            double length = Distance(start, position);
            if (!(length > 0))
                return -1;

            // The triangle at the point whose corner the line leaves through: the one it is deepest inside of.
            int t = -1,
                left = -1,
                right = -1;
            double deepest = double.NegativeInfinity;
            foreach (int candidate in _fan)
            {
                int k = IndexOf(candidate, from);
                int a = _corners[(candidate * 3) + ((k + 1) % 3)],
                    b = _corners[(candidate * 3) + ((k + 2) % 3)];
                if (a == target || b == target)
                    return candidate;

                double inside = Math.Min(
                    Orient(start, Points[a], position) / Distance(start, Points[a]),
                    Orient(start, position, Points[b]) / Distance(start, Points[b])
                );
                if (inside > deepest)
                {
                    deepest = inside;
                    t = candidate;
                    right = a;
                    left = b;
                }
            }

            if (t < 0 || deepest < -_near)
                return -1;

            if (target < 0 && Orient(Points[right], Points[left], position) >= 0)
                return t;

            for (int steps = (_corners.Count / 3) + 16; steps > 0; steps--)
            {
                crossed?.Add((left, right));
                int k = EdgeOf(t, right, left);
                int o = k < 0 ? -1 : _neighbours[(t * 3) + k];
                if (o < 0)
                    return -1;

                int ko = EdgeOf(o, left, right);
                if (ko < 0)
                    return -1;

                int c = _corners[(o * 3) + ((ko + 2) % 3)];
                if (c == target)
                    return o;

                double side = Orient(start, position, Points[c]);
                if (target >= 0 && Math.Abs(side) <= _near * length && through < 0)
                {
                    // Only a point between the two ends parts the line.
                    double along =
                        (((double)Points[c].X - start.X) * ((double)position.X - start.X))
                        + (((double)Points[c].Y - start.Y) * ((double)position.Y - start.Y));
                    if (along > 0 && along < length * length)
                    {
                        through = c;
                        return o;
                    }
                }

                if (side > 0)
                {
                    if (target < 0 && Orient(Points[right], Points[c], position) >= 0)
                        return o;

                    left = c;
                }
                else
                {
                    if (target < 0 && Orient(Points[c], Points[left], position) >= 0)
                        return o;

                    right = c;
                }

                t = o;
            }

            return -1;
        }

        private bool HasEdge(int a, int b)
        {
            return FindEdge(a, b, out _, out _) || FindEdge(b, a, out _, out _);
        }

        // The triangle with an edge from one point to the other, and the corner the edge starts at.
        private bool FindEdge(int from, int to, out int triangle, out int corner)
        {
            triangle = -1;
            corner = -1;
            if (!CollectFan(from))
                return false;

            foreach (int t in _fan)
            {
                int k = IndexOf(t, from);
                if (_corners[(t * 3) + ((k + 1) % 3)] == to)
                {
                    triangle = t;
                    corner = k;
                    return true;
                }
            }

            return false;
        }

        // The triangles around a point, in _fan.
        private bool CollectFan(int point)
        {
            _fan.Clear();
            int first = _triangleAt[point];
            if (first < 0)
                return false;

            int t = first;
            for (int guard = 0; guard < 4096; guard++)
            {
                _fan.Add(t);
                int k = IndexOf(t, point);
                if (k < 0)
                    return false;

                t = _neighbours[(t * 3) + k];
                if (t == first)
                    return true;
                if (t < 0)
                    break;
            }

            // A point on a ring: the triangles on the other side of the first one.
            t = first;
            for (int guard = 0; guard < 4096; guard++)
            {
                int k = IndexOf(t, point);
                if (k < 0)
                    return false;

                t = _neighbours[(t * 3) + ((k + 2) % 3)];
                if (t < 0 || t == first)
                    break;

                _fan.Add(t);
            }

            return true;
        }

        private int IndexOf(int t, int point)
        {
            if (_corners[t * 3] == point)
                return 0;
            if (_corners[(t * 3) + 1] == point)
                return 1;
            return _corners[(t * 3) + 2] == point ? 2 : -1;
        }

        private int EdgeOf(int t, int from, int to)
        {
            int k = IndexOf(t, from);
            return k >= 0 && _corners[(t * 3) + ((k + 1) % 3)] == to ? k : -1;
        }

        private long Cell(double x, double y)
        {
            return Key((int)Math.Floor(x / _cellSize), (int)Math.Floor(y / _cellSize));
        }

        private void AddToGrid(int point)
        {
            long cell = Cell(Points[point].X, Points[point].Y);
            if (_firstInCell.TryGetValue(cell, out int first))
                _nextInCell[point] = first;
            _firstInCell[cell] = point;
        }

        // The nearest point within the tolerance of the position, or -1.
        private int Find(Vector2 position)
        {
            int found = -1;
            double nearest = _near;
            int column = (int)Math.Floor(position.X / _cellSize),
                row = (int)Math.Floor(position.Y / _cellSize);
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (!_firstInCell.TryGetValue(Key(column + dx, row + dy), out int point))
                        continue;

                    for (; point >= 0; point = _nextInCell[point])
                    {
                        double distance = Distance(Points[point], position);
                        if (distance <= nearest)
                        {
                            nearest = distance;
                            found = point;
                        }
                    }
                }
            }

            return found;
        }

        private static double Distance(Vector2 a, Vector2 b)
        {
            double dx = (double)a.X - b.X,
                dy = (double)a.Y - b.Y;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }

        // Twice the area of the triangle, positive when it runs as the band's triangles do: counter-clockwise on
        // the canvas.
        private static double Orient(Vector2 a, Vector2 b, Vector2 c)
        {
            return (((double)b.Y - a.Y) * ((double)c.X - a.X)) - (((double)b.X - a.X) * ((double)c.Y - a.Y));
        }
    }
}
