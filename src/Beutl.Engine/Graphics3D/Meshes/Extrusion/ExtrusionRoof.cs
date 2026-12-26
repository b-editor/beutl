using System.Numerics;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// Where the bevels of an outline's edges meet before they reach their full size: the creases of the surface a
/// mitred inward offset of the outline sweeps out, up to a given offset.
/// </summary>
/// <remarks>
/// <para>
/// Every edge of the outline moves inward at one unit of distance per unit of offset and stays parallel to
/// itself, and neighbouring edges stay joined at a point that runs along the line halving their corner. The
/// offset at which this front reaches a point is the point's height. An edge is gone when its ends meet, and a
/// concave corner that runs into an edge across from it splits the front there. Each such event is a
/// <see cref="Node"/>, and the path of a corner between two events is an <see cref="Arc"/>.
/// </para>
/// <para>
/// Between the arcs around an edge the height is the distance to the edge's line, so a surface that takes the
/// nodes' heights and has the arcs as triangle edges is the offset's surface exactly.
/// </para>
/// </remarks>
internal sealed class ExtrusionRoof
{
    // The share of the scale within which lengths and offsets count as equal. Two edges that are meant to be parallel
    // differ by the rounding of their points, and a bevel that is off by this much cannot be told from an exact one.
    private const double Tolerance = 2e-3;

    private ExtrusionRoof(List<Node> nodes, List<Arc> arcs, List<Vector2> tops, List<int[]>? topRings, double scale)
    {
        Scale = scale;
        Nodes = nodes;
        Arcs = arcs;
        Tops = tops;
        TopRings = topRings;
    }

    /// <summary>What an arc ends at.</summary>
    public enum EndKind : byte
    {
        /// <summary>A point of the outline, by its index.</summary>
        OutlinePoint,

        /// <summary>A node, by its index in <see cref="Nodes"/>.</summary>
        Node,

        /// <summary>A point where the arc reaches the full size, by its index in <see cref="Tops"/>.</summary>
        Top,
    }

    /// <summary>Gets the points below the full size where arcs meet, in the order of their heights.</summary>
    public List<Node> Nodes { get; }

    /// <summary>Gets the arcs, each from its lower end to its upper end.</summary>
    public List<Arc> Arcs { get; }

    /// <summary>Gets the points where arcs reach the full size.</summary>
    public List<Vector2> Tops { get; }

    /// <summary>
    /// Gets the rings of <see cref="Tops"/> the front makes at the full size, which bound the area the offset leaves
    /// at that size. Each runs as the outline's rings do, with the area on its left as the canvas shows it. Null when
    /// a part of the front there does not close or lies nearer the outline than the full size.
    /// </summary>
    /// <remarks>
    /// A ring that runs as a hole and lies in no ring that runs as an outer one is where the front turned over on
    /// itself. It encloses nothing, so it is left out, and its tops are not numbers, as those of a front that lost
    /// its way are.
    /// </remarks>
    public List<int[]>? TopRings { get; }

    /// <summary>
    /// Gets the length that lengths were told apart against: the size, or how deep the rings go where that is less.
    /// </summary>
    public double Scale { get; }

    /// <summary>
    /// Follows the mitred inward offset of the selected rings of <paramref name="outline"/> up to
    /// <paramref name="size"/>.
    /// </summary>
    /// <param name="outline">The outline.</param>
    /// <param name="selected">For each ring of the outline, whether it takes part. Outer rings take part together
    /// with their holes.</param>
    /// <param name="size">The offset to stop at.</param>
    /// <returns>The roof, or null when the offset cannot be followed.</returns>
    public static ExtrusionRoof? Create(ExtrusionOutline outline, bool[] selected, float size)
    {
        ArgumentNullException.ThrowIfNull(outline);
        ArgumentNullException.ThrowIfNull(selected);
        if (!(size > 0))
            return null;

        var front = new Front(outline, selected, size);
        return front.Run() ? new ExtrusionRoof(front.Nodes, front.Arcs, front.Tops, front.TopRings, front.Scale) : null;
    }

    /// <summary>
    /// The length to tell lengths apart against for a bevel of <paramref name="size"/> on the selected rings: the
    /// size, or how deep the rings go where that is less.
    /// </summary>
    /// <remarks>
    /// The bevels of a strip meet at half its width whatever the size beyond that, so a size far beyond the rings
    /// says nothing about the lengths in them. The area over half the perimeter is the width of a strip, and about
    /// how deep any other shape goes.
    /// </remarks>
    public static double ScaleOf(ExtrusionOutline outline, bool[] selected, double size)
    {
        double area = 0,
            perimeter = 0;
        for (int r = 0; r < outline.Rings.Length; r++)
        {
            if (!selected[r])
                continue;

            ExtrusionRing ring = outline.Rings[r];
            for (int i = 0; i < ring.Count; i++)
            {
                Vector2 from = outline.Points[ring.Start + i];
                Vector2 to = outline.Points[ring.Start + ((i + 1) % ring.Count)];
                double dx = (double)to.X - from.X,
                    dy = (double)to.Y - from.Y;
                perimeter += Math.Sqrt((dx * dx) + (dy * dy));
                // Twice the area: holes run the other way round, so they come off.
                area += ((double)from.X * to.Y) - ((double)to.X * from.Y);
            }
        }

        double depth = perimeter > 0 ? Math.Abs(area) / perimeter : 0;
        return depth > 0 && depth < size ? depth : size;
    }

    /// <param name="Position">The node's place on the canvas.</param>
    /// <param name="Height">The offset at which the front reaches it, above zero and below the full size.</param>
    public readonly record struct Node(Vector2 Position, double Height);

    public readonly record struct End(EndKind Kind, int Index);

    public readonly record struct Arc(End From, End To);

    private enum EventKind : byte
    {
        // The edge between a corner and the next one is gone.
        Collapse,

        // A concave corner runs into an edge.
        Split,

        // A concave corner has outlived the offsets its splits were looked for up to.
        Search,
    }

    // For a collapse, A and B are the corners at the edge's ends. For a split, A is the corner and B the edge. For
    // a search, A is the corner.
    private readonly record struct Event(EventKind Kind, int A, int B);

    // A corner of the front: the point where the offsets of two edges of the outline meet.
    private struct Corner
    {
        // Where the corner was at Time, and how it moves per unit of offset.
        public double X,
            Y,
            Time,
            VelocityX,
            VelocityY;

        // The edges of the outline whose offsets end and start here, and the corners before and after along the
        // front.
        public int Incoming,
            Outgoing,
            Previous,
            Next;
        public bool Alive;

        // Whether the corner has its motion yet. The corners of the outline get theirs one after another.
        public bool Moving;
        public End Origin;
    }

    private sealed class Front
    {
        private readonly Vector2[] _points;
        private readonly double _size;
        private readonly double _scale;
        private readonly double _limit;
        private readonly double _closeEnough;

        // The edges of the outline, by the index of the point they start at: a point, the direction, and the normal
        // toward the outline's area.
        private readonly double[] _directionX,
            _directionY,
            _normalX,
            _normalY,
            _lengths;

        // The point each edge ends at.
        private readonly int[] _ends;

        private readonly List<Corner> _corners;
        private readonly PriorityQueue<Event, double> _events = new();

        // The corners that start a piece of each edge's offset: one per edge, and more once a split cut it.
        private readonly int[] _piece;
        private Dictionary<int, List<int>>? _morePieces;

        // The edges in the cells of a grid over the selected rings.
        private readonly double _gridLeft,
            _gridTop,
            _cellSize,
            _searchStep;
        private readonly int _columns,
            _rows;
        private readonly int[] _cellStarts,
            _cellEdges;
        private readonly int[] _seen;
        private int _query;

        private readonly int _edgeCount;

        // The sign of the area an outer ring encloses, as the corners run it.
        private readonly int _outerSign;
        private int _performed;
        private int _budget = int.MaxValue;

        public Front(ExtrusionOutline outline, bool[] selected, float size)
        {
            _points = outline.Points;
            int count = _points.Length;
            _directionX = new double[count];
            _directionY = new double[count];
            _normalX = new double[count];
            _normalY = new double[count];
            _lengths = new double[count];
            _ends = new int[count];
            _piece = new int[count];
            _seen = new int[count];
            _corners = new List<Corner>(count * 2);

            double minX = double.PositiveInfinity,
                minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity,
                maxY = double.NegativeInfinity;
            var edges = new List<int>(count);
            Array.Fill(_piece, -1);
            for (int r = 0; r < outline.Rings.Length; r++)
            {
                if (!selected[r])
                    continue;

                ExtrusionRing ring = outline.Rings[r];
                if (_outerSign == 0 && !ring.IsHole)
                    _outerSign = Math.Sign(SignedArea(_points.AsSpan(ring.Start, ring.Count)));

                int first = _corners.Count;
                for (int i = 0; i < ring.Count; i++)
                {
                    int index = ring.Start + i;
                    Vector2 from = _points[index];
                    Vector2 to = _points[ring.Start + ((i + 1) % ring.Count)];
                    double dx = (double)to.X - from.X;
                    double dy = (double)to.Y - from.Y;
                    double length = Math.Sqrt((dx * dx) + (dy * dy));
                    _lengths[index] = length;
                    _ends[index] = ring.Start + ((i + 1) % ring.Count);
                    _directionX[index] = dx / length;
                    _directionY[index] = dy / length;
                    // The area lies on the left of a ring as the canvas shows it, with +Y down.
                    _normalX[index] = dy / length;
                    _normalY[index] = -dx / length;
                    minX = Math.Min(minX, from.X);
                    minY = Math.Min(minY, from.Y);
                    maxX = Math.Max(maxX, from.X);
                    maxY = Math.Max(maxY, from.Y);
                    edges.Add(index);

                    _corners.Add(
                        new Corner
                        {
                            X = from.X,
                            Y = from.Y,
                            Incoming = ring.Start + ((i + ring.Count - 1) % ring.Count),
                            Outgoing = index,
                            Previous = first + ((i + ring.Count - 1) % ring.Count),
                            Next = first + ((i + 1) % ring.Count),
                            Alive = true,
                            Origin = new End(EndKind.OutlinePoint, index),
                        }
                    );
                    _piece[index] = first + i;
                }
            }

            _edgeCount = edges.Count;
            double extent = _edgeCount > 0 ? Math.Max(maxX - minX, maxY - minY) : 0;
            // Nothing lies farther inside a shape than half its extent, so a larger size changes nothing.
            _size = Math.Min(size, extent);
            _limit = _size * (1 - 1e-7);
            _scale = ScaleOf(outline, selected, _size);
            _closeEnough = _scale * Tolerance;

            // About two edges to a cell.
            _cellSize = Math.Sqrt(Math.Max(extent * extent, 1e-12) * 2 / Math.Max(_edgeCount, 1));
            if (!(_cellSize > 0) || !double.IsFinite(_cellSize))
                _cellSize = 1;

            // A search for splits that goes this far ahead looks at the cells next to the corner's.
            _searchStep = _cellSize / 4;
            _gridLeft = minX;
            _gridTop = minY;
            _columns = _edgeCount > 0 ? Math.Clamp((int)((maxX - minX) / _cellSize) + 1, 1, 4096) : 1;
            _rows = _edgeCount > 0 ? Math.Clamp((int)((maxY - minY) / _cellSize) + 1, 1, 4096) : 1;
            _cellStarts = new int[(_columns * _rows) + 1];
            foreach (int edge in edges)
                ForEachCellOf(edge, cell => _cellStarts[cell + 1]++);
            for (int i = 0; i < _columns * _rows; i++)
                _cellStarts[i + 1] += _cellStarts[i];
            _cellEdges = new int[_cellStarts[^1]];
            var filled = new int[_columns * _rows];
            foreach (int edge in edges)
                ForEachCellOf(edge, cell => _cellEdges[_cellStarts[cell] + filled[cell]++] = edge);
        }

        public double Scale => _scale;

        public List<Node> Nodes { get; } = [];

        public List<Arc> Arcs { get; } = [];

        public List<Vector2> Tops { get; } = [];

        public List<int[]>? TopRings { get; private set; }

        public bool Run()
        {
            if (_edgeCount == 0 || !(_size > 0) || !double.IsFinite(_size))
                return false;

            int initial = _corners.Count;
            for (int i = 0; i < initial; i++)
            {
                if (_corners[i].Alive)
                    Settle(i, 0);
            }

            // Every event removes a corner or cuts an edge's offset, so their number is bounded by the points. A
            // front that keeps going past this has lost its way, and the caller does without a roof.
            _budget = (initial * 16) + 1024;
            while (_events.TryDequeue(out Event next, out double time))
            {
                if (time >= _limit)
                    break;
                if (_performed > _budget)
                    return false;

                if (next.Kind == EventKind.Collapse)
                    Collapse(next.A, next.B, time);
                else if (next.Kind == EventKind.Split)
                    Split(next.A, next.B, time);
                else if (_corners[next.A].Alive)
                    ScheduleSplits(next.A, time);
            }

            if (_performed > _budget)
                return false;

            var topOf = new int[_corners.Count];
            Array.Fill(topOf, -1);
            for (int i = 0; i < _corners.Count; i++)
            {
                Corner corner = _corners[i];
                if (!corner.Alive)
                    continue;

                (double x, double y) = At(corner, _size);
                if (!double.IsFinite(x) || !double.IsFinite(y))
                    continue;

                Tops.Add(new Vector2((float)x, (float)y));
                Arcs.Add(new Arc(corner.Origin, new End(EndKind.Top, Tops.Count - 1)));
                topOf[i] = Tops.Count - 1;
            }

            // What is left of the front at the full size bounds the area that reaches it.
            for (int i = 0; i < _corners.Count; i++)
            {
                if (topOf[i] >= 0 && topOf[_corners[i].Next] >= 0 && _corners[i].Next != i)
                    Arcs.Add(new Arc(new End(EndKind.Top, topOf[i]), new End(EndKind.Top, topOf[_corners[i].Next])));
            }

            TopRings = FollowTopRings(topOf);
            if (TopRings != null)
                LeaveOutTurnedRings(TopRings);

            // An offset reaches no point sooner than the outline lies from it. A node that claims otherwise comes
            // from a front that lost its way there, and is left out with the arcs that end at it.
            double slack = _scale * 0.02;
            for (int i = 0; i < Nodes.Count; i++)
            {
                Node node = Nodes[i];
                if (!IsClear(node.Position.X, node.Position.Y, node.Height - slack))
                    Nodes[i] = node with { Height = double.NaN };
            }

            for (int i = 0; i < Tops.Count; i++)
            {
                if (!float.IsNaN(Tops[i].X) && !IsClear(Tops[i].X, Tops[i].Y, _size - slack))
                {
                    Tops[i] = new Vector2(float.NaN, float.NaN);
                    TopRings = null;
                }
            }

            return true;
        }

        // Leaves out the rings that run as holes and lie in no ring that runs as an outer one: the front turned over on
        // itself there. A ring narrower than what counts as nothing has no way it runs, as where a strip twice the size
        // wide closes at the size, and stays.
        private void LeaveOutTurnedRings(List<int[]> rings)
        {
            // Each top lies on one ring only, so leaving a ring out changes no other ring's points.
            var points = new Vector2[]?[rings.Count];
            var areas = new double[rings.Count];
            var outer = new List<Vector2[]>();
            for (int i = 0; i < rings.Count; i++)
            {
                if (rings[i].Length < 3)
                    continue;

                Vector2[] ring = [.. rings[i].Select(top => Tops[top])];
                points[i] = ring;
                areas[i] = SignedArea(ring);
                if (Math.Sign(areas[i]) == _outerSign)
                    outer.Add(ring);
            }

            int kept = 0;
            for (int i = 0; i < rings.Count; i++)
            {
                if (
                    points[i] is { } ring
                    && Math.Sign(areas[i]) != _outerSign
                    && Math.Abs(areas[i]) > _closeEnough * Perimeter(ring)
                    && !outer.Any(other => Contains(other, ring[0]))
                )
                {
                    foreach (int top in rings[i])
                        Tops[top] = new Vector2(float.NaN, float.NaN);
                    continue;
                }

                rings[kept++] = rings[i];
            }

            rings.RemoveRange(kept, rings.Count - kept);
        }

        private static double SignedArea(ReadOnlySpan<Vector2> ring)
        {
            double area = 0;
            for (int i = 0; i < ring.Length; i++)
            {
                Vector2 a = ring[i],
                    b = ring[(i + 1) % ring.Length];
                area += ((double)a.X * b.Y) - ((double)b.X * a.Y);
            }

            return area;
        }

        private static double Perimeter(Vector2[] ring)
        {
            double length = 0;
            for (int i = 0; i < ring.Length; i++)
                length += Vector2.Distance(ring[i], ring[(i + 1) % ring.Length]);
            return length;
        }

        private static bool Contains(Vector2[] ring, Vector2 point)
        {
            bool inside = false;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                Vector2 a = ring[i],
                    b = ring[j];
                if (
                    (a.Y > point.Y) != (b.Y > point.Y)
                    && point.X < a.X + ((double)(b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y))
                )
                {
                    inside = !inside;
                }
            }

            return inside;
        }

        // The rings the corners alive at the full size make along the front, or null when one of them does not lead
        // back to where it started.
        private List<int[]>? FollowTopRings(int[] topOf)
        {
            var rings = new List<int[]>();
            var visited = new bool[_corners.Count];
            for (int i = 0; i < _corners.Count; i++)
            {
                if (topOf[i] < 0 || visited[i])
                    continue;

                var ring = new List<int>();
                int corner = i;
                while (topOf[corner] >= 0 && !visited[corner])
                {
                    visited[corner] = true;
                    ring.Add(topOf[corner]);
                    corner = _corners[corner].Next;
                }

                if (corner != i)
                    return null;

                rings.Add([.. ring]);
            }

            return rings;
        }

        private static (double X, double Y) At(in Corner corner, double time)
        {
            double elapsed = time - corner.Time;
            return (corner.X + (corner.VelocityX * elapsed), corner.Y + (corner.VelocityY * elapsed));
        }

        private End AddNode(double x, double y, double time)
        {
            Nodes.Add(new Node(new Vector2((float)x, (float)y), time));
            return new End(EndKind.Node, Nodes.Count - 1);
        }

        private void AddArc(End from, End to)
        {
            if (from != to)
                Arcs.Add(new Arc(from, to));
        }

        private int AddCorner(
            double x,
            double y,
            double time,
            int incoming,
            int outgoing,
            int previous,
            int next,
            End origin
        )
        {
            // A corner lies on the pieces of its two edges: after the corner before it along the one, and before the
            // corner after it along the other. Offsets that run back along each other within rounding can meet
            // past those, and a corner put there would turn a piece round, which every corner along it would then
            // take for an edge that is gone already. Such a corner stays where the event was.
            (double mx, double my) = Meet(incoming, outgoing, time, x, y);
            (double px, double py) = At(_corners[previous], time);
            (double qx, double qy) = At(_corners[next], time);
            if (
                (((mx - px) * _directionX[incoming]) + ((my - py) * _directionY[incoming]) >= -_closeEnough)
                && (((qx - mx) * _directionX[outgoing]) + ((qy - my) * _directionY[outgoing]) >= -_closeEnough)
            )
            {
                (x, y) = (mx, my);
            }

            int index = _corners.Count;
            _corners.Add(
                new Corner
                {
                    X = x,
                    Y = y,
                    Time = time,
                    Incoming = incoming,
                    Outgoing = outgoing,
                    Previous = previous,
                    Next = next,
                    Alive = true,
                    Origin = origin,
                }
            );
            Link(previous, index);
            Link(index, next);
            return index;
        }

        // Where the offsets of two edges meet. A corner is that point by definition, and the events are told from
        // it: where two edges run back along each other, the point an event happened at can lie a long way along
        // them from where their offsets meet, and a corner put there would miss what comes next.
        private (double X, double Y) Meet(int incoming, int outgoing, double time, double x, double y)
        {
            double ax = _normalX[incoming],
                ay = _normalY[incoming],
                bx = _normalX[outgoing],
                by = _normalY[outgoing];
            // Edges that go on in much the same direction meet all along themselves; the point given is as good.
            if ((ax * bx) + (ay * by) > 0)
                return (x, y);

            // Nor do offsets that run back along each other within rounding meet anywhere that means something.
            double determinant = (ax * by) - (ay * bx);
            if (Math.Abs(determinant) < 1e-3)
                return (x, y);

            double first = (_points[incoming].X * ax) + (_points[incoming].Y * ay) + time;
            double second = (_points[outgoing].X * bx) + (_points[outgoing].Y * by) + time;
            double mx = ((first * by) - (second * ay)) / determinant;
            double my = ((ax * second) - (bx * first)) / determinant;
            return Distance(mx, my, x, y) <= _size * 2 ? (mx, my) : (x, y);
        }

        // How far in front of an edge's offset a point lies.
        private double Ahead(int edge, double x, double y, double time)
        {
            return ((x - _points[edge].X) * _normalX[edge]) + ((y - _points[edge].Y) * _normalY[edge]) - time;
        }

        private void Link(int from, int to)
        {
            Corner a = _corners[from];
            a.Next = to;
            _corners[from] = a;
            Corner b = _corners[to];
            b.Previous = from;
            _corners[to] = b;
        }

        private void Kill(int index)
        {
            Corner corner = _corners[index];
            corner.Alive = false;
            _corners[index] = corner;
        }

        private void AddPiece(int edge, int start)
        {
            int current = _piece[edge];
            if (current < 0 || !_corners[current].Alive || _corners[current].Outgoing != edge)
            {
                _piece[edge] = start;
                return;
            }

            _morePieces ??= [];
            if (!_morePieces.TryGetValue(edge, out List<int>? pieces))
                _morePieces.Add(edge, pieces = []);
            pieces.Add(start);
        }

        // Gives a corner that has just been linked into the front its motion and its events. Where its two edges
        // run against each other along one line, their offsets have met along that line: the front closes up to
        // the nearer of the corners beside it, which leaves a level arc, and goes on from there.
        private void Settle(int index, double time)
        {
            while (true)
            {
                Corner corner = _corners[index];
                int previous = corner.Previous;
                int next = corner.Next;
                if (previous == index)
                {
                    Kill(index);
                    return;
                }

                double nx = _normalX[corner.Incoming] + _normalX[corner.Outgoing];
                double ny = _normalY[corner.Incoming] + _normalY[corner.Outgoing];
                double cosine =
                    (_normalX[corner.Incoming] * _normalX[corner.Outgoing])
                    + (_normalY[corner.Incoming] * _normalY[corner.Outgoing]);
                double dx = _directionX[corner.Outgoing];
                double dy = _directionY[corner.Outgoing];

                // Two edges that run back along each other leave a wedge between their offsets, which is closed
                // where it is narrower than what counts as nothing: up to the nearer of the two neighbours when
                // that one, which lies on the offset of its own edge, is that near the other's.
                (double px, double py) = At(_corners[previous], time);
                (double qx, double qy) = At(_corners[next], time);
                double toPrevious = Distance(px, py, corner.X, corner.Y);
                double toNext = Distance(qx, qy, corner.X, corner.Y);
                double reach = Math.Min(toPrevious, toNext);
                bool pair = previous == next;
                double gap =
                    toPrevious <= toNext
                        ? Math.Abs(Ahead(corner.Outgoing, px, py, time))
                        : Math.Abs(Ahead(corner.Incoming, qx, qy, time));
                // Offsets of edges that run straight back along each other never meet in a point, so they can only
                // have met along themselves.
                bool facing = cosine < -0.5 && (gap <= _closeEnough || 1 + cosine < 1e-9);
                if (!pair && !facing)
                {
                    corner.VelocityX = nx / (1 + cosine);
                    corner.VelocityY = ny / (1 + cosine);
                    corner.Moving = true;
                    _corners[index] = corner;
                    ScheduleCollapse(previous, time);
                    ScheduleCollapse(index, time);
                    // The area turns away from the incoming edge at a concave corner.
                    if ((dx * _normalX[corner.Incoming]) + (dy * _normalY[corner.Incoming]) < -1e-9)
                        ScheduleSplits(index, time);
                    return;
                }

                if (++_performed > _budget)
                    return;

                Kill(index);
                if (pair)
                {
                    // Two corners with the same two edges between them: the front has closed.
                    End end =
                        Distance(px, py, corner.X, corner.Y) <= _closeEnough && corner.Origin.Kind == EndKind.Node
                            ? corner.Origin
                            : AddNode(px, py, time);
                    AddArc(corner.Origin, end);
                    AddArc(_corners[previous].Origin, end);
                    Kill(previous);
                    return;
                }

                bool previousEnds = !(toPrevious > toNext + _closeEnough);
                bool nextEnds = !(toNext > toPrevious + _closeEnough);
                double mx =
                    previousEnds && nextEnds ? (px + qx) / 2
                    : previousEnds ? px
                    : qx;
                double my =
                    previousEnds && nextEnds ? (py + qy) / 2
                    : previousEnds ? py
                    : qy;
                // The corner's own node stands for the meeting when the front closes there. A corner is put where the
                // offsets of its edges meet, which can lie well away from the event that made it.
                End meeting =
                    reach <= _closeEnough && IsNear(corner.Origin, mx, my) ? corner.Origin : AddNode(mx, my, time);
                AddArc(corner.Origin, meeting);

                int before = previousEnds ? _corners[previous].Previous : previous;
                int after = nextEnds ? _corners[next].Next : next;
                int incoming = previousEnds ? _corners[previous].Incoming : corner.Incoming;
                int outgoing = nextEnds ? _corners[next].Outgoing : corner.Outgoing;
                if (previousEnds)
                {
                    AddArc(_corners[previous].Origin, meeting);
                    Kill(previous);
                }

                if (nextEnds)
                {
                    AddArc(_corners[next].Origin, meeting);
                    Kill(next);
                }

                // Both ended and they were each other's neighbours: nothing of the front is left here.
                if (previousEnds && nextEnds && before == next)
                    return;

                index = AddCorner(mx, my, time, incoming, outgoing, before, after, meeting);
                AddPiece(outgoing, index);
            }
        }

        private bool IsNear(End end, double x, double y)
        {
            if (end.Kind != EndKind.Node)
                return false;

            Vector2 node = Nodes[end.Index].Position;
            return Distance(node.X, node.Y, x, y) <= _closeEnough;
        }

        private static double Distance(double ax, double ay, double bx, double by)
        {
            double dx = ax - bx;
            double dy = ay - by;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }

        // The offset at which the edge from the corner to the next one is gone, if the two close in on each other.
        private void ScheduleCollapse(int index, double now)
        {
            Corner a = _corners[index];
            int other = a.Next;
            if (other == index)
                return;

            Corner b = _corners[other];
            // The corner that gets its motion later schedules this, with both motions known.
            if (!a.Moving || !b.Moving)
                return;

            double dx = _directionX[a.Outgoing];
            double dy = _directionY[a.Outgoing];
            (double ax, double ay) = At(a, now);
            (double bx, double by) = At(b, now);
            double gap = ((bx - ax) * dx) + ((by - ay) * dy);
            double closing = ((a.VelocityX - b.VelocityX) * dx) + ((a.VelocityY - b.VelocityY) * dy);
            double time;
            if (gap <= 0)
                time = now;
            else if (closing > 1e-12)
                time = now + (gap / closing);
            else
                return;

            if (time < _limit)
                _events.Enqueue(new Event(EventKind.Collapse, index, other), time);
        }

        private void Collapse(int first, int second, double time)
        {
            Corner a = _corners[first];
            Corner b = _corners[second];
            if (!a.Alive || !b.Alive || a.Next != second)
                return;

            _performed++;
            (double ax, double ay) = At(a, time);
            (double bx, double by) = At(b, time);
            double x = (ax + bx) / 2;
            double y = (ay + by) / 2;
            End node = AddNode(x, y, time);
            AddArc(a.Origin, node);
            AddArc(b.Origin, node);
            Kill(first);
            Kill(second);
            // Only these two were left: the front has closed.
            if (a.Previous == second)
                return;

            int merged = AddCorner(x, y, time, a.Incoming, b.Outgoing, a.Previous, b.Next, node);
            AddPiece(b.Outgoing, merged);
            Settle(merged, time);
        }

        // Every edge whose offset the corner can run into, with the offset at which it reaches that offset's line.
        // Whether the line still holds a piece of the front there is known only when the event comes up.
        // Most corners are gone long before the full size, and the edges within reach grow with the square of the
        // offset looked ahead to. So the search goes a step ahead, and a corner that is still there at the end of
        // it searches again from there, twice as far each time.
        private void ScheduleSplits(int index, double from)
        {
            Corner corner = _corners[index];
            double now = corner.Time;
            bool first = from <= now;
            double until = Math.Min(_size, Math.Max(from + _searchStep, from * 2));
            bool last = until >= _size;
            double end = last ? _limit : until;
            if (!last)
                _events.Enqueue(new Event(EventKind.Search, index, 0), until);

            (double sx, double sy) = At(corner, from);
            (double ex, double ey) = At(corner, until);
            double reach = until * 4;
            double left = Math.Min(sx, ex) - reach,
                right = Math.Max(sx, ex) + reach;
            double top = Math.Min(sy, ey) - reach,
                bottom = Math.Max(sy, ey) + reach;
            int firstColumn = Column(left),
                lastColumn = Column(right);
            int firstRow = Row(top),
                lastRow = Row(bottom);
            int query = ++_query;
            for (int row = firstRow; row <= lastRow; row++)
            {
                for (int column = firstColumn; column <= lastColumn; column++)
                {
                    int cell = (row * _columns) + column;
                    for (int k = _cellStarts[cell]; k < _cellStarts[cell + 1]; k++)
                    {
                        int edge = _cellEdges[k];
                        if (_seen[edge] == query)
                            continue;

                        _seen[edge] = query;
                        if (edge == corner.Incoming || edge == corner.Outgoing)
                            continue;

                        // How far the corner is in front of the edge's offset now, and how fast that shrinks.
                        Vector2 on = _points[edge];
                        double ahead =
                            ((corner.X - on.X) * _normalX[edge]) + ((corner.Y - on.Y) * _normalY[edge]) - now;
                        double closing =
                            1 - ((corner.VelocityX * _normalX[edge]) + (corner.VelocityY * _normalY[edge]));
                        if (ahead < -_closeEnough || closing <= 1e-9)
                            continue;

                        // An earlier search has what comes before this one's start.
                        double time = now + (Math.Max(ahead, 0) / closing);
                        if (time >= end || (!first && time < from))
                            continue;

                        // An offset reaches past its edge's ends by no more than a mitre lets it.
                        double along =
                            ((corner.X + (corner.VelocityX * (time - now)) - on.X) * _directionX[edge])
                            + ((corner.Y + (corner.VelocityY * (time - now)) - on.Y) * _directionY[edge]);
                        double margin = (time * 8) + _closeEnough;
                        if (along >= -margin && along <= _lengths[edge] + margin)
                            _events.Enqueue(new Event(EventKind.Split, index, edge), time);
                    }
                }
            }
        }

        private void Split(int index, int edge, double time)
        {
            Corner corner = _corners[index];
            if (!corner.Alive)
                return;

            (double x, double y) = At(corner, time);
            int start = FindPiece(index, edge, x, y, time);
            if (start < 0)
                return;

            _performed++;
            int end = _corners[start].Next;
            End node = AddNode(x, y, time);
            AddArc(corner.Origin, node);
            Kill(index);

            // The front parts in two here: one part keeps the corner's incoming edge and runs on along the edge it
            // met, the other comes along that edge and leaves by the corner's outgoing one.
            int before = corner.Previous;
            int after = corner.Next;
            int first = AddCorner(x, y, time, corner.Incoming, edge, before, end, node);
            int second = AddCorner(x, y, time, edge, corner.Outgoing, start, after, node);
            AddPiece(edge, first);
            AddPiece(corner.Outgoing, second);
            Settle(first, time);
            if (_corners[second].Alive)
                Settle(second, time);
        }

        // The corner that starts the piece of the edge's offset which holds the point, or -1.
        private int FindPiece(int corner, int edge, double x, double y, double time)
        {
            int found = Holds(_piece[edge], corner, edge, x, y, time) ? _piece[edge] : -1;
            if (found < 0 && _morePieces != null && _morePieces.TryGetValue(edge, out List<int>? pieces))
            {
                foreach (int piece in pieces)
                {
                    if (Holds(piece, corner, edge, x, y, time))
                        return piece;
                }
            }

            return found;
        }

        private bool Holds(int start, int corner, int edge, double x, double y, double time)
        {
            if (start < 0)
                return false;

            Corner a = _corners[start];
            if (!a.Alive || a.Outgoing != edge)
                return false;

            // A piece beside the corner ends where the corner is, which is their shared edge closing up.
            int end = a.Next;
            if (start == _corners[corner].Next || end == _corners[corner].Previous || start == corner || end == corner)
                return false;

            double dx = _directionX[edge];
            double dy = _directionY[edge];
            (double ax, double ay) = At(a, time);
            (double bx, double by) = At(_corners[end], time);
            double from = ((ax - x) * dx) + ((ay - y) * dy);
            double to = ((bx - x) * dx) + ((by - y) * dy);
            if (from > _closeEnough || to < -_closeEnough)
                return false;

            // The corner runs along the offsets of its own two edges. Where one of them meets this edge's offset
            // is the piece's end, so reaching the line there is no more than a piece of that edge closing up,
            // which is an event of its own.
            // A corner that starts out where a piece ends came from the event that left that end there: two
            // corners that met head on part again as two others, and those do not meet a second time. No event left
            // the outline's own corners where they are, so two of them across a neck that is nearly closed do meet.
            Corner moving = _corners[corner];
            Corner b = _corners[end];
            bool startedHere = moving.Origin.Kind == EndKind.Node && time - moving.Time <= _closeEnough;
            if (
                from >= -_closeEnough
                && (startedHere || a.Incoming == moving.Incoming || a.Incoming == moving.Outgoing)
            )
            {
                return false;
            }

            if (to <= _closeEnough && (startedHere || b.Outgoing == moving.Incoming || b.Outgoing == moving.Outgoing))
            {
                return false;
            }

            return true;
        }

        // Whether no edge comes nearer the point than the distance.
        private bool IsClear(double x, double y, double distance)
        {
            if (!(distance > 0))
                return true;

            int firstColumn = Column(x - distance),
                lastColumn = Column(x + distance);
            int firstRow = Row(y - distance),
                lastRow = Row(y + distance);
            double limit = distance * distance;
            int query = ++_query;
            for (int row = firstRow; row <= lastRow; row++)
            {
                for (int column = firstColumn; column <= lastColumn; column++)
                {
                    int cell = (row * _columns) + column;
                    for (int k = _cellStarts[cell]; k < _cellStarts[cell + 1]; k++)
                    {
                        int edge = _cellEdges[k];
                        if (_seen[edge] == query)
                            continue;

                        _seen[edge] = query;
                        Vector2 a = _points[edge],
                            b = _points[_ends[edge]];
                        double ex = (double)b.X - a.X,
                            ey = (double)b.Y - a.Y;
                        double along = Math.Clamp(
                            (((x - a.X) * ex) + ((y - a.Y) * ey)) / ((ex * ex) + (ey * ey)),
                            0,
                            1
                        );
                        double dx = x - (a.X + (ex * along)),
                            dy = y - (a.Y + (ey * along));
                        if ((dx * dx) + (dy * dy) < limit)
                            return false;
                    }
                }
            }

            return true;
        }

        private int Column(double x) => Math.Clamp((int)Math.Floor((x - _gridLeft) / _cellSize), 0, _columns - 1);

        private int Row(double y) => Math.Clamp((int)Math.Floor((y - _gridTop) / _cellSize), 0, _rows - 1);

        private void ForEachCellOf(int edge, Action<int> action)
        {
            Vector2 from = _points[edge];
            Vector2 to = _points[_ends[edge]];
            int firstColumn = Column(Math.Min(from.X, to.X)),
                lastColumn = Column(Math.Max(from.X, to.X));
            int firstRow = Row(Math.Min(from.Y, to.Y)),
                lastRow = Row(Math.Max(from.Y, to.Y));
            for (int row = firstRow; row <= lastRow; row++)
            {
                for (int column = firstColumn; column <= lastColumn; column++)
                    action((row * _columns) + column);
            }
        }
    }
}
