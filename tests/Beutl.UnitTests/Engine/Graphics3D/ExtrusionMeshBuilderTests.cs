using System.Numerics;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;
using static Beutl.UnitTests.Engine.Graphics3D.ExtrusionTestShapes;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public class ExtrusionMeshBuilderTests
{
    [TestCaseSource(typeof(ExtrusionTestShapes), nameof(All))]
    public void Solid_IsClosed_HasTheVolumeOfItsArea_AndWindsInward(Shape shape)
    {
        ExtrusionOutline outline = CreateOutline(shape);

        AssertSolid(outline, shape.Area, pinched: shape.Pinched);
    }

    [Test]
    public void TextSolid_IsClosed_HasTheVolumeOfItsArea_AndWindsInward()
    {
        _ = TypefaceProvider.Typeface();
        using var text = new FormattedText(TestFonts.Manager)
        {
            Text = "B8 日本",
            Font = new FontFamily("Noto Sans JP"),
            Size = 72,
        };
        ExtrusionOutline outline = ExtrusionOutline.Create(text.GetFillPath())!;

        // No glyph of the text touches itself or another.
        AssertSolid(outline, ExtrusionOutlineTests.TriangleArea(outline), pinched: false);
    }

    [Test]
    public void CubeMesh_WindsInward()
    {
        CubeMesh.GenerateCube(2, 3, 4, out Vertex3D[] vertices, out uint[] indices);

        AssertWindsInward(new ExtrusionMeshPart(vertices, indices));
    }

    [Test]
    public void Faces_LieAtTheirDepth_FaceTheViewerAndAwayFromIt_AndMapTheBounds()
    {
        ExtrusionOutline outline = CreateOutline(Get("ConcaveL"));
        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(outline);
        int count = outline.Points.Length;

        Assert.That(faces.Vertices, Has.Length.EqualTo(count * 2));
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < count; i++)
            {
                Vector2 point = outline.Points[i];
                Vertex3D front = faces.Vertices[i];
                Vertex3D back = faces.Vertices[count + i];
                Assert.That(front.Position, Is.EqualTo(new Vector3(point, -0.5f)));
                Assert.That(back.Position, Is.EqualTo(new Vector3(point, 0.5f)));
                Assert.That(front.Normal, Is.EqualTo(-Vector3.UnitZ));
                Assert.That(back.Normal, Is.EqualTo(Vector3.UnitZ));
                // The L spans (0, 0) to (10, 10).
                Assert.That(front.TexCoord, Is.EqualTo(new Vector2(point.X / 10, point.Y / 10)));
                Assert.That(back.TexCoord, Is.EqualTo(new Vector2((10 - point.X) / 10, point.Y / 10)));
                Assert.That(front.Tangent, Is.EqualTo(new Vector4(1, 0, 0, 1)));
                Assert.That(back.Tangent, Is.EqualTo(new Vector4(-1, 0, 0, 1)));
            }
        }
    }

    // Faces that show what is painted on the outline map both sides over the rectangle the paint's texture covers,
    // so a point of either face shows what is painted at that point.
    [Test]
    public void FacesForThePaint_MapBothFacesOverThePaintsBounds()
    {
        ExtrusionOutline outline = CreateOutline(Get("ConcaveL"));
        ExtrusionMeshPart forAMaterial = ExtrusionMeshBuilder.BuildFaces(outline);
        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(outline, new Rect(-2, -1, 16, 12));
        int count = outline.Points.Length;

        Assert.That(faces.Vertices, Has.Length.EqualTo(count * 2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(faces.Indices, Is.EqualTo(forAMaterial.Indices));
            for (int i = 0; i < count; i++)
            {
                Vector2 point = outline.Points[i];
                Vertex3D front = faces.Vertices[i];
                Vertex3D back = faces.Vertices[count + i];
                var texCoord = new Vector2((point.X + 2) / 16, (point.Y + 1) / 12);
                Assert.That(front.Position, Is.EqualTo(forAMaterial.Vertices[i].Position));
                Assert.That(back.Position, Is.EqualTo(forAMaterial.Vertices[count + i].Position));
                Assert.That(front.Normal, Is.EqualTo(-Vector3.UnitZ));
                Assert.That(back.Normal, Is.EqualTo(Vector3.UnitZ));
                Assert.That(front.TexCoord, Is.EqualTo(texCoord));
                Assert.That(back.TexCoord, Is.EqualTo(texCoord));
                Assert.That(front.Tangent, Is.EqualTo(new Vector4(1, 0, 0, 1)));
                // U runs toward +X on the back face too, so w turns the bitangent toward decreasing V.
                Assert.That(back.Tangent, Is.EqualTo(new Vector4(1, 0, 0, -1)));
            }
        }
    }

    [Test]
    public void Walls_SpanTheDepth_AndRunUAroundEachRing()
    {
        ExtrusionOutline outline = CreateOutline(Get("SquareWithHole"));
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline);

        using (Assert.EnterMultipleScope())
        {
            foreach (Vertex3D vertex in walls.Vertices)
            {
                Assert.That(vertex.TexCoord.Y, Is.EqualTo(vertex.Position.Z < 0 ? 0 : 1));
                Assert.That(vertex.Position.Z, Is.EqualTo(-0.5f).Or.EqualTo(0.5f));
                Assert.That(vertex.Normal.Z, Is.Zero);
                Assert.That(vertex.Normal.Length(), Is.EqualTo(1).Within(1e-6));
            }

            // Both rings are squares, so U grows by 0.25 per side.
            foreach (Vertex3D vertex in walls.Vertices)
                Assert.That(vertex.TexCoord.X * 4, Is.EqualTo(MathF.Round(vertex.TexCoord.X * 4)).Within(1e-6));
            Assert.That(walls.Vertices.Count(v => v.TexCoord.X == 0), Is.EqualTo(4), "Each ring starts at U = 0 once");
            Assert.That(walls.Vertices.Count(v => v.TexCoord.X == 1), Is.EqualTo(4), "and ends at U = 1 once.");
        }
    }

    [TestCase("Cube")]
    [TestCase("Faces")]
    [TestCase("FacesForThePaint")]
    [TestCase("Walls")]
    [TestCase("CircleWalls")]
    public void TangentRunsAlongU_AndNormalCrossTangentPointsTowardDecreasingV(string name)
    {
        ExtrusionMeshPart part = CreateTangentFrameCase(name);
        int checkedTriangles = 0;
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < part.Indices.Length; i += 3)
            {
                Vertex3D v0 = part.Vertices[part.Indices[i]];
                Vertex3D v1 = part.Vertices[part.Indices[i + 1]];
                Vertex3D v2 = part.Vertices[part.Indices[i + 2]];
                // Solve dP = dP/du * du + dP/dv * dv over the triangle's two edges.
                Vector3 e1 = v1.Position - v0.Position, e2 = v2.Position - v0.Position;
                Vector2 d1 = v1.TexCoord - v0.TexCoord, d2 = v2.TexCoord - v0.TexCoord;
                float determinant = d1.X * d2.Y - d2.X * d1.Y;
                if (MathF.Abs(determinant) < 1e-9f)
                    continue;

                Vector3 alongU = (e1 * d2.Y - e2 * d1.Y) / determinant;
                Vector3 alongV = (e2 * d1.X - e1 * d2.X) / determinant;
                foreach (Vertex3D vertex in new[] { v0, v1, v2 })
                {
                    var tangent = new Vector3(vertex.Tangent.X, vertex.Tangent.Y, vertex.Tangent.Z);
                    Vector3 bitangent = Vector3.Cross(vertex.Normal, tangent) * vertex.Tangent.W;
                    Assert.That(Vector3.Dot(tangent, Vector3.Normalize(alongU)), Is.GreaterThan(0.9f), $"{name}: the tangent runs along U.");
                    Assert.That(Vector3.Dot(bitangent, Vector3.Normalize(alongV)), Is.LessThan(-0.9f), $"{name}: N x T points toward decreasing V.");
                }

                checkedTriangles++;
            }
        }

        Assert.That(checkedTriangles, Is.GreaterThan(0));
    }

    [Test]
    public void Square_SplitsTheWallNormalsAtEveryCorner()
    {
        ExtrusionOutline outline = CreateOutline(Get("Square"));
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline);

        Assert.That(walls.Vertices, Has.Length.EqualTo(16));
        foreach (Vector2 corner in outline.Points)
        {
            Vector3[] normals = walls.Vertices
                .Where(v => v.Position.X == corner.X && v.Position.Y == corner.Y)
                .Select(v => v.Normal)
                .Distinct()
                .ToArray();
            Vector2 outward = Vector2.Normalize(corner - new Vector2(5, 5));
            Assert.That(normals, Has.Length.EqualTo(2), $"Corner {corner}");
            Assert.That(normals.Select(n => MathF.Abs(n.X) + MathF.Abs(n.Y)), Has.All.EqualTo(1), "Each side keeps its own normal");
            Assert.That(normals.Select(n => n.X * outward.X + n.Y * outward.Y), Has.All.GreaterThan(0), "pointing out of the square.");
        }
    }

    // A regular polygon turns by 360 / sides degrees at each corner: 32.7 for 11 sides, 27.7 for 13.
    [TestCase(11, false)]
    [TestCase(13, true)]
    public void RegularPolygon_SmoothsWallNormalsOnlyAcrossTurnsUnderThirtyDegrees(int sides, bool smooth)
    {
        (float X, float Y)[] corners = Enumerable.Range(0, sides)
            .Select(i => ((float)(100 * Math.Cos(2 * Math.PI * i / sides)), (float)(100 * Math.Sin(2 * Math.PI * i / sides))))
            .ToArray();
        using SKPath path = Polygon(SKPathFillType.Winding, corners);

        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(ExtrusionOutline.Create(path)!);

        // Smooth corners share one front and back pair, plus the pair that closes U; sharp ones give each edge its own.
        Assert.That(walls.Vertices, Has.Length.EqualTo(smooth ? (sides + 1) * 2 : sides * 4));
    }

    [Test]
    public void Circle_SmoothsTheWallNormalsRadially()
    {
        var center = new Vector2(50, 60);
        using var builder = new SKPathBuilder();
        builder.AddCircle(center.X, center.Y, 40);
        using SKPath path = builder.Detach();
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline);

        // One front and back pair per point, plus the pair that closes U at 1 where the ring starts.
        Assert.That(walls.Vertices, Has.Length.EqualTo((outline.Points.Length + 1) * 2));
        foreach (Vertex3D vertex in walls.Vertices)
        {
            Vector2 radial = Vector2.Normalize(new Vector2(vertex.Position.X, vertex.Position.Y) - center);
            Assert.That(vertex.Normal.X * radial.X + vertex.Normal.Y * radial.Y, Is.GreaterThan(MathF.Cos(0.1f * MathF.PI / 180)));
        }

        AssertSolid(outline, ExtrusionOutlineTests.TriangleArea(outline), pinched: false);
    }

    [Test]
    public void Rays_HitTheFrontFaceFromTheFront_TheBackFaceFromBehind_AndNothingThroughAHole()
    {
        ExtrusionOutline outline = CreateOutline(Get("SquareWithHole"));
        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(outline);
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline);
        using var faceMesh = new ModelMesh.Resource { Vertices = [.. faces.Vertices], Indices = [.. faces.Indices] };
        using var wallMesh = new ModelMesh.Resource { Vertices = [.. walls.Vertices], Indices = [.. walls.Indices] };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Hit(faceMesh, new Vector3(5, 5, -10), Vector3.UnitZ), Is.EqualTo(9.5f).Within(1e-4));
            Assert.That(Hit(faceMesh, new Vector3(5, 5, 10), -Vector3.UnitZ), Is.EqualTo(9.5f).Within(1e-4));
            // From inside the solid, both faces show their backs.
            Assert.That(Hit(faceMesh, new Vector3(5, 5, 0), Vector3.UnitZ), Is.Null);
            Assert.That(Hit(faceMesh, new Vector3(5, 5, 0), -Vector3.UnitZ), Is.Null);
            Assert.That(Hit(faceMesh, new Vector3(15, 15, -10), Vector3.UnitZ), Is.Null);
            Assert.That(Hit(faceMesh, new Vector3(15, 15, 10), -Vector3.UnitZ), Is.Null);
            // The hole's wall faces into the hole, and the outer wall away from the solid.
            Assert.That(Hit(wallMesh, new Vector3(15, 15, 0), -Vector3.UnitX), Is.EqualTo(5).Within(1e-4));
            Assert.That(Hit(wallMesh, new Vector3(-10, 15, 0), Vector3.UnitX), Is.EqualTo(10).Within(1e-4));
            // From inside the solid the ray passes the back of the hole's near wall and meets its far wall.
            Assert.That(Hit(wallMesh, new Vector3(5, 15, 0), Vector3.UnitX), Is.EqualTo(15).Within(1e-4));
        }

        static float? Hit(Mesh.Resource mesh, Vector3 origin, Vector3 direction)
        {
            return HitTester3D.RayIntersectsMesh(new Ray3D(origin, direction), mesh, cullBackFaces: true, mirrored: false,
                cutout: null, out float distance) ? distance : null;
        }
    }

    private static ExtrusionMeshPart CreateTangentFrameCase(string name)
    {
        switch (name)
        {
            case "Cube":
                CubeMesh.GenerateCube(2, 3, 4, out Vertex3D[] vertices, out uint[] indices);
                return new ExtrusionMeshPart(vertices, indices);
            case "Faces":
                return ExtrusionMeshBuilder.BuildFaces(CreateOutline(Get("TwoHoles")));
            case "FacesForThePaint":
                return ExtrusionMeshBuilder.BuildFaces(CreateOutline(Get("TwoHoles")), new Rect(-3, -2, 40, 30));
            case "Walls":
                return ExtrusionMeshBuilder.BuildWalls(CreateOutline(Get("TwoHoles")));
            default:
                using (var builder = new SKPathBuilder())
                {
                    builder.AddCircle(0, 0, 40);
                    using SKPath circle = builder.Detach();
                    return ExtrusionMeshBuilder.BuildWalls(ExtrusionOutline.Create(circle)!);
                }
        }
    }

    // The faces and walls together close the solid: every edge, by position, is shared by triangles that run it
    // in opposite directions, and where the area does not touch itself, by exactly two. The volume is the area
    // times the unit depth, and every triangle winds into the solid.
    private static void AssertSolid(ExtrusionOutline outline, double area, bool pinched)
    {
        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(outline);
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline);
        var directed = new Dictionary<(Vector3 From, Vector3 To), int>();
        double volume = 0;
        foreach (ExtrusionMeshPart part in new[] { faces, walls })
        {
            for (int i = 0; i < part.Indices.Length; i += 3)
            {
                Vector3 a = part.Vertices[part.Indices[i]].Position;
                Vector3 b = part.Vertices[part.Indices[i + 1]].Position;
                Vector3 c = part.Vertices[part.Indices[i + 2]].Position;
                foreach ((Vector3 from, Vector3 to) in new[] { (a, b), (b, c), (c, a) })
                    directed[(from, to)] = directed.GetValueOrDefault((from, to)) + 1;

                // The winding points into the solid, so the divergence theorem gives the volume negated.
                volume -= Dot(a, Cross(b, c)) / 6;
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(faces.Indices, Is.Not.Empty);
            Assert.That(walls.Indices, Is.Not.Empty);
            Assert.That(directed.Where(edge => directed.GetValueOrDefault((edge.Key.To, edge.Key.From)) != edge.Value).Select(edge => edge.Key),
                Is.Empty, "Every edge is run as often in each direction.");
            if (!pinched)
            {
                Assert.That(directed.Where(edge => edge.Value != 1 || directed.GetValueOrDefault((edge.Key.To, edge.Key.From)) != 1).Select(edge => edge.Key),
                    Is.Empty, "Every edge belongs to exactly two triangles.");
            }

            Assert.That(volume, Is.EqualTo(area).Within(1e-6 * Math.Max(1, area)));
            AssertWindsInward(faces);
            AssertWindsInward(walls);
        }
    }

    // Every triangle's winding normal points against its vertex normals, into the solid. A triangle too thin to
    // have a direction in float, as a nearly straight corner gives, decides nothing and is skipped.
    private static void AssertWindsInward(ExtrusionMeshPart part)
    {
        for (int i = 0; i < part.Indices.Length; i += 3)
        {
            Vertex3D v0 = part.Vertices[part.Indices[i]];
            Vertex3D v1 = part.Vertices[part.Indices[i + 1]];
            Vertex3D v2 = part.Vertices[part.Indices[i + 2]];
            (double X, double Y, double Z) winding = Cross(Subtract(v1.Position, v0.Position), Subtract(v2.Position, v0.Position));
            if (Math.Sqrt(Dot(winding, winding)) < 1e-6)
                continue;

            foreach (Vertex3D vertex in new[] { v0, v1, v2 })
            {
                Assert.That(Dot(winding, (vertex.Normal.X, vertex.Normal.Y, vertex.Normal.Z)), Is.Negative,
                    $"Triangle {i / 3} winds into the solid.");
            }
        }
    }

    private static (double X, double Y, double Z) Subtract(Vector3 a, Vector3 b)
    {
        return ((double)a.X - b.X, (double)a.Y - b.Y, (double)a.Z - b.Z);
    }

    private static (double X, double Y, double Z) Cross(Vector3 a, Vector3 b)
    {
        return Cross((a.X, a.Y, a.Z), (b.X, b.Y, b.Z));
    }

    private static (double X, double Y, double Z) Cross((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    {
        return (a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    }

    private static double Dot(Vector3 a, (double X, double Y, double Z) b)
    {
        return a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    }

    private static double Dot((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    {
        return a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    }
}
