using System.Numerics;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// One row of a profile that <see cref="RevolvedMeshBuilder.AddRevolvedSurface"/> sweeps about the Y axis.
/// </summary>
/// <param name="Radius">The distance from the axis. A row at 0 is an apex or a pole.</param>
/// <param name="Y">The height of the row.</param>
/// <param name="NormalRadial">The part of the surface normal that points away from the axis.</param>
/// <param name="NormalY">The part of the surface normal along Y.</param>
/// <param name="V">The texture V of the row, which grows downward.</param>
internal readonly record struct ProfileRow(float Radius, float Y, float NormalRadial, float NormalY, float V);

/// <summary>
/// Builds the parts the procedural round meshes share, in the Y-up frame they are authored in.
/// </summary>
/// <remarks>
/// Every part follows the same rules. Seen from its front side a triangle runs clockwise, so
/// cross(v1 - v0, v2 - v0) points into the solid, as <see cref="HitTester3D"/> expects. U grows to the right and
/// V downward, as on <see cref="CubeMesh"/>'s faces, and the tangent points along +U with w = +1, so a texture
/// shows upright and unmirrored.
/// </remarks>
internal static class RevolvedMeshBuilder
{
    /// <summary>
    /// Samples the unit circle at <paramref name="count"/> equal steps of 2*pi/count, with one more entry at the
    /// end that repeats the first.
    /// </summary>
    /// <remarks>
    /// The repeated entry puts a seam's duplicated vertices, and a cap's rim, at exactly the positions of the
    /// vertices they meet, where angles computed in single precision would leave them a rounding apart.
    /// </remarks>
    public static (float Sin, float Cos)[] SampleCircle(int count)
    {
        var samples = new (float Sin, float Cos)[count + 1];
        for (int i = 0; i < count; i++)
        {
            double angle = 2 * Math.PI * i / count;
            samples[i] = ((float)Math.Sin(angle), (float)Math.Cos(angle));
        }

        samples[count] = samples[0];
        return samples;
    }

    /// <summary>
    /// Appends the surface that <paramref name="rows"/>, listed from the top down, sweep about the Y axis.
    /// </summary>
    /// <remarks>
    /// Column i lies at the angle a = 2*pi*i/segments, at (-r sin a, y, -r cos a) with U = i/segments: U = 0.5
    /// faces the default camera at +Z, U grows to the right seen from outside, and the seam, where U = 0 and
    /// U = 1 meet on duplicated vertices, lies at the back. A row at radius 0 gets one vertex per segment, at the
    /// middle of the segment, so the triangles that meet at an apex or a pole keep their area.
    /// </remarks>
    public static void AddRevolvedSurface(
        List<Vertex3D> vertices,
        List<uint> indices,
        ReadOnlySpan<ProfileRow> rows,
        int segments
    )
    {
        (float Sin, float Cos)[] columns = SampleCircle(segments);
        int previousStart = 0;
        bool previousIsPoint = false;
        for (int j = 0; j < rows.Length; j++)
        {
            ProfileRow row = rows[j];
            bool isPoint = row.Radius == 0;
            int start = vertices.Count;
            if (isPoint)
            {
                for (int i = 0; i < segments; i++)
                {
                    double angle = 2 * Math.PI * (i + 0.5) / segments;
                    vertices.Add(
                        RevolvedVertex(row, (float)Math.Sin(angle), (float)Math.Cos(angle), (i + 0.5f) / segments)
                    );
                }
            }
            else
            {
                for (int i = 0; i <= segments; i++)
                {
                    vertices.Add(RevolvedVertex(row, columns[i].Sin, columns[i].Cos, (float)i / segments));
                }
            }

            if (j == 0 || (previousIsPoint && isPoint))
            {
                // Nothing lies between two points.
            }
            else if (previousIsPoint)
            {
                // An apex above: one triangle per segment, down to the segment's two columns.
                for (int i = 0; i < segments; i++)
                {
                    AddTriangle(indices, previousStart + i, start + i + 1, start + i);
                }
            }
            else if (isPoint)
            {
                // A pole below: one triangle per segment, from the segment's two columns.
                for (int i = 0; i < segments; i++)
                {
                    AddTriangle(indices, previousStart + i, previousStart + i + 1, start + i);
                }
            }
            else
            {
                AddGridStrip(indices, previousStart, start, segments);
            }

            previousStart = start;
            previousIsPoint = isPoint;
        }
    }

    /// <summary>
    /// Appends a flat disk at height <paramref name="y"/> that faces up or down, on vertices of its own so the
    /// edge where it meets the side stays hard.
    /// </summary>
    /// <remarks>
    /// The texture lies flat across it as on <see cref="CubeMesh"/>'s top and bottom faces, and its rim sits on
    /// exactly the positions of the side's columns.
    /// </remarks>
    public static void AddDisk(
        List<Vertex3D> vertices,
        List<uint> indices,
        float radius,
        float y,
        bool facesUp,
        int segments
    )
    {
        (float Sin, float Cos)[] rim = SampleCircle(segments);
        var normal = new Vector3(0, facesUp ? 1 : -1, 0);
        var tangent = new Vector4(1, 0, 0, 1);
        // V grows toward +Z on a top face and toward -Z on a bottom one.
        float vDirection = facesUp ? 1 : -1;
        int center = vertices.Count;
        vertices.Add(new Vertex3D(new Vector3(0, y, 0), normal, new Vector2(0.5f, 0.5f), tangent));
        for (int i = 0; i < segments; i++)
        {
            (float sin, float cos) = rim[i];
            vertices.Add(
                new Vertex3D(
                    RimPosition(radius, y, sin, cos),
                    normal,
                    new Vector2(0.5f - (0.5f * sin), 0.5f - (0.5f * vDirection * cos)),
                    tangent
                )
            );
        }

        for (int i = 0; i < segments; i++)
        {
            int rimVertex = center + 1 + i;
            int nextRimVertex = center + 1 + ((i + 1) % segments);
            if (facesUp)
                AddTriangle(indices, center, nextRimVertex, rimVertex);
            else
                AddTriangle(indices, center, rimVertex, nextRimVertex);
        }
    }

    /// <summary>
    /// Appends the inside of the surface that starts at vertex <paramref name="firstVertex"/> and index
    /// <paramref name="firstIndex"/>, so an open end shows a wall behind it.
    /// </summary>
    /// <remarks>
    /// Materials cull back faces, so without it an open tube would show nothing of its inside. The copy turns its
    /// normal and tangent around and runs U backward, which keeps a texture unmirrored seen from inside, and winds
    /// each triangle the other way.
    /// </remarks>
    public static void AddInnerWalls(List<Vertex3D> vertices, List<uint> indices, int firstVertex, int firstIndex)
    {
        int vertexEnd = vertices.Count;
        int indexEnd = indices.Count;
        uint offset = (uint)(vertexEnd - firstVertex);
        for (int i = firstVertex; i < vertexEnd; i++)
        {
            Vertex3D outer = vertices[i];
            vertices.Add(
                new Vertex3D(
                    outer.Position,
                    -outer.Normal,
                    new Vector2(1 - outer.TexCoord.X, outer.TexCoord.Y),
                    new Vector4(-outer.Tangent.X, -outer.Tangent.Y, -outer.Tangent.Z, outer.Tangent.W)
                )
            );
        }

        for (int i = firstIndex; i < indexEnd; i += 3)
        {
            indices.Add(indices[i] + offset);
            indices.Add(indices[i + 2] + offset);
            indices.Add(indices[i + 1] + offset);
        }
    }

    /// <summary>
    /// Appends the triangles of a grid laid out row by row from <paramref name="firstVertex"/>, where each row
    /// holds <paramref name="columns"/> + 1 vertices with U growing along it and V grows from row to row.
    /// </summary>
    public static void AddGrid(List<uint> indices, int firstVertex, int rowCount, int columns)
    {
        for (int j = 0; j + 1 < rowCount; j++)
        {
            int upper = firstVertex + (j * (columns + 1));
            AddGridStrip(indices, upper, upper + columns + 1, columns);
        }
    }

    /// <summary>
    /// Hands the mesh out in Beutl's frame.
    /// </summary>
    public static void Finish(
        List<Vertex3D> vertexList,
        List<uint> indexList,
        out Vertex3D[] vertices,
        out uint[] indices
    )
    {
        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
        CoordinateSystem3D.ConvertFromYUp(vertices);
    }

    private static Vertex3D RevolvedVertex(in ProfileRow row, float sin, float cos, float u)
    {
        return new Vertex3D(
            RimPosition(row.Radius, row.Y, sin, cos),
            new Vector3(-row.NormalRadial * sin, row.NormalY, -row.NormalRadial * cos),
            new Vector2(u, row.V),
            new Vector4(-cos, 0, sin, 1)
        );
    }

    private static Vector3 RimPosition(float radius, float y, float sin, float cos) =>
        new(-radius * sin, y, -radius * cos);

    // Two triangles per cell between an upper and a lower row, clockwise seen from the front when U grows to the
    // right and V downward.
    private static void AddGridStrip(List<uint> indices, int upper, int lower, int columns)
    {
        for (int i = 0; i < columns; i++)
        {
            AddTriangle(indices, upper + i, upper + i + 1, lower + i + 1);
            AddTriangle(indices, upper + i, lower + i + 1, lower + i);
        }
    }

    private static void AddTriangle(List<uint> indices, int a, int b, int c)
    {
        indices.Add((uint)a);
        indices.Add((uint)b);
        indices.Add((uint)c);
    }
}
