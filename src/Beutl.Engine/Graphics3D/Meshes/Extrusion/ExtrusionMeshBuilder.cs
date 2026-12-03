using System.Numerics;
using Beutl.Graphics;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The vertices and indices of one part of an extruded solid.
/// </summary>
/// <param name="Vertices">The vertices.</param>
/// <param name="Indices">The triangles as triplets of indices into <paramref name="Vertices"/>.</param>
internal readonly record struct ExtrusionMeshPart(Vertex3D[] Vertices, uint[] Indices)
{
    public static ExtrusionMeshPart Empty => new([], []);
}

/// <summary>
/// Builds the solid that extrudes an <see cref="ExtrusionOutline"/> by one unit along Z, as two meshes that are
/// drawn with their own materials: the front and back faces, and the side walls.
/// </summary>
/// <remarks>
/// X and Y are the outline's coordinates. The front face lies at <see cref="FrontZ"/>, toward the viewer, and the
/// back face at <see cref="BackZ"/>. Every triangle winds so that the cross product of its edges
/// (p1 - p0) x (p2 - p0) points into the solid, as in Beutl's other meshes, and its vertex normals point out of it.
/// The walls reuse the outline's points, so the faces and the walls meet edge to edge.
/// </remarks>
internal static class ExtrusionMeshBuilder
{
    /// <summary>
    /// The Z of the front face.
    /// </summary>
    public const float FrontZ = -0.5f;

    /// <summary>
    /// The Z of the back face.
    /// </summary>
    public const float BackZ = 0.5f;

    // A wall normal is shared across a corner whose edges turn by less than 30 degrees.
    private static readonly double s_smoothTurnCosine = Math.Cos(30 * Math.PI / 180);

    /// <summary>
    /// Builds the front and back faces.
    /// </summary>
    /// <param name="outline">The outline to build the faces of.</param>
    /// <param name="paintBounds">
    /// The rectangle, in the outline's coordinates, that a texture of what is painted there covers, for faces that
    /// show that texture. Null for faces that show a material's own texture.
    /// </param>
    /// <remarks>
    /// <para>
    /// For a material's texture, the front face maps U = (x - Left) / Width and V = (y - Top) / Height of the
    /// outline's bounds. The back face maps U = (Right - x) / Width with the same V, so a texture reads unmirrored
    /// from behind.
    /// </para>
    /// <para>
    /// For the paint, both faces map U = (x - Left) / Width and V = (y - Top) / Height of
    /// <paramref name="paintBounds"/>, so every point of either face shows what is painted at that point, and the
    /// paint reads mirrored from behind, as the shape itself does.
    /// </para>
    /// </remarks>
    public static ExtrusionMeshPart BuildFaces(ExtrusionOutline outline, Rect? paintBounds = null)
    {
        ArgumentNullException.ThrowIfNull(outline);
        var vertices = new List<Vertex3D>(outline.Points.Length * 2);
        var indices = new List<uint>(outline.Triangles.Length * 2);
        AppendFlatFaces(outline, new FaceMapping(outline, paintBounds), vertices, indices);
        return new ExtrusionMeshPart([.. vertices], [.. indices]);
    }

    /// <summary>
    /// Builds the front and back faces with their edges bevelled: a flat chamfer from the outline, which it leaves
    /// <paramref name="bevelDepth"/> behind each face, to the face <see cref="ExtrusionBevel.Size"/> inside it.
    /// </summary>
    /// <param name="outline">The outline to build the faces of.</param>
    /// <param name="bevel">The bevel's outlines on <paramref name="outline"/>, or null for faces without a bevel.</param>
    /// <param name="bevelDepth">
    /// How far each bevel reaches along Z, as a share of the solid's depth: half of it at most. Zero or less gives
    /// faces without a bevel.
    /// </param>
    /// <param name="paintBounds">As for the faces without a bevel.</param>
    /// <remarks>
    /// <para>
    /// The flat part of a face is the bevel's inner outline, and the bevel covers the band around it. A point of the
    /// outline lies <paramref name="bevelDepth"/> behind the front face, or before the back face, and a point of
    /// the inner outline on the face. Where the outline is narrower than twice the bevel's size it has no inner
    /// outline, so the band is flat there, at the depth of the outline's points.
    /// </para>
    /// <para>
    /// A bevel vertex takes the normal of the chamfer on the ring edges at its point, not of its triangle: along
    /// (n.x * depth, n.y * depth, -size) on the front for an edge whose normal on the canvas is n, away from the
    /// outline's area. As on the walls, the normal is shared across a ring point where the edges turn by less
    /// than 30 degrees, so a curve is smooth, and at a sharper corner each side of the line that halves the corner
    /// keeps its own. A triangle that faces away from the normal its point would give it keeps its own.
    /// </para>
    /// <para>
    /// The texture coordinates are those the faces give the same X and Y, and the tangent runs along U on the
    /// chamfer.
    /// </para>
    /// </remarks>
    public static ExtrusionMeshPart BuildFaces(
        ExtrusionOutline outline, ExtrusionBevel? bevel, float bevelDepth, Rect? paintBounds = null)
    {
        ArgumentNullException.ThrowIfNull(outline);
        bevelDepth = ClampBevelDepth(bevelDepth);
        if (bevel == null || bevelDepth == 0)
            return BuildFaces(outline, paintBounds);

        var mapping = new FaceMapping(outline, paintBounds);
        var vertices = new List<Vertex3D>((outline.Points.Length + bevel.Band.Points.Length) * 2);
        var indices = new List<uint>((outline.Triangles.Length + bevel.Band.Triangles.Length) * 2);
        if (bevel.Inner is { } inner)
            AppendFlatFaces(inner, mapping, vertices, indices);

        var band = new BandBuilder(bevel, bevelDepth, mapping, vertices, indices);
        band.Append(front: true);
        band.Append(front: false);
        return new ExtrusionMeshPart([.. vertices], [.. indices]);
    }

    /// <summary>
    /// Builds the side walls, one quad per ring edge.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A wall normal points away from the filled area. It is smoothed across a ring point where the edges turn by
    /// less than 30 degrees, and each edge keeps its own normal at a sharper corner.
    /// </para>
    /// <para>
    /// U is the distance along the ring, in the ring's direction, divided by its length, and starts again at the
    /// ring's first point. V is 0 at the front edge and 1 at the back edge. The tangent runs along U, so a
    /// texture reads unmirrored from outside the solid.
    /// </para>
    /// </remarks>
    public static ExtrusionMeshPart BuildWalls(ExtrusionOutline outline)
    {
        return BuildWalls(outline, 0);
    }

    /// <summary>
    /// Builds the side walls of a solid whose faces are bevelled <paramref name="bevelDepth"/> deep, as a share of
    /// the solid's depth. The walls span what the two bevels leave between them, which is nothing when each is
    /// half the depth.
    /// </summary>
    public static ExtrusionMeshPart BuildWalls(ExtrusionOutline outline, float bevelDepth)
    {
        ArgumentNullException.ThrowIfNull(outline);
        bevelDepth = ClampBevelDepth(bevelDepth);
        float frontZ = FrontEdgeZ(bevelDepth);
        float backZ = BackEdgeZ(bevelDepth);
        // Walls without height would lie along the edge where the two bevels meet, and close nothing.
        if (!(frontZ < backZ))
            return ExtrusionMeshPart.Empty;

        int capacity = 0;
        foreach (ExtrusionRing ring in outline.Rings)
            capacity += ring.Count;

        var vertices = new List<Vertex3D>(capacity * 4);
        var indices = new List<uint>(capacity * 6);
        foreach (ExtrusionRing ring in outline.Rings)
            AppendRing(outline.Points.AsSpan(ring.Start, ring.Count), frontZ, backZ, vertices, indices);

        return new ExtrusionMeshPart([.. vertices], [.. indices]);
    }

    private static float ClampBevelDepth(float bevelDepth)
    {
        return bevelDepth > 0 ? Math.Min(bevelDepth, (BackZ - FrontZ) / 2) : 0;
    }

    // The Z of the outline's points on a bevelled solid: where the front and the back bevel meet the walls. The
    // faces and the walls take it from here, so they meet at the same floats.
    private static float FrontEdgeZ(float bevelDepth) => FrontZ + bevelDepth;

    private static float BackEdgeZ(float bevelDepth) => BackZ - bevelDepth;

    // Both sides of the outline's area, flat at FrontZ and at BackZ.
    private static void AppendFlatFaces(
        ExtrusionOutline outline, FaceMapping mapping, List<Vertex3D> vertices, List<uint> indices)
    {
        Vector2[] points = outline.Points;
        int[] triangles = outline.Triangles;
        uint front = (uint)vertices.Count;
        foreach (Vector2 point in points)
        {
            vertices.Add(new Vertex3D(
                new Vector3(point.X, point.Y, FrontZ), -Vector3.UnitZ, mapping.Front(point), FaceMapping.FrontTangent));
        }

        uint back = (uint)vertices.Count;
        foreach (Vector2 point in points)
        {
            vertices.Add(new Vertex3D(
                new Vector3(point.X, point.Y, BackZ), Vector3.UnitZ, mapping.Back(point), mapping.BackTangent));
        }

        // The outline's triangles run counter-clockwise on the canvas, so their winding points toward -Z: into the
        // solid from the back face. The front face reverses them.
        for (int t = 0; t < triangles.Length; t += 3)
        {
            indices.Add(front + (uint)triangles[t]);
            indices.Add(front + (uint)triangles[t + 2]);
            indices.Add(front + (uint)triangles[t + 1]);
        }

        for (int t = 0; t < triangles.Length; t += 3)
        {
            indices.Add(back + (uint)triangles[t]);
            indices.Add(back + (uint)triangles[t + 1]);
            indices.Add(back + (uint)triangles[t + 2]);
        }
    }

    private static void AppendRing(
        ReadOnlySpan<Vector2> points, float frontZ, float backZ, List<Vertex3D> vertices, List<uint> indices)
    {
        int count = points.Length;
        // Edge i runs from point i to point i + 1; its direction and length are in double.
        var directions = new Vector2D[count];
        var distances = new double[count + 1];
        for (int i = 0; i < count; i++)
        {
            Vector2 a = points[i];
            Vector2 b = points[(i + 1) % count];
            double dx = (double)b.X - a.X;
            double dy = (double)b.Y - a.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            directions[i] = new Vector2D(dx / length, dy / length);
            distances[i + 1] = distances[i] + length;
        }

        double perimeter = distances[count];
        uint startFront = 0;
        for (int i = 0; i < count; i++)
        {
            Vector2D direction = directions[i];
            if (i == 0 || !IsSmooth(directions[i - 1], direction))
            {
                startFront = (uint)vertices.Count;
                Vector2D start = i == 0 && IsSmooth(directions[count - 1], direction)
                    ? Average(directions[count - 1], direction)
                    : direction;
                AppendPair(vertices, points[i], frontZ, backZ, start, distances[i] / perimeter);
            }

            int next = (i + 1) % count;
            Vector2D end = IsSmooth(direction, directions[next]) ? Average(direction, directions[next]) : direction;
            uint endFront = (uint)vertices.Count;
            // The last edge ends at U = 1 on its own pair, where the first edge started at U = 0.
            AppendPair(vertices, points[next], frontZ, backZ, end, i == count - 1 ? 1 : distances[i + 1] / perimeter);

            // Front-start, front-end, back-end and front-start, back-end, back-start: the winding points away from
            // the edge's outward normal, into the solid.
            indices.Add(startFront);
            indices.Add(endFront);
            indices.Add(endFront + 1);
            indices.Add(startFront);
            indices.Add(endFront + 1);
            indices.Add(startFront + 1);

            startFront = endFront;
        }
    }

    // A front and a back vertex at the point. The filled area is on the left of the ring's direction on the canvas,
    // so the outward normal is the direction turned to its right: (-dy, dx) with +Y down.
    private static void AppendPair(
        List<Vertex3D> vertices, Vector2 point, float frontZ, float backZ, Vector2D direction, double u)
    {
        var normal = new Vector3((float)-direction.Y, (float)direction.X, 0);
        var tangent = new Vector4((float)direction.X, (float)direction.Y, 0, 1);
        vertices.Add(new Vertex3D(new Vector3(point.X, point.Y, frontZ), normal, new Vector2((float)u, 0), tangent));
        vertices.Add(new Vertex3D(new Vector3(point.X, point.Y, backZ), normal, new Vector2((float)u, 1), tangent));
    }

    private static bool IsSmooth(Vector2D incoming, Vector2D outgoing)
    {
        return incoming.X * outgoing.X + incoming.Y * outgoing.Y > s_smoothTurnCosine;
    }

    private static Vector2D Average(Vector2D a, Vector2D b)
    {
        double x = a.X + b.X;
        double y = a.Y + b.Y;
        double length = Math.Sqrt(x * x + y * y);
        return new Vector2D(x / length, y / length);
    }

    private readonly record struct Vector2D(double X, double Y)
    {
        public double Dot(Vector2D other) => X * other.X + Y * other.Y;
    }

    // The texture coordinates and the tangents of the faces, which the bevels share.
    private readonly struct FaceMapping(ExtrusionOutline outline, Rect? paintBounds)
    {
        public static readonly Vector4 FrontTangent = new(1, 0, 0, 1);

        private readonly Rect _bounds = paintBounds ?? outline.Bounds;

        // Whether U runs toward -X on the back face, as it does for a material's texture.
        public bool MirrorsBack { get; } = paintBounds is null;

        // The tangent runs along U. A shader takes the bitangent as N x T times the tangent's w, which must point
        // toward decreasing V. On the back face that is so where U runs toward -X; where it runs toward +X, N x T
        // points the other way and w = -1 turns it back.
        public Vector4 BackTangent => MirrorsBack ? new Vector4(-1, 0, 0, 1) : new Vector4(1, 0, 0, -1);

        public Vector2 Front(Vector2 point)
        {
            return new Vector2((point.X - _bounds.Left) / _bounds.Width, (point.Y - _bounds.Top) / _bounds.Height);
        }

        public Vector2 Back(Vector2 point)
        {
            return MirrorsBack
                ? new Vector2((_bounds.Right - point.X) / _bounds.Width, (point.Y - _bounds.Top) / _bounds.Height)
                : Front(point);
        }
    }

    // Appends the bevels: the band of a bevel, sloping from the outline's rings to the inner outline's.
    private sealed class BandBuilder
    {
        // Which normal of a ring point a vertex takes: the one of the edge that ends there, of the edge that starts
        // there, or the one between them, which is the only one where the ring is smooth.
        private const int Between = 0;
        private const int Incoming = 1;
        private const int Outgoing = 2;

        // A corner's triangle lies on the line that halves the corner when it is within this sine of it.
        private const double OnTheLine = 1e-4;

        private readonly ExtrusionOutline _band;
        private readonly double _size;
        private readonly double _depth;
        private readonly float _frontEdgeZ;
        private readonly float _backEdgeZ;
        private readonly FaceMapping _mapping;
        private readonly List<Vertex3D> _vertices;
        private readonly List<uint> _indices;
        private readonly RingPoint[] _points;

        // The vertex of each point and normal on the side being appended, or -1.
        private readonly int[] _cache;

        public BandBuilder(
            ExtrusionBevel bevel, float bevelDepth, FaceMapping mapping, List<Vertex3D> vertices, List<uint> indices)
        {
            _band = bevel.Band;
            _size = bevel.Size;
            _depth = bevelDepth;
            _frontEdgeZ = FrontEdgeZ(bevelDepth);
            _backEdgeZ = BackEdgeZ(bevelDepth);
            _mapping = mapping;
            _vertices = vertices;
            _indices = indices;
            _points = new RingPoint[_band.Points.Length];
            _cache = new int[_band.Points.Length * 3];

            Vector2[] points = _band.Points;
            for (int r = 0; r < _band.Rings.Length; r++)
            {
                ExtrusionRing ring = _band.Rings[r];
                bool inner = bevel.BandRingsAreInner[r];
                for (int i = 0; i < ring.Count; i++)
                {
                    int index = ring.Start + i;
                    Vector2D incoming = Direction(points[ring.Start + (i + ring.Count - 1) % ring.Count], points[index]);
                    Vector2D outgoing = Direction(points[index], points[ring.Start + (i + 1) % ring.Count]);
                    _points[index] = new RingPoint(incoming, outgoing, inner, IsSmooth(incoming, outgoing));
                }
            }
        }

        public void Append(bool front)
        {
            Array.Fill(_cache, -1);
            int[] triangles = _band.Triangles;
            for (int t = 0; t < triangles.Length; t += 3)
            {
                int a = triangles[t];
                int b = triangles[t + 1];
                int c = triangles[t + 2];
                Slope? slope = GetSlope(a, b, c);
                uint first = Corner(a, b, c, slope, front);
                uint second = Corner(b, c, a, slope, front);
                uint third = Corner(c, a, b, slope, front);
                // As on the flat faces: the band's triangles wind into the solid from the back, and the front
                // reverses them.
                _indices.Add(first);
                _indices.Add(front ? third : second);
                _indices.Add(front ? second : third);
            }
        }

        // The vertex of the triangle's corner at the point, whose other corners are at q and r.
        private uint Corner(int point, int q, int r, Slope? slope, bool front)
        {
            int which = ChooseNormal(point, q, r);
            Vector2D normal = GetNormal(point, which);
            // A triangle can slope away from the edges at its corner where the band is not a plain strip, as
            // between a ring and a part of the inner outline that belongs to other edges. Its own normal is then
            // the one that points out of the solid.
            if (slope is { } own && normal.Dot(own.Normal) < 0)
                return Add(point, own.Normal, own.Run, front);

            ref int cached = ref _cache[point * 3 + which];
            if (cached < 0)
                cached = (int)Add(point, normal, _size, front);
            return (uint)cached;
        }

        // The two bevels of a sharp corner meet along the line that halves it, so the side of that line the
        // triangle lies on decides which edge's normal its corner takes. A triangle across the line, as where the
        // inner outline cuts a corner off, takes the normal between them.
        private int ChooseNormal(int point, int q, int r)
        {
            RingPoint ringPoint = _points[point];
            if (ringPoint.IsSmooth)
                return Between;

            // Points on this side of the halving line are nearer the edge that starts here.
            var toOutgoing = new Vector2D(
                ringPoint.Incoming.X + ringPoint.Outgoing.X, ringPoint.Incoming.Y + ringPoint.Outgoing.Y);
            double sideOfQ = Direction(_band.Points[point], _band.Points[q]).Dot(toOutgoing);
            double sideOfR = Direction(_band.Points[point], _band.Points[r]).Dot(toOutgoing);
            double low = Math.Min(sideOfQ, sideOfR);
            double high = Math.Max(sideOfQ, sideOfR);
            if (low >= -OnTheLine && high > OnTheLine)
                return Outgoing;
            if (high <= OnTheLine && low < -OnTheLine)
                return Incoming;
            return Between;
        }

        // The normal on the canvas of the bevel at the point: away from the outline's area, which lies on the left
        // of the outline's rings and on the right of the inner outline's as the band runs them.
        private Vector2D GetNormal(int point, int which)
        {
            RingPoint ringPoint = _points[point];
            Vector2D direction = which switch
            {
                Incoming => ringPoint.Incoming,
                Outgoing => ringPoint.Outgoing,
                _ => Average(ringPoint.Incoming, ringPoint.Outgoing),
            };
            // An edge that turns straight back has no direction between its two.
            if (!double.IsFinite(direction.X) || !double.IsFinite(direction.Y))
                direction = ringPoint.Outgoing;

            return ringPoint.IsInner
                ? new Vector2D(direction.Y, -direction.X)
                : new Vector2D(-direction.Y, direction.X);
        }

        // The slope of a triangle with corners on both outlines: the two on one outline are level, so it descends
        // across their edge, from the inner outline's side to the outline's.
        private Slope? GetSlope(int a, int b, int c)
        {
            bool innerA = _points[a].IsInner, innerB = _points[b].IsInner, innerC = _points[c].IsInner;
            if (innerA == innerB && innerB == innerC)
                return null;

            // The corner alone on its outline, and the two on the other.
            (int alone, int from, int to) = innerA == innerB ? (c, a, b) : innerA == innerC ? (b, c, a) : (a, b, c);
            Vector2[] points = _band.Points;
            Vector2D edge = Direction(points[from], points[to]);
            if (!double.IsFinite(edge.X) || !double.IsFinite(edge.Y))
                return null;

            var across = new Vector2D(-edge.Y, edge.X);
            double distance = ((double)points[alone].X - points[from].X) * across.X
                + ((double)points[alone].Y - points[from].Y) * across.Y;
            if (distance == 0)
                return null;

            // Toward the corner alone when that is the outline's, away from it when it is the inner outline's.
            bool towardAlone = !_points[alone].IsInner;
            if (towardAlone != distance > 0)
                across = new Vector2D(-across.X, -across.Y);

            return new Slope(across, Math.Abs(distance));
        }

        // Adds a vertex at the point for a chamfer that descends by the bevel's depth over the run, along the
        // normal on the canvas.
        private uint Add(int point, Vector2D normal, double run, bool front)
        {
            Vector2 position = _band.Points[point];
            bool inner = _points[point].IsInner;
            float z = front ? (inner ? FrontZ : _frontEdgeZ) : (inner ? BackZ : _backEdgeZ);

            // In double: the size may be far beyond the depth.
            double x = normal.X * _depth;
            double y = normal.Y * _depth;
            double towardFace = front ? -run : run;
            double length = Math.Sqrt(x * x + y * y + towardFace * towardFace);
            x /= length;
            y /= length;
            towardFace /= length;

            // The tangent runs along U on the chamfer: in the plane of X and Z, at a right angle to the normal.
            // It is never without length, as the normal always leans toward its face.
            float alongU = front || !_mapping.MirrorsBack ? 1 : -1;
            double sign = towardFace < 0 ? -alongU : alongU;
            double tangentLength = Math.Sqrt(x * x + towardFace * towardFace);
            var tangent = new Vector4(
                (float)(sign * towardFace / tangentLength),
                0,
                (float)(-sign * x / tangentLength),
                front ? FaceMapping.FrontTangent.W : _mapping.BackTangent.W);

            uint index = (uint)_vertices.Count;
            _vertices.Add(new Vertex3D(
                new Vector3(position.X, position.Y, z),
                new Vector3((float)x, (float)y, (float)towardFace),
                front ? _mapping.Front(position) : _mapping.Back(position),
                tangent));
            return index;
        }

        private static Vector2D Direction(Vector2 from, Vector2 to)
        {
            double dx = (double)to.X - from.X;
            double dy = (double)to.Y - from.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            return new Vector2D(dx / length, dy / length);
        }

        private readonly record struct RingPoint(Vector2D Incoming, Vector2D Outgoing, bool IsInner, bool IsSmooth);

        // A triangle's own normal on the canvas, and the distance on the canvas over which it descends by the
        // bevel's depth.
        private readonly record struct Slope(Vector2D Normal, double Run);
    }
}
