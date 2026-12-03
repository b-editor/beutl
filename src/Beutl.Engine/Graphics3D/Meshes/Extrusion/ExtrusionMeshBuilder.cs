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
        Vector2[] points = outline.Points;
        int[] triangles = outline.Triangles;
        Rect bounds = paintBounds ?? outline.Bounds;
        bool mirrorsBack = paintBounds is null;
        var front = new Vector4(1, 0, 0, 1);
        // The tangent runs along U. A shader takes the bitangent as N x T times the tangent's w, which must point
        // toward decreasing V. On the back face that is so where U runs toward -X; where it runs toward +X, N x T
        // points the other way and w = -1 turns it back.
        var back = mirrorsBack ? new Vector4(-1, 0, 0, 1) : new Vector4(1, 0, 0, -1);
        var vertices = new Vertex3D[points.Length * 2];
        for (int i = 0; i < points.Length; i++)
        {
            Vector2 point = points[i];
            float u = (point.X - bounds.Left) / bounds.Width;
            float v = (point.Y - bounds.Top) / bounds.Height;
            vertices[i] = new Vertex3D(
                new Vector3(point.X, point.Y, FrontZ),
                -Vector3.UnitZ,
                new Vector2(u, v),
                front);
            vertices[points.Length + i] = new Vertex3D(
                new Vector3(point.X, point.Y, BackZ),
                Vector3.UnitZ,
                new Vector2(mirrorsBack ? (bounds.Right - point.X) / bounds.Width : u, v),
                back);
        }

        // The outline's triangles run counter-clockwise on the canvas, so their winding points toward -Z: into the
        // solid from the back face. The front face reverses them.
        uint offset = (uint)points.Length;
        var indices = new uint[triangles.Length * 2];
        for (int t = 0; t < triangles.Length; t += 3)
        {
            uint a = (uint)triangles[t];
            uint b = (uint)triangles[t + 1];
            uint c = (uint)triangles[t + 2];
            indices[t] = a;
            indices[t + 1] = c;
            indices[t + 2] = b;
            indices[triangles.Length + t] = a + offset;
            indices[triangles.Length + t + 1] = b + offset;
            indices[triangles.Length + t + 2] = c + offset;
        }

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
        ArgumentNullException.ThrowIfNull(outline);
        int capacity = 0;
        foreach (ExtrusionRing ring in outline.Rings)
            capacity += ring.Count;

        var vertices = new List<Vertex3D>(capacity * 4);
        var indices = new List<uint>(capacity * 6);
        foreach (ExtrusionRing ring in outline.Rings)
            AppendRing(outline.Points.AsSpan(ring.Start, ring.Count), vertices, indices);

        return new ExtrusionMeshPart([.. vertices], [.. indices]);
    }

    private static void AppendRing(ReadOnlySpan<Vector2> points, List<Vertex3D> vertices, List<uint> indices)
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
                AppendPair(vertices, points[i], start, distances[i] / perimeter);
            }

            int next = (i + 1) % count;
            Vector2D end = IsSmooth(direction, directions[next]) ? Average(direction, directions[next]) : direction;
            uint endFront = (uint)vertices.Count;
            // The last edge ends at U = 1 on its own pair, where the first edge started at U = 0.
            AppendPair(vertices, points[next], end, i == count - 1 ? 1 : distances[i + 1] / perimeter);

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
    private static void AppendPair(List<Vertex3D> vertices, Vector2 point, Vector2D direction, double u)
    {
        var normal = new Vector3((float)-direction.Y, (float)direction.X, 0);
        var tangent = new Vector4((float)direction.X, (float)direction.Y, 0, 1);
        vertices.Add(new Vertex3D(new Vector3(point.X, point.Y, FrontZ), normal, new Vector2((float)u, 0), tangent));
        vertices.Add(new Vertex3D(new Vector3(point.X, point.Y, BackZ), normal, new Vector2((float)u, 1), tangent));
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

    private readonly record struct Vector2D(double X, double Y);
}
