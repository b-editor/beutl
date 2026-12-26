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

// A direction or a normal on the canvas, in double.
internal readonly record struct ExtrusionVector(double X, double Y)
{
    // Normals are shared across a turn of less than 30 degrees: on walls, on bevels and around a roof's points.
    public static readonly double SmoothTurnCosine = Math.Cos(30 * Math.PI / 180);

    public double Dot(ExtrusionVector other) => X * other.X + Y * other.Y;

    public static bool IsSmooth(ExtrusionVector incoming, ExtrusionVector outgoing)
    {
        return incoming.X * outgoing.X + incoming.Y * outgoing.Y > SmoothTurnCosine;
    }

    public static ExtrusionVector Average(ExtrusionVector a, ExtrusionVector b)
    {
        double x = a.X + b.X;
        double y = a.Y + b.Y;
        double length = Math.Sqrt(x * x + y * y);
        return new ExtrusionVector(x / length, y / length);
    }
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

    /// <summary>
    /// How far inside the outline the walls read the paint, in the outline's units.
    /// </summary>
    /// <remarks>
    /// A chord of the outline can lie outside the curve it replaces by the tolerance, where nothing is painted, so
    /// the walls read that far inside. Farther in they would miss more of a thin stroke along the outline. It does
    /// not have to clear the anti-aliased edge, whose color is divided by its coverage.
    /// </remarks>
    internal const float PaintInset = ExtrusionOutline.DefaultTolerance;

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
        var vertices = new Vertex3D[outline.Points.Length * 2];
        var indices = new uint[outline.Triangles.Length * 2];
        WriteFlatFaces(outline, new FaceMapping(outline, paintBounds), vertices, 0, indices, 0);
        return new ExtrusionMeshPart(vertices, indices);
    }

    /// <summary>
    /// Builds the front and back faces with their edges bevelled, from the outline, which a bevel leaves
    /// <paramref name="bevelDepth"/> behind each face, to the face <see cref="ExtrusionBevel.Size"/> inside it.
    /// </summary>
    /// <param name="outline">The outline to build the faces of.</param>
    /// <param name="bevel">The bevel's outlines on <paramref name="outline"/>, or null for faces without a bevel.</param>
    /// <param name="bevelDepth">
    /// How far each bevel reaches along Z, as a share of the solid's depth: half of it at most. Zero or less gives
    /// faces without a bevel.
    /// </param>
    /// <param name="paintBounds">As for the faces without a bevel.</param>
    /// <param name="profile">The shape of the bevel across its width.</param>
    /// <remarks>
    /// <para>
    /// The flat part of a face is the bevel's inner outline, and the bevel covers the band around it. A point of the
    /// outline lies <paramref name="bevelDepth"/> behind the front face, or before the back face, and a point of
    /// the inner outline on the face. Where the outline is narrower than twice the bevel's size it has no inner
    /// outline: the bevels of its two sides meet in a ridge, and a point of the band there lies behind the face by
    /// the share of <paramref name="bevelDepth"/> that its height still lacks of the size. Every slope of a bevel
    /// is then as steep as the others, and the back is the mirror of the front.
    /// </para>
    /// <para>
    /// A vertex of a chamfer takes the normal of the chamfer on the ring edges at its point, not of its triangle: along
    /// (n.x * depth, n.y * depth, -size) on the front for an edge whose normal on the canvas is n, away from the
    /// outline's area. As on the walls, the normal is shared across a ring point where the edges turn by less
    /// than 30 degrees, so a curve is smooth, and at a sharper corner each side of the line that halves the corner
    /// keeps its own. A triangle that faces away from the normal its point would give it keeps its own. A point
    /// inside the band, on a ridge or a crease, has no ring edges: there the triangles that slope the same way
    /// within 30 degrees share a normal, and each side of the ridge keeps its own.
    /// </para>
    /// <para>
    /// The texture coordinates are those the faces give the same X and Y, and the tangent runs along U on the
    /// bevel.
    /// </para>
    /// <para>
    /// <see cref="ExtrusionBevelProfile.Round"/> builds a quarter of an ellipse whose radii are the bevel's size
    /// and <paramref name="bevelDepth"/>. A point of the band at height h, of the size s, lies
    /// <paramref name="bevelDepth"/> * (1 - sqrt(1 - (1 - h / s)^2)) behind the front face, or before the back
    /// face: the outline where the chamfer has it, the inner outline on the face, and what is between them
    /// farther out than the chamfer. The band is cut into <see cref="ExtrusionBandSteps.Count"/> steps that follow
    /// the curve, see <see cref="ExtrusionBandSteps"/>. A ridge lies where the rule puts its height, below the
    /// face, and the two sides still meet in a crease there.
    /// </para>
    /// <para>
    /// Its normals follow the curve and not the steps: a vertex has the normal of the ellipse at its height,
    /// which points along the canvas on the outline, as the wall's does, and along Z on the inner outline, as
    /// the face's does. Its direction on the canvas is the one the chamfer has there, so the normals are shared
    /// and kept apart where the chamfer's are, but for a few corners on the outline that take their triangle's own.
    /// </para>
    /// </remarks>
    public static ExtrusionMeshPart BuildFaces(
        ExtrusionOutline outline,
        ExtrusionBevel? bevel,
        float bevelDepth,
        Rect? paintBounds = null,
        ExtrusionBevelProfile profile = ExtrusionBevelProfile.Chamfer
    )
    {
        ArgumentNullException.ThrowIfNull(outline);
        bevelDepth = ClampBevelDepth(bevelDepth);
        if (bevel == null || bevelDepth == 0)
            return BuildFaces(outline, paintBounds);

        // This runs each time a depth changes, so either profile fills its arrays in place.
        if (profile == ExtrusionBevelProfile.Round)
            return BuildRoundedFaces(outline, bevel, bevelDepth, paintBounds);

        var mapping = new FaceMapping(outline, paintBounds);
        ExtrusionBandCorners corners = bevel.BandCorners;
        int flatPoints = bevel.Inner?.Points.Length ?? 0;
        int flatCorners = bevel.Inner?.Triangles.Length ?? 0;
        var vertices = new Vertex3D[(flatPoints + corners.Vertices.Length) * 2];
        var indices = new uint[(flatCorners + corners.Corners.Length) * 2];
        if (bevel.Inner is { } inner)
            WriteFlatFaces(inner, mapping, vertices, 0, indices, 0);

        var band = new BandBuilder(bevel, bevelDepth, mapping);
        band.Write(front: true, vertices, flatPoints * 2, indices, flatCorners * 2);
        band.Write(
            front: false,
            vertices,
            (flatPoints * 2) + corners.Vertices.Length,
            indices,
            (flatCorners * 2) + corners.Corners.Length
        );
        return new ExtrusionMeshPart(vertices, indices);
    }

    private static ExtrusionMeshPart BuildRoundedFaces(
        ExtrusionOutline outline,
        ExtrusionBevel bevel,
        float bevelDepth,
        Rect? paintBounds
    )
    {
        var mapping = new FaceMapping(outline, paintBounds);
        ExtrusionBandSteps steps = bevel.BandSteps;
        int flatPoints = bevel.Inner?.Points.Length ?? 0;
        int flatCorners = bevel.Inner?.Triangles.Length ?? 0;
        var vertices = new Vertex3D[(flatPoints + steps.Vertices.Length) * 2];
        var indices = new uint[(flatCorners + steps.Corners.Length) * 2];
        if (bevel.Inner is { } inner)
            WriteFlatFaces(inner, mapping, vertices, 0, indices, 0);

        var band = new RoundBandBuilder(steps, bevelDepth, mapping);
        band.Write(front: true, vertices, flatPoints * 2, indices, flatCorners * 2);
        band.Write(
            front: false,
            vertices,
            (flatPoints * 2) + steps.Vertices.Length,
            indices,
            (flatCorners * 2) + steps.Corners.Length
        );
        return new ExtrusionMeshPart(vertices, indices);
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
    /// <param name="outline">The outline to build the walls on.</param>
    /// <param name="bevelDepth">How far each bevel reaches along Z, or zero without a bevel.</param>
    /// <param name="paintBounds">
    /// The rectangle, in the outline's coordinates, that a texture of what is painted there covers, for walls that
    /// show the paint at the outline. Null for walls that show a material's own texture.
    /// </param>
    /// <remarks>
    /// For the paint, both ends of a wall map a ring point to the same place of the texture, as the faces map it
    /// there, so the color at the outline runs straight along the depth. The place lies <see cref="PaintInset"/>
    /// inside the area.
    /// </remarks>
    public static ExtrusionMeshPart BuildWalls(ExtrusionOutline outline, float bevelDepth, Rect? paintBounds = null)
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
            AppendRing(outline.Points.AsSpan(ring.Start, ring.Count), frontZ, backZ, paintBounds, vertices, indices);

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

    // Both sides of the outline's area, flat at FrontZ and at BackZ, from firstVertex and firstIndex on.
    private static void WriteFlatFaces(
        ExtrusionOutline outline,
        FaceMapping mapping,
        Vertex3D[] vertices,
        int firstVertex,
        uint[] indices,
        int firstIndex
    )
    {
        Vector2[] points = outline.Points;
        int[] triangles = outline.Triangles;
        for (int i = 0; i < points.Length; i++)
        {
            Vector2 point = points[i];
            vertices[firstVertex + i] = new Vertex3D(
                new Vector3(point.X, point.Y, FrontZ),
                -Vector3.UnitZ,
                mapping.Front(point),
                FaceMapping.FrontTangent
            );
        }

        int backVertex = firstVertex + points.Length;
        for (int i = 0; i < points.Length; i++)
        {
            Vector2 point = points[i];
            vertices[backVertex + i] = new Vertex3D(
                new Vector3(point.X, point.Y, BackZ),
                Vector3.UnitZ,
                mapping.Back(point),
                mapping.BackTangent
            );
        }

        // The outline's triangles run counter-clockwise on the canvas, so their winding points toward -Z: into the
        // solid from the back face. The front face reverses them.
        uint front = (uint)firstVertex;
        for (int t = 0; t < triangles.Length; t += 3)
        {
            indices[firstIndex + t] = front + (uint)triangles[t];
            indices[firstIndex + t + 1] = front + (uint)triangles[t + 2];
            indices[firstIndex + t + 2] = front + (uint)triangles[t + 1];
        }

        uint back = (uint)backVertex;
        int backIndex = firstIndex + triangles.Length;
        for (int t = 0; t < triangles.Length; t += 3)
        {
            indices[backIndex + t] = back + (uint)triangles[t];
            indices[backIndex + t + 1] = back + (uint)triangles[t + 1];
            indices[backIndex + t + 2] = back + (uint)triangles[t + 2];
        }
    }

    private static void AppendRing(
        ReadOnlySpan<Vector2> points,
        float frontZ,
        float backZ,
        Rect? paintBounds,
        List<Vertex3D> vertices,
        List<uint> indices
    )
    {
        int count = points.Length;
        // Edge i runs from point i to point i + 1; its direction and length are in double.
        var directions = new ExtrusionVector[count];
        var distances = new double[count + 1];
        for (int i = 0; i < count; i++)
        {
            Vector2 a = points[i];
            Vector2 b = points[(i + 1) % count];
            double dx = (double)b.X - a.X;
            double dy = (double)b.Y - a.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            directions[i] = new ExtrusionVector(dx / length, dy / length);
            distances[i + 1] = distances[i] + length;
        }

        double perimeter = distances[count];
        Vector2[]? paint = paintBounds is { } bounds ? MapToPaint(points, directions, bounds) : null;
        uint startFront = 0;
        for (int i = 0; i < count; i++)
        {
            ExtrusionVector direction = directions[i];
            if (i == 0 || !ExtrusionVector.IsSmooth(directions[i - 1], direction))
            {
                startFront = (uint)vertices.Count;
                ExtrusionVector start =
                    i == 0 && ExtrusionVector.IsSmooth(directions[count - 1], direction)
                        ? ExtrusionVector.Average(directions[count - 1], direction)
                        : direction;
                AppendPair(vertices, points[i], frontZ, backZ, start, distances[i] / perimeter, paint?[i]);
            }

            int next = (i + 1) % count;
            ExtrusionVector end = ExtrusionVector.IsSmooth(direction, directions[next])
                ? ExtrusionVector.Average(direction, directions[next])
                : direction;
            uint endFront = (uint)vertices.Count;
            // The last edge ends at U = 1 on its own pair, where the first edge started at U = 0.
            AppendPair(
                vertices,
                points[next],
                frontZ,
                backZ,
                end,
                i == count - 1 ? 1 : distances[i + 1] / perimeter,
                paint?[next]
            );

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

    // Where each ring point reads the paint: PaintInset from it into the area, along the line that halves its corner.
    // Both edges of a point share the place, so the color goes on around a corner.
    private static Vector2[] MapToPaint(ReadOnlySpan<Vector2> points, ExtrusionVector[] directions, Rect bounds)
    {
        var mapped = new Vector2[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            ExtrusionVector incoming = directions[(i + points.Length - 1) % points.Length];
            ExtrusionVector outgoing = directions[i];
            // The filled area is on the left of a direction (x, y) on the canvas: toward (y, -x).
            double x = incoming.Y + outgoing.Y;
            double y = -incoming.X - outgoing.X;
            // The two directions cancel out where the ring turns straight back.
            double length = Math.Sqrt((x * x) + (y * y));
            double scale = length > 0 ? PaintInset / length : 0;
            mapped[i] = new Vector2(
                (float)((points[i].X + (x * scale) - bounds.Left) / bounds.Width),
                (float)((points[i].Y + (y * scale) - bounds.Top) / bounds.Height)
            );
        }

        return mapped;
    }

    // A front and a back vertex at the point. The filled area is on the left of the ring's direction on the canvas,
    // so the outward normal is the direction turned to its right: (-dy, dx) with +Y down. Both vertices read the
    // paint at the same place, where the walls show it.
    private static void AppendPair(
        List<Vertex3D> vertices,
        Vector2 point,
        float frontZ,
        float backZ,
        ExtrusionVector direction,
        double u,
        Vector2? paint
    )
    {
        var normal = new Vector3((float)-direction.Y, (float)direction.X, 0);
        var tangent = new Vector4((float)direction.X, (float)direction.Y, 0, 1);
        Vector2 front = paint ?? new Vector2((float)u, 0);
        Vector2 back = paint ?? new Vector2((float)u, 1);
        vertices.Add(new Vertex3D(new Vector3(point.X, point.Y, frontZ), normal, front, tangent));
        vertices.Add(new Vertex3D(new Vector3(point.X, point.Y, backZ), normal, back, tangent));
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

    // Writes the bevels: the band of a bevel, sloping from the outline's rings to the inner outline's. Which
    // vertices the band needs, and their normals on the canvas, come with the bevel's outlines. Only what the
    // depth decides is worked out here, as this runs each time a depth changes.
    private readonly struct BandBuilder(ExtrusionBevel bevel, float bevelDepth, FaceMapping mapping)
    {
        private readonly double _depth = bevelDepth;
        private readonly float _frontEdgeZ = FrontEdgeZ(bevelDepth);
        private readonly float _backEdgeZ = BackEdgeZ(bevelDepth);

        public void Write(bool front, Vertex3D[] vertices, int firstVertex, uint[] indices, int firstIndex)
        {
            ExtrusionBandCorners corners = bevel.BandCorners;
            ExtrusionBandCorners.Vertex[] source = corners.Vertices;
            for (int i = 0; i < source.Length; i++)
                vertices[firstVertex + i] = Create(source[i], corners, front);

            int[] triangles = corners.Corners;
            uint first = (uint)firstVertex;
            for (int t = 0; t < triangles.Length; t += 3)
            {
                // As on the flat faces: the band's triangles wind into the solid from the back, and the front
                // reverses them.
                indices[firstIndex + t] = first + (uint)triangles[t];
                indices[firstIndex + t + 1] = first + (uint)triangles[front ? t + 2 : t + 1];
                indices[firstIndex + t + 2] = first + (uint)triangles[front ? t + 1 : t + 2];
            }
        }

        // The vertex of a chamfer that descends by the bevel's depth over the vertex's run, along its normal on
        // the canvas.
        private Vertex3D Create(ExtrusionBandCorners.Vertex vertex, ExtrusionBandCorners corners, bool front)
        {
            int point = vertex.Point;
            Vector2 position = bevel.Band.Points[point];
            float z;
            if (point >= corners.RingPoints)
            {
                // A point inside the band lies as far behind the face as the bevel still has to rise there. From
                // the face, in double: a point at the full height lies on the face.
                double behind = _depth * (1 - (bevel.BandHeights![point] / (double)bevel.Size));
                z = (float)(front ? FrontZ + behind : BackZ - behind);
            }
            else
            {
                // The outline's points take the Z the walls take, so the two meet at the same floats.
                bool inner = corners.PointsAreInner[point];
                z = front ? (inner ? FrontZ : _frontEdgeZ) : (inner ? BackZ : _backEdgeZ);
            }

            // In double: the size may be far beyond the depth.
            double x = vertex.NormalX * _depth;
            double y = vertex.NormalY * _depth;
            double towardFace = front ? -vertex.Run : vertex.Run;
            double length = Math.Sqrt(x * x + y * y + towardFace * towardFace);
            x /= length;
            y /= length;
            towardFace /= length;

            // The tangent runs along U on the chamfer: in the plane of X and Z, at a right angle to the normal.
            // It is never without length, as the normal always leans toward its face.
            float alongU = front || !mapping.MirrorsBack ? 1 : -1;
            double sign = towardFace < 0 ? -alongU : alongU;
            double tangentLength = Math.Sqrt(x * x + towardFace * towardFace);
            var tangent = new Vector4(
                (float)(sign * towardFace / tangentLength),
                0,
                (float)(-sign * x / tangentLength),
                front ? FaceMapping.FrontTangent.W : mapping.BackTangent.W
            );

            return new Vertex3D(
                new Vector3(position.X, position.Y, z),
                new Vector3((float)x, (float)y, (float)towardFace),
                front ? mapping.Front(position) : mapping.Back(position),
                tangent
            );
        }
    }

    // Writes the bevels of a rounded profile from the band as it is cut into steps. As for the chamfer, only what
    // the depth decides is worked out here.
    private readonly struct RoundBandBuilder(ExtrusionBandSteps steps, float bevelDepth, FaceMapping mapping)
    {
        private readonly double _depth = bevelDepth;
        private readonly float _frontEdgeZ = FrontEdgeZ(bevelDepth);
        private readonly float _backEdgeZ = BackEdgeZ(bevelDepth);

        public void Write(bool front, Vertex3D[] vertices, int firstVertex, uint[] indices, int firstIndex)
        {
            ExtrusionBandSteps.Vertex[] source = steps.Vertices;
            for (int i = 0; i < source.Length; i++)
                vertices[firstVertex + i] = Create(source[i], front);

            int[] corners = steps.Corners;
            uint first = (uint)firstVertex;
            for (int t = 0; t < corners.Length; t += 3)
            {
                // As on the flat faces: the band's triangles wind into the solid from the back, and the front
                // reverses them.
                indices[firstIndex + t] = first + (uint)corners[t];
                indices[firstIndex + t + 1] = first + (uint)corners[front ? t + 2 : t + 1];
                indices[firstIndex + t + 2] = first + (uint)corners[front ? t + 1 : t + 2];
            }
        }

        // The vertex on the ellipse whose radii are the bevel's size, which the vertex's run stands for, and its
        // depth.
        private Vertex3D Create(in ExtrusionBandSteps.Vertex vertex, bool front)
        {
            float z;
            if (vertex.TowardFace == 0)
            {
                // The outline's points take the Z the walls take, so the two meet at the same floats.
                z = front ? _frontEdgeZ : _backEdgeZ;
            }
            else if (vertex.Outward == 0)
            {
                z = front ? FrontZ : BackZ;
            }
            else
            {
                // From the face, in double: a point near the full height lies near the face.
                double behind = _depth * (1 - vertex.TowardFace);
                z = (float)(front ? FrontZ + behind : BackZ - behind);
            }

            // The normal of the ellipse: the chamfer's two parts, each by how far the curve has turned toward the
            // other. In double: the size may be far beyond the depth.
            double x = vertex.NormalX * _depth * vertex.Outward;
            double y = vertex.NormalY * _depth * vertex.Outward;
            double towardFace = (front ? -vertex.Run : vertex.Run) * vertex.TowardFace;
            double length = Math.Sqrt(x * x + y * y + towardFace * towardFace);
            if (length > 0)
            {
                x /= length;
                y /= length;
                towardFace /= length;
            }
            else
            {
                // A level part of the band at the outline's height has no direction on the canvas to face.
                (x, y, towardFace) = (0, 0, front ? -1 : 1);
            }

            // The tangent runs along U on the curve: in the plane of X and Z, at a right angle to the normal. On
            // the outline the normal lies on the canvas, and where it has no X there the curve runs along X itself.
            float alongU = front || !mapping.MirrorsBack ? 1 : -1;
            double sign = front ? -alongU : alongU;
            double tangentLength = Math.Sqrt(x * x + towardFace * towardFace);
            Vector4 tangent =
                tangentLength > 0
                    ? new Vector4(
                        (float)(sign * towardFace / tangentLength),
                        0,
                        (float)(-sign * x / tangentLength),
                        front ? FaceMapping.FrontTangent.W : mapping.BackTangent.W
                    )
                    : new Vector4(alongU, 0, 0, front ? FaceMapping.FrontTangent.W : mapping.BackTangent.W);

            return new Vertex3D(
                new Vector3(vertex.Position.X, vertex.Position.Y, z),
                new Vector3((float)x, (float)y, (float)towardFace),
                front ? mapping.Front(vertex.Position) : mapping.Back(vertex.Position),
                tangent
            );
        }
    }
}
