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

    // Walls that show the paint read it where the ring point lies, a little inside the area, and at the same place at
    // both ends of the depth. That is toward the middle of the square at an outer corner and away from the middle of
    // the hole at a hole's. Nothing else about the walls changes.
    [TestCase(0f)]
    [TestCase(0.2f)]
    public void WallsForThePaint_ReadItJustInsideTheArea_AtOnePlaceAlongTheDepth(float bevelDepth)
    {
        ExtrusionOutline outline = CreateOutline(Get("SquareWithHole"));
        ExtrusionMeshPart forAMaterial = ExtrusionMeshBuilder.BuildWalls(outline, bevelDepth);
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline, bevelDepth, new Rect(-2, -1, 64, 32));
        float step = 0.1f / MathF.Sqrt(2);

        Assert.That(walls.Vertices, Has.Length.EqualTo(forAMaterial.Vertices.Length));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(walls.Indices, Is.EqualTo(forAMaterial.Indices));
            for (int i = 0; i < walls.Vertices.Length; i++)
            {
                Vertex3D vertex = walls.Vertices[i];
                Assert.That(
                    vertex with
                    {
                        TexCoord = forAMaterial.Vertices[i].TexCoord,
                    },
                    Is.EqualTo(forAMaterial.Vertices[i])
                );

                // The square spans 0 to 30 and its hole 10 to 20.
                float x = vertex.Position.X + (vertex.Position.X is 0 or 20 ? step : -step);
                float y = vertex.Position.Y + (vertex.Position.Y is 0 or 20 ? step : -step);
                Assert.That(vertex.TexCoord.X, Is.EqualTo((x + 2) / 64).Within(1e-5), $"{vertex.Position}: U");
                Assert.That(vertex.TexCoord.Y, Is.EqualTo((y + 1) / 32).Within(1e-5), $"{vertex.Position}: V");
            }
        }
    }

    [TestCase("Cube")]
    [TestCase("Faces")]
    [TestCase("FacesForThePaint")]
    [TestCase("Walls")]
    [TestCase("CircleWalls")]
    [TestCase("BevelledFaces")]
    [TestCase("BevelledFacesForThePaint")]
    [TestCase("BevelledCircleFaces")]
    [TestCase("BevelledCircleFacesForThePaint")]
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
                Vector3 e1 = v1.Position - v0.Position,
                    e2 = v2.Position - v0.Position;
                Vector2 d1 = v1.TexCoord - v0.TexCoord,
                    d2 = v2.TexCoord - v0.TexCoord;
                float determinant = d1.X * d2.Y - d2.X * d1.Y;
                if (MathF.Abs(determinant) < 1e-9f)
                    continue;

                Vector3 alongU = (e1 * d2.Y - e2 * d1.Y) / determinant;
                Vector3 alongV = (e2 * d1.X - e1 * d2.X) / determinant;
                foreach (Vertex3D vertex in new[] { v0, v1, v2 })
                {
                    var tangent = new Vector3(vertex.Tangent.X, vertex.Tangent.Y, vertex.Tangent.Z);
                    Vector3 bitangent = Vector3.Cross(vertex.Normal, tangent) * vertex.Tangent.W;
                    Assert.That(
                        Vector3.Dot(tangent, Vector3.Normalize(alongU)),
                        Is.GreaterThan(0.9f),
                        $"{name}: the tangent runs along U."
                    );
                    Assert.That(
                        Vector3.Dot(bitangent, Vector3.Normalize(alongV)),
                        Is.LessThan(-0.9f),
                        $"{name}: N x T points toward decreasing V."
                    );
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
            Vector3[] normals = walls
                .Vertices.Where(v => v.Position.X == corner.X && v.Position.Y == corner.Y)
                .Select(v => v.Normal)
                .Distinct()
                .ToArray();
            Vector2 outward = Vector2.Normalize(corner - new Vector2(5, 5));
            Assert.That(normals, Has.Length.EqualTo(2), $"Corner {corner}");
            Assert.That(
                normals.Select(n => MathF.Abs(n.X) + MathF.Abs(n.Y)),
                Has.All.EqualTo(1),
                "Each side keeps its own normal"
            );
            Assert.That(
                normals.Select(n => n.X * outward.X + n.Y * outward.Y),
                Has.All.GreaterThan(0),
                "pointing out of the square."
            );
        }
    }

    // A regular polygon turns by 360 / sides degrees at each corner: 32.7 for 11 sides, 27.7 for 13.
    [TestCase(11, false)]
    [TestCase(13, true)]
    public void RegularPolygon_SmoothsWallNormalsOnlyAcrossTurnsUnderThirtyDegrees(int sides, bool smooth)
    {
        (float X, float Y)[] corners = Enumerable
            .Range(0, sides)
            .Select(i =>
                ((float)(100 * Math.Cos(2 * Math.PI * i / sides)), (float)(100 * Math.Sin(2 * Math.PI * i / sides)))
            )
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
            Assert.That(
                vertex.Normal.X * radial.X + vertex.Normal.Y * radial.Y,
                Is.GreaterThan(MathF.Cos(0.1f * MathF.PI / 180))
            );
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
            return HitTester3D.RayIntersectsMesh(
                new Ray3D(origin, direction),
                mesh,
                cullBackFaces: true,
                mirrored: false,
                cutout: null,
                out float distance
            )
                ? distance
                : null;
        }
    }

    public sealed record BevelCase(string Name, Func<SKPath> Create, float Size, float Depth, bool SharesEdges)
    {
        public override string ToString() => Name;
    }

    // Each case with faces mapped for a material's texture and for the paint. SharesEdges marks a solid that
    // touches itself along an edge, which a pinched outline does. A part without a flat face does not, even at the
    // deepest bevel: its front and its back bevel rise to their own ridges and meet only along the outline.
    internal static IEnumerable<TestCaseData> BevelCases()
    {
        var cases = new List<BevelCase>
        {
            new("Rectangle", () => Polygon(SKPathFillType.Winding, Square(0, 0, 100, 60)), 5, 0.2f, false),
            new("Circle", () => Circle(50, 60, 40), 5, 0.2f, false),
            new("CircleWithoutAFlatFace", () => Circle(50, 60, 3), 5, 0.2f, false),
            new("BlockWithAnArmNarrowerThanTwiceTheSize", BlockWithThinArm, 5, 0.2f, false),
            new("HoleWhoseBevelMeetsTheEdges", SquareWithHoleNearItsEdge, 5, 0.2f, false),
            new(
                "SquareSmallerThanTwiceTheSize",
                () => Polygon(SKPathFillType.Winding, Square(0, 0, 10, 10)),
                6,
                0.2f,
                false
            ),
            new("BoldText", () => TextPath("B8 日本", FontWeight.Bold), 1.5f, 0.2f, false),
            new(
                "TextWithStrokesNarrowerThanTwiceTheSize",
                () => TextPath("B8 日本", FontWeight.Regular),
                3,
                0.2f,
                false
            ),
            new(
                "RectangleAtTheDeepestBevel",
                () => Polygon(SKPathFillType.Winding, Square(0, 0, 100, 60)),
                5,
                0.5f,
                false
            ),
            new("BlockWithAnArmAtTheDeepestBevel", BlockWithThinArm, 5, 0.5f, false),
            new(
                "SquareWithoutAFlatFaceAtTheDeepestBevel",
                () => Polygon(SKPathFillType.Winding, Square(0, 0, 10, 10)),
                6,
                0.5f,
                false
            ),
            new(
                "StripNarrowerThanTwiceTheSize",
                () => Polygon(SKPathFillType.Winding, Square(0, 0, 40, 4)),
                5,
                0.2f,
                false
            ),
            new("PlusWithArmsNarrowerThanTwiceTheSize", Plus, 3, 0.2f, false),
            new("RingNarrowerThanTwiceTheSize", () => Ring(50, 60, 10, 7), 5, 0.2f, false),
            new(
                "LatinTextWithStrokesNarrowerThanTwiceTheSize",
                () => TextPath("Beutl ag", FontWeight.Regular),
                4,
                0.2f,
                false
            ),
            new("PlusAtTheDeepestBevel", Plus, 3, 0.5f, false),
        };
        foreach (TestCaseData data in All)
        {
            var shape = (Shape)data.Arguments[0]!;
            cases.Add(new BevelCase($"{shape.Name}By0.5", shape.Create, 0.5f, 0.2f, shape.Pinched));
            cases.Add(new BevelCase($"{shape.Name}By1.4", shape.Create, 1.4f, 0.2f, shape.Pinched));
        }

        foreach (BevelCase bevelCase in cases)
        {
            yield return new TestCaseData(bevelCase, false).SetArgDisplayNames(bevelCase.Name, "ForAMaterial");
            yield return new TestCaseData(bevelCase, true).SetArgDisplayNames(bevelCase.Name, "ForThePaint");
        }
    }

    internal static SKPath TextPath(string text, FontWeight weight, float size = 72)
    {
        _ = TypefaceProvider.Typeface();
        using var formatted = new FormattedText(TestFonts.Manager)
        {
            Text = text,
            Font = new FontFamily("Noto Sans JP"),
            Size = size,
            Weight = weight,
        };
        return new SKPath(formatted.GetFillPath());
    }

    // A rectangle for the paint that is not the outline's bounds, so the two mappings differ in every vertex.
    internal static Rect? PaintBounds(ExtrusionOutline outline, bool forPaint)
    {
        Rect bounds = outline.Bounds;
        return forPaint ? new Rect(bounds.X - 3, bounds.Y - 2, bounds.Width + 7, bounds.Height + 5) : null;
    }

    [TestCaseSource(nameof(BevelCases))]
    public void BevelledSolid_IsClosed_KeepsTheSilhouette_AndWindsInward(BevelCase bevelCase, bool forPaint)
    {
        using SKPath path = bevelCase.Create();
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionBevel? bevel = ExtrusionBevel.Create(outline, bevelCase.Size);
        Assert.That(bevel, Is.Not.Null, "The bevel's outlines must be built, or the solid has no bevel to test.");
        Rect? paintBounds = PaintBounds(outline, forPaint);
        float frontEdge = ExtrusionMeshBuilder.FrontZ + bevelCase.Depth;
        float backEdge = ExtrusionMeshBuilder.BackZ - bevelCase.Depth;

        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(outline, bevel, bevelCase.Depth, paintBounds);
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline, bevelCase.Depth);

        using SKPath filled = ExtrusionOutlineTests.FlattenedPath(path);
        var outlinePoints = new HashSet<Vector2>(outline.Points);
        var innerPoints = new HashSet<Vector2>(bevel!.Inner?.Points ?? []);
        // The points where bevels meet below their size: inside the band, on neither outline, each as far behind
        // its face as its height still lacks of the size.
        var meetingPoints = new Dictionary<Vector2, float>();
        for (int i = bevel.BandCorners.RingPoints; i < bevel.Band.Points.Length; i++)
            meetingPoints[bevel.Band.Points[i]] = (float)(
                (double)bevelCase.Depth * (1 - (bevel.BandHeights![i] / (double)bevelCase.Size))
            );

        Rect mapped = paintBounds ?? outline.Bounds;
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        using (Assert.EnterMultipleScope())
        {
            MeasureClosedSolid(faces, walls, everyEdgeTwice: !bevelCase.SharesEdges);
            AssertWindsInward(faces);
            AssertWindsInward(walls);
            Assert.That(
                walls.Indices,
                bevelCase.Depth < 0.5f ? Is.Not.Empty : Is.Empty,
                "The walls span what the bevels leave."
            );

            foreach (Vertex3D vertex in faces.Vertices)
            {
                var point = new Vector2(vertex.Position.X, vertex.Position.Y);
                min = Vector2.Min(min, point);
                max = Vector2.Max(max, point);
                bool front = vertex.Normal.Z < 0;
                // A point of the outline lies the bevel's depth behind its face, and a point of the flat face on it.
                if (outlinePoints.Contains(point))
                    Assert.That(
                        vertex.Position.Z,
                        Is.EqualTo(front ? frontEdge : backEdge),
                        $"{point}: a point of the outline"
                    );
                else if (innerPoints.Contains(point))
                    Assert.That(
                        vertex.Position.Z,
                        Is.EqualTo(front ? ExtrusionMeshBuilder.FrontZ : ExtrusionMeshBuilder.BackZ),
                        $"{point}: a point of the flat face"
                    );
                else if (meetingPoints.TryGetValue(point, out float behind))
                {
                    Assert.That(
                        vertex.Position.Z,
                        Is.EqualTo(front ? ExtrusionMeshBuilder.FrontZ + behind : ExtrusionMeshBuilder.BackZ - behind)
                            .Within(1e-6f),
                        $"{point}: a point where bevels meet"
                    );
                    Assert.That(
                        behind,
                        Is.InRange(0, bevelCase.Depth),
                        $"{point}: between the outline's depth and the face"
                    );
                }
                else
                    Assert.Fail($"{point} is a point of neither outline, nor one where bevels meet.");

                Assert.That(vertex.Normal.Length(), Is.EqualTo(1).Within(1e-5), $"{point}: the normal's length");
                Assert.That(vertex.Normal.Z, Is.Not.Zero, $"{point}: the normal leans toward its face");
                float u = (point.X - mapped.Left) / mapped.Width;
                float mirrored = (mapped.Right - point.X) / mapped.Width;
                Assert.That(
                    vertex.TexCoord,
                    Is.EqualTo(new Vector2(front || forPaint ? u : mirrored, (point.Y - mapped.Top) / mapped.Height)),
                    $"{point}: the texture coordinates of the faces"
                );
                Assert.That(
                    vertex.Tangent.W,
                    Is.EqualTo(!front && forPaint ? -1 : 1),
                    $"{point}: the tangent's handedness"
                );
            }

            foreach (Vector2 point in innerPoints)
                Assert.That(
                    filled.Contains(point.X, point.Y),
                    Is.True,
                    $"{point} of the flat face lies inside the outline."
                );
            foreach (Vector2 point in meetingPoints.Keys)
                Assert.That(
                    filled.Contains(point.X, point.Y),
                    Is.True,
                    $"{point} where bevels meet lies inside the outline."
                );

            Assert.That(
                min,
                Is.EqualTo(new Vector2(outline.Bounds.Left, outline.Bounds.Top)),
                "The faces reach the outline's bounds"
            );
            Assert.That(max, Is.EqualTo(new Vector2(outline.Bounds.Right, outline.Bounds.Bottom)), "and no farther.");

            foreach (Vertex3D vertex in walls.Vertices)
            {
                Assert.That(vertex.Position.Z, Is.EqualTo(frontEdge).Or.EqualTo(backEdge));
                Assert.That(
                    vertex.TexCoord.Y,
                    Is.EqualTo(vertex.Position.Z == frontEdge ? 0 : 1),
                    "V runs from the walls' front edge to their back edge."
                );
            }
        }
    }

    // The flat face of a rectangle 100 x 60 bevelled by 5 is the rectangle 90 x 50 inside it. Each chamfer is a
    // plane, so every corner of its triangles has the plane's normal: along (n * depth, -size) on the front for
    // the side's normal n. The solid is a prism between the bevels and a prismatoid in each.
    [TestCase(false)]
    [TestCase(true)]
    public void BevelledRectangle_InsetsItsFlatFaceByTheSize_SetsItsOutlineBackByTheDepth_AndHasTheChamfersNormals(
        bool forPaint
    )
    {
        const float size = 5,
            depth = 0.2f;
        using SKPath path = Polygon(SKPathFillType.Winding, Square(0, 0, 100, 60));
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, size)!;

        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(
            outline,
            bevel,
            depth,
            PaintBounds(outline, forPaint)
        );
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline, depth);

        Vector2[] corners = [new(0, 0), new(100, 0), new(100, 60), new(0, 60)];
        Vector2[] inset = [new(5, 5), new(95, 5), new(95, 55), new(5, 55)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                FlatVertices(faces, front: true).Select(v => v.Position).Distinct(),
                Is.EquivalentTo(inset.Select(p => new Vector3(p, -0.5f))),
                "The flat front face"
            );
            Assert.That(
                FlatVertices(faces, front: false).Select(v => v.Position).Distinct(),
                Is.EquivalentTo(inset.Select(p => new Vector3(p, 0.5f))),
                "The flat back face"
            );
            Assert.That(
                BevelVertices(faces).Select(v => v.Position).Distinct(),
                Is.EquivalentTo(
                    inset
                        .Select(p => new Vector3(p, -0.5f))
                        .Concat(corners.Select(p => new Vector3(p, -0.3f)))
                        .Concat(corners.Select(p => new Vector3(p, 0.3f)))
                        .Concat(inset.Select(p => new Vector3(p, 0.5f)))
                ),
                "The bevels"
            );

            int chamfers = 0;
            foreach ((Vertex3D a, Vertex3D b, Vertex3D c) in Triangles(faces))
            {
                if (IsFlat(a) || IsFlat(b) || IsFlat(c))
                    continue;

                // The side of the rectangle the triangle lies along is the one nearest its middle.
                Vector3 middle = (a.Position + b.Position + c.Position) / 3;
                (float distance, Vector2 normal)[] sides =
                [
                    (middle.X, new(-1, 0)),
                    (100 - middle.X, new(1, 0)),
                    (middle.Y, new(0, -1)),
                    (60 - middle.Y, new(0, 1)),
                ];
                Vector2 outward = sides.MinBy(side => side.distance).normal;
                Vector3 expected = Vector3.Normalize(new Vector3(outward * depth, middle.Z < 0 ? -size : size));
                foreach (Vertex3D vertex in new[] { a, b, c })
                {
                    Assert.That(
                        Vector3.Distance(vertex.Normal, expected),
                        Is.LessThan(1e-6f),
                        $"The normal at {vertex.Position} of the chamfer around {middle}"
                    );
                }

                chamfers++;
            }

            Assert.That(chamfers, Is.EqualTo(16), "Two triangles for each side's chamfer, front and back.");

            double volume = MeasureClosedSolid(faces, walls, everyEdgeTwice: true);
            // Areas 6000 at the outline, 5225 halfway down a bevel and 4500 at the flat face.
            double expectedVolume = ((1 - (2 * depth)) * 6000) + (2 * depth / 6 * (6000 + (4 * 5225) + 4500));
            Assert.That(volume, Is.EqualTo(expectedVolume).Within(1e-6 * expectedVolume));
        }
    }

    // The points of a flattened circle turn by a few degrees each, so the bevel's normals are shared and follow
    // the radius: along (radial * depth, -size) on the front.
    [TestCase(false)]
    [TestCase(true)]
    public void BevelledCircle_SmoothsTheBevelsNormalsAlongTheRadius(bool forPaint)
    {
        const float radius = 40,
            size = 5,
            depth = 0.25f;
        var center = new Vector2(50, 60);
        using SKPath path = Circle(center.X, center.Y, radius);
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, size)!;

        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(
            outline,
            bevel,
            depth,
            PaintBounds(outline, forPaint)
        );

        Vertex3D[] bevels = [.. BevelVertices(faces)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bevel.Inner, Is.Not.Null);
            Assert.That(
                bevels.Count(v => v.Normal.Z < 0),
                Is.EqualTo(bevel.Band.Points.Length),
                "One front vertex for each point"
            );
            Assert.That(
                bevels.Count(v => v.Normal.Z > 0),
                Is.EqualTo(bevel.Band.Points.Length),
                "and one back vertex."
            );
            foreach (Vertex3D vertex in bevels)
            {
                Vector2 radial = Vector2.Normalize(new Vector2(vertex.Position.X, vertex.Position.Y) - center);
                Vector3 expected = Vector3.Normalize(new Vector3(radial * depth, vertex.Normal.Z < 0 ? -size : size));
                Assert.That(
                    Vector3.Dot(vertex.Normal, expected),
                    Is.GreaterThan(MathF.Cos(2 * MathF.PI / 180)),
                    $"The normal at {vertex.Position}"
                );
            }
        }
    }

    // The circle of radius 3 has no flat face under a bevel of 5: its bevels meet at its middle, in a cone as high
    // as the circle's polygon is from there. The rim still has one vertex for each point with the normal along
    // the radius. The tip has one for each triangle around it, as their slopes turn too far to share one, and each
    // leans as steeply as a bevel does.
    [TestCase(false)]
    [TestCase(true)]
    public void BevelledCircleSmallerThanTheSize_IsACone_WithItsNormalsAlongTheRadius(bool forPaint)
    {
        const float radius = 3,
            size = 5,
            depth = 0.25f;
        var center = new Vector2(50, 60);
        using SKPath path = Circle(center.X, center.Y, radius);
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, size)!;

        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(
            outline,
            bevel,
            depth,
            PaintBounds(outline, forPaint)
        );

        Vertex3D[] front = [.. BevelVertices(faces).Where(v => v.Normal.Z < 0)];
        Vertex3D[] rim = [.. front.Where(v => v.Position.Z == ExtrusionMeshBuilder.FrontZ + depth)];
        Vertex3D[] tip = [.. front.Except(rim)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bevel.Inner, Is.Null);
            Assert.That(
                bevel.Band.Points,
                Has.Length.EqualTo(outline.Points.Length + 1),
                "One point where the bevels meet"
            );
            Assert.That(rim, Has.Length.EqualTo(outline.Points.Length), "One front vertex for each point of the rim");
            Assert.That(tip, Is.Not.Empty);
            foreach (Vertex3D vertex in rim)
            {
                Vector2 radial = Vector2.Normalize(new Vector2(vertex.Position.X, vertex.Position.Y) - center);
                Vector3 expected = Vector3.Normalize(new Vector3(radial * depth, -size));
                Assert.That(
                    Vector3.Dot(vertex.Normal, expected),
                    Is.GreaterThan(MathF.Cos(2 * MathF.PI / 180)),
                    $"The normal at {vertex.Position}"
                );
            }

            foreach (Vertex3D vertex in tip)
            {
                Assert.That(
                    Vector2.Distance(new Vector2(vertex.Position.X, vertex.Position.Y), center),
                    Is.LessThan(0.01f),
                    "The tip is at the middle"
                );
                // The polygon's sides lie within a tenth of a unit inside the circle.
                double height = size * (1 - ((vertex.Position.Z - ExtrusionMeshBuilder.FrontZ) / depth));
                Assert.That(height, Is.InRange(radius - 0.1, radius), "as high as the sides are from it.");
                var onCanvas = new Vector2(vertex.Normal.X, vertex.Normal.Y);
                Assert.That(
                    onCanvas.Length() / -vertex.Normal.Z,
                    Is.EqualTo(depth / size).Within(2).Percent,
                    $"The normal at the tip leans as a bevel's does: {vertex.Normal}"
                );
            }
        }
    }

    [Test]
    public void BevelledSquare_KeepsANormalForEachSideAtEveryCorner()
    {
        ExtrusionOutline outline = CreateOutline(Get("Square"));
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, 2)!;

        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(outline, bevel, 0.2f);

        Vertex3D[] bevels = [.. BevelVertices(faces)];
        // The corners of the outline and of the flat face, on the front and on the back.
        Assert.That(bevels.Select(v => v.Position).Distinct().Count(), Is.EqualTo(16));
        foreach (IGrouping<Vector3, Vertex3D> corner in bevels.GroupBy(v => v.Position))
        {
            Vector3[] normals = [.. corner.Select(v => v.Normal).Distinct()];
            var outward = new Vector2(MathF.Sign(corner.Key.X - 5), MathF.Sign(corner.Key.Y - 5));
            Assert.That(normals, Has.Length.EqualTo(2), $"Corner {corner.Key}");
            Assert.That(normals.Select(n => (n.X == 0) != (n.Y == 0)), Has.All.True, "Each side keeps its own normal");
            Assert.That(
                normals.Select(n => (n.X * outward.X) + (n.Y * outward.Y)),
                Has.All.GreaterThan(0),
                "pointing out of the square."
            );
        }
    }

    // A size or a depth of zero is no bevel, and the faces and the walls are then built as a solid without one has
    // them, element for element.
    [TestCase(false)]
    [TestCase(true)]
    public void WithoutABevel_TheFacesAndTheWallsAreThoseOfAPlainSolid(bool forPaint)
    {
        ExtrusionOutline outline = CreateOutline(Get("TwoHoles"));
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, 1.4f)!;
        Rect? paintBounds = PaintBounds(outline, forPaint);
        ExtrusionMeshPart plainFaces = ExtrusionMeshBuilder.BuildFaces(outline, paintBounds);
        ExtrusionMeshPart plainWalls = ExtrusionMeshBuilder.BuildWalls(outline);

        using (Assert.EnterMultipleScope())
        {
            foreach (
                (ExtrusionBevel? outlines, float depth) in new[]
                {
                    (null, 0.2f),
                    (bevel, 0f),
                    (bevel, -0.2f),
                    (bevel, float.NaN),
                }
            )
            {
                ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(outline, outlines, depth, paintBounds);
                Assert.That(faces.Vertices, Is.EqualTo(plainFaces.Vertices), $"The faces' vertices at depth {depth}");
                Assert.That(faces.Indices, Is.EqualTo(plainFaces.Indices), $"The faces' indices at depth {depth}");
            }

            foreach (float depth in new[] { 0f, -0.2f, float.NaN })
            {
                ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline, depth);
                Assert.That(walls.Vertices, Is.EqualTo(plainWalls.Vertices), $"The walls' vertices at depth {depth}");
                Assert.That(walls.Indices, Is.EqualTo(plainWalls.Indices), $"The walls' indices at depth {depth}");
            }

            Assert.That(
                ExtrusionMeshBuilder.BuildFaces(outline, bevel, 0.2f, paintBounds).Vertices,
                Is.Not.EqualTo(plainFaces.Vertices),
                "A bevel must change the faces."
            );
        }
    }

    // Each bevel is half the solid's depth at most, where the two meet along the outline and leave no wall.
    [Test]
    public void ABevelDeeperThanHalfTheSolid_IsHalfOfIt_AndLeavesNoWalls()
    {
        ExtrusionOutline outline = CreateOutline(Get("TwoHoles"));
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, 1.4f)!;
        ExtrusionMeshPart atHalf = ExtrusionMeshBuilder.BuildFaces(outline, bevel, 0.5f);

        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(outline, bevel, 3);
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(faces.Vertices, Is.EqualTo(atHalf.Vertices));
            Assert.That(faces.Indices, Is.EqualTo(atHalf.Indices));
            Assert.That(walls.Vertices, Is.Empty);
            Assert.That(walls.Indices, Is.Empty);
        }
    }

    private static bool IsFlat(Vertex3D vertex) => vertex.Normal == Vector3.UnitZ || vertex.Normal == -Vector3.UnitZ;

    private static IEnumerable<Vertex3D> FlatVertices(ExtrusionMeshPart faces, bool front)
    {
        return faces.Vertices.Where(v => v.Normal == (front ? -Vector3.UnitZ : Vector3.UnitZ));
    }

    // The vertices of the bevels: those of the faces whose normal leans away from Z.
    internal static IEnumerable<Vertex3D> BevelVertices(ExtrusionMeshPart faces)
    {
        return faces.Vertices.Where(v => !IsFlat(v));
    }

    internal static IEnumerable<(Vertex3D A, Vertex3D B, Vertex3D C)> Triangles(ExtrusionMeshPart part)
    {
        for (int i = 0; i < part.Indices.Length; i += 3)
            yield return (
                part.Vertices[part.Indices[i]],
                part.Vertices[part.Indices[i + 1]],
                part.Vertices[part.Indices[i + 2]]
            );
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
            case "BevelledFaces" or "BevelledFacesForThePaint":
            {
                ExtrusionOutline outline = CreateOutline(Get("TwoHoles"));
                return ExtrusionMeshBuilder.BuildFaces(
                    outline,
                    ExtrusionBevel.Create(outline, 1.4f),
                    0.1f,
                    name == "BevelledFaces" ? null : new Rect(-3, -2, 40, 30)
                );
            }
            case "BevelledCircleFaces" or "BevelledCircleFacesForThePaint":
            {
                // A solid 40 deep whose bevel is 4 deep and 5 wide.
                using SKPath circle = Circle(0, 0, 40);
                ExtrusionOutline outline = ExtrusionOutline.Create(circle)!;
                return ExtrusionMeshBuilder.BuildFaces(
                    outline,
                    ExtrusionBevel.Create(outline, 5),
                    0.1f,
                    name == "BevelledCircleFaces" ? null : new Rect(-43, -42, 90, 88)
                );
            }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(walls.Indices, Is.Not.Empty);
            double volume = MeasureClosedSolid(faces, walls, everyEdgeTwice: !pinched);
            Assert.That(volume, Is.EqualTo(area).Within(1e-6 * Math.Max(1, area)));
            AssertWindsInward(faces);
            AssertWindsInward(walls);
        }
    }

    // Asserts that the faces and the walls together close a solid, as AssertSolid describes, and returns its
    // volume.
    internal static double MeasureClosedSolid(ExtrusionMeshPart faces, ExtrusionMeshPart walls, bool everyEdgeTwice)
    {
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

        Assert.That(faces.Indices, Is.Not.Empty);
        Assert.That(
            directed
                .Where(edge => directed.GetValueOrDefault((edge.Key.To, edge.Key.From)) != edge.Value)
                .Select(edge => edge.Key),
            Is.Empty,
            "Every edge is run as often in each direction."
        );
        if (everyEdgeTwice)
        {
            Assert.That(
                directed
                    .Where(edge => edge.Value != 1 || directed.GetValueOrDefault((edge.Key.To, edge.Key.From)) != 1)
                    .Select(edge => edge.Key),
                Is.Empty,
                "Every edge belongs to exactly two triangles."
            );
        }

        return volume;
    }

    // Every triangle's winding normal points against its vertex normals, into the solid. A triangle too thin to
    // have a direction in float, as a nearly straight corner gives, decides nothing and is skipped.
    internal static void AssertWindsInward(ExtrusionMeshPart part)
    {
        for (int i = 0; i < part.Indices.Length; i += 3)
        {
            Vertex3D v0 = part.Vertices[part.Indices[i]];
            Vertex3D v1 = part.Vertices[part.Indices[i + 1]];
            Vertex3D v2 = part.Vertices[part.Indices[i + 2]];
            (double X, double Y, double Z) winding = Cross(
                Subtract(v1.Position, v0.Position),
                Subtract(v2.Position, v0.Position)
            );
            if (Math.Sqrt(Dot(winding, winding)) < 1e-6)
                continue;

            foreach (Vertex3D vertex in new[] { v0, v1, v2 })
            {
                Assert.That(
                    Dot(winding, (vertex.Normal.X, vertex.Normal.Y, vertex.Normal.Z)),
                    Is.Negative,
                    $"Triangle {i / 3} winds into the solid."
                );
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

    private static (double X, double Y, double Z) Cross(
        (double X, double Y, double Z) a,
        (double X, double Y, double Z) b
    )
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
