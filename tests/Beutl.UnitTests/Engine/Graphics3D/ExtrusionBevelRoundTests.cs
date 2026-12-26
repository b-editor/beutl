using System.Numerics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using SkiaSharp;
using static Beutl.UnitTests.Engine.Graphics3D.ExtrusionTestShapes;
using Rect = Beutl.Graphics.Rect;

namespace Beutl.UnitTests.Engine.Graphics3D;

/// <summary>
/// The rounded bevel: a quarter of an ellipse across the bevel's width, with the normals of the curve.
/// </summary>
/// <remarks>
/// With u = 1 - height / size and v = 1 - (the distance behind the face) / depth, a point of the bevel lies on the
/// curve when u * u + v * v = 1. On the chamfer, u + v = 1.
/// </remarks>
[TestFixture]
public class ExtrusionBevelRoundTests
{
    private const float Depth = 0.2f;

    // What a height within 0.2% of the size, which is how near the roof counts lengths as equal, does to u * u.
    private const double CurveTolerance = 5e-3;

    // Between two steps the bevel is a chord of the curve, which is nearest its center at the chord's middle.
    private static readonly double s_chord = Math.Cos(Math.PI / (4 * ExtrusionBandSteps.Count));

    // The height comes from the shape alone, see ExtrusionBevelRoofTests.IdealHeight. The rays find the surface
    // between the vertices, so a step that is missing shows.
    [TestCaseSource(typeof(ExtrusionBevelRoofTests), nameof(ExtrusionBevelRoofTests.AxisAlignedCases))]
    public void OnAnAxisAlignedShape_TheBevelFollowsTheEllipse_OnBothFaces(Func<SKPath> create, float size)
    {
        using SKPath path = create();
        (ExtrusionOutline outline, _, ExtrusionMeshPart faces, ExtrusionMeshPart walls) = Build(path, size);
        using var mesh = new ModelMesh.Resource { Vertices = [.. faces.Vertices], Indices = [.. faces.Indices] };
        Rect bounds = outline.Bounds;

        using (Assert.EnterMultipleScope())
        {
            ExtrusionMeshBuilderTests.MeasureClosedSolid(faces, walls, everyEdgeTwice: true);
            ExtrusionMeshBuilderTests.AssertWindsInward(faces);

            int between = 0;
            foreach (Vertex3D vertex in faces.Vertices)
            {
                double u =
                    1
                    - (ExtrusionBevelRoofTests.IdealHeight(outline, vertex.Position.X, vertex.Position.Y, size) / size);
                double v = Rise(vertex.Position.Z);
                Assert.That(
                    (u * u) + (v * v),
                    Is.EqualTo(1).Within(CurveTolerance),
                    $"The vertex at {vertex.Position}"
                );
                if (v is > 0.1 and < 0.9)
                    between++;
            }

            Assert.That(between, Is.Positive, "The bevel has vertices between the outline and the face.");
            Assert.That(
                faces
                    .Vertices.Where(v => v.Position.Z > 0)
                    .Select(v => v.Position with { Z = -v.Position.Z })
                    .Distinct(),
                Is.EquivalentTo(faces.Vertices.Where(v => v.Position.Z < 0).Select(v => v.Position).Distinct()),
                "The back is the mirror of the front."
            );

            int sent = 0;
            float stepX = bounds.Width / 61,
                stepY = bounds.Height / 61;
            for (float y = bounds.Top + (stepY * 0.31f); y < bounds.Bottom; y += stepY)
            {
                for (float x = bounds.Left + (stepX * 0.43f); x < bounds.Right; x += stepX)
                {
                    if (!path.Contains(x, y))
                        continue;

                    float? z = ExtrusionBevelRoofTests.FrontZAt(mesh, x, y);
                    Assert.That(z, Is.Not.Null, $"A ray at ({x}, {y}) must hit the front.");
                    double u = 1 - (ExtrusionBevelRoofTests.IdealHeight(outline, x, y, size) / size);
                    double v = Rise(z ?? 0);
                    Assert.That(
                        Math.Sqrt((u * u) + (v * v)),
                        Is.InRange(s_chord - CurveTolerance, 1 + CurveTolerance),
                        $"A ray at ({x}, {y})"
                    );
                    sent++;
                }
            }

            Assert.That(sent, Is.GreaterThan(500), "The rays must cover the shape.");
        }
    }

    // On a rectangle each side has one direction, and the two at a corner keep theirs along the line that halves it.
    [Test]
    public void OnARectangle_TheNormalsTurnWithTheEllipse_FromTheWallToTheFace()
    {
        const float size = 5;
        using SKPath path = Polygon(SKPathFillType.Winding, Square(0, 0, 100, 60));
        (_, _, ExtrusionMeshPart faces, _) = Build(path, size);

        var rises = new HashSet<double>();
        using (Assert.EnterMultipleScope())
        {
            foreach ((Vertex3D a, Vertex3D b, Vertex3D c) in ExtrusionMeshBuilderTests.Triangles(faces))
            {
                Vector3 middle = (a.Position + b.Position + c.Position) / 3;
                (float Distance, Vector2 Normal, Func<Vector3, float> Of)[] sides =
                [
                    (middle.X, new(-1, 0), p => p.X),
                    (100 - middle.X, new(1, 0), p => 100 - p.X),
                    (middle.Y, new(0, -1), p => p.Y),
                    (60 - middle.Y, new(0, 1), p => 60 - p.Y),
                ];
                (_, Vector2 outward, Func<Vector3, float> distance) = sides.MinBy(side => side.Distance);
                foreach (Vertex3D vertex in new[] { a, b, c })
                {
                    double u = 1 - (Math.Min(distance(vertex.Position), size) / size);
                    double v = Math.Sqrt(1 - (u * u));
                    Vector3 expected = Vector3.Normalize(
                        new Vector3(outward * (float)(Depth * u), (float)(middle.Z < 0 ? -size * v : size * v))
                    );
                    Assert.That(
                        Vector3.Distance(vertex.Normal, expected),
                        Is.LessThan(1e-3f),
                        $"The normal at {vertex.Position}"
                    );
                    rises.Add(Math.Round(v, 3));
                }
            }

            Assert.That(rises, Has.Count.EqualTo(ExtrusionBandSteps.Count + 1), "The steps and both ends of the curve");
        }
    }

    // Around a circle the normals also turn with the outline, whose polygon lies within a tenth of a unit of it.
    [Test]
    public void OnACircle_TheNormalsTurnWithTheEllipse_AndWithTheOutline()
    {
        const float size = 10,
            radius = 40;
        using SKPath path = Circle(50, 60, radius);
        (_, _, ExtrusionMeshPart faces, _) = Build(path, size);

        using (Assert.EnterMultipleScope())
        {
            foreach (Vertex3D vertex in faces.Vertices)
            {
                var fromCenter = new Vector2(vertex.Position.X - 50, vertex.Position.Y - 60);
                if (Rise(vertex.Position.Z) >= 1)
                {
                    Assert.That(
                        vertex.Normal,
                        Is.EqualTo(new Vector3(0, 0, vertex.Position.Z < 0 ? -1 : 1)),
                        $"On the face at {vertex.Position}"
                    );
                    continue;
                }

                double v = Rise(vertex.Position.Z);
                double u = Math.Sqrt(1 - (v * v));
                Assert.That(
                    1 - ((radius - fromCenter.Length()) / size),
                    Is.EqualTo(u).Within(0.02),
                    $"How far inside the circle {vertex.Position} lies"
                );
                Vector3 expected = Vector3.Normalize(
                    new Vector3(
                        Vector2.Normalize(fromCenter) * (float)(Depth * u),
                        (float)(vertex.Position.Z < 0 ? -size * v : size * v)
                    )
                );
                Assert.That(
                    Vector3.Dot(vertex.Normal, expected),
                    Is.GreaterThan(0.995f),
                    $"The normal at {vertex.Position}"
                );
            }
        }
    }

    // Where a neck of this letter nearly closes, two points of the outline lie closer than the roof's tolerance, and
    // the bevel keeps a triangle with all its corners on the outline. It is level, so it faces the way the face does
    // and not, like the curve around it, the way the wall does.
    [Test]
    public void ALevelTriangleOnTheOutline_FacesTheWayTheFaceDoes()
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath("秋", FontWeight.Bold);
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, 3)!;
        ExtrusionMeshPart round = ExtrusionMeshBuilder.BuildFaces(
            outline,
            bevel,
            0.2f,
            profile: ExtrusionBevelProfile.Round
        );

        int level = 0;
        using (Assert.EnterMultipleScope())
        {
            ExtrusionMeshBuilderTests.AssertWindsInward(round);
            for (int i = 0; i < round.Indices.Length; i += 3)
            {
                Vertex3D[] corners = [.. round.Indices.Skip(i).Take(3).Select(index => round.Vertices[index])];
                if (
                    corners.Any(c => c.Position.Z != corners[0].Position.Z)
                    || Math.Abs(corners[0].Position.Z) == ExtrusionMeshBuilder.BackZ
                )
                    continue;

                level++;
                foreach (Vertex3D corner in corners)
                    Assert.That(
                        corner.Normal,
                        Is.EqualTo(new Vector3(0, 0, MathF.Sign(corner.Position.Z))),
                        $"The normal at {corner.Position}"
                    );
            }
        }

        Assert.That(level, Is.GreaterThan(0), "Without a level triangle the letter says nothing.");
    }

    // What holds for a chamfer holds for the curve: the solid is closed against the same walls, keeps its silhouette
    // and its flat face, maps its texture by X and Y, and no triangle turns over.
    [TestCaseSource(typeof(ExtrusionMeshBuilderTests), nameof(ExtrusionMeshBuilderTests.BevelCases))]
    public void ARoundedSolid_IsClosed_KeepsTheChamfersPoints_AndWindsInward(
        ExtrusionMeshBuilderTests.BevelCase bevelCase,
        bool forPaint
    )
    {
        using SKPath path = bevelCase.Create();
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, bevelCase.Size)!;
        Rect? paintBounds = ExtrusionMeshBuilderTests.PaintBounds(outline, forPaint);
        Rect mapped = paintBounds ?? outline.Bounds;
        ExtrusionMeshPart chamfer = ExtrusionMeshBuilder.BuildFaces(outline, bevel, bevelCase.Depth, paintBounds);
        ExtrusionMeshPart round = ExtrusionMeshBuilder.BuildFaces(
            outline,
            bevel,
            bevelCase.Depth,
            paintBounds,
            ExtrusionBevelProfile.Round
        );
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline, bevelCase.Depth);
        int flat = (bevel.Inner?.Points.Length ?? 0) * 2;

        using (Assert.EnterMultipleScope())
        {
            ExtrusionMeshBuilderTests.MeasureClosedSolid(round, walls, everyEdgeTwice: !bevelCase.SharesEdges);
            ExtrusionMeshBuilderTests.AssertWindsInward(round);
            foreach ((Vertex3D a, Vertex3D b, Vertex3D c) in ExtrusionMeshBuilderTests.Triangles(round))
            {
                // A front triangle winds toward +Z, a back one toward -Z, however they slope.
                double turn =
                    (((double)b.Position.X - a.Position.X) * ((double)c.Position.Y - a.Position.Y))
                    - (((double)b.Position.Y - a.Position.Y) * ((double)c.Position.X - a.Position.X));
                Assert.That(
                    a.Position.Z + b.Position.Z + c.Position.Z < 0 ? turn : -turn,
                    Is.GreaterThan(-1e-4),
                    $"The triangle at {a.Position}"
                );
            }

            Assert.That(
                round.Vertices.Take(flat),
                Is.EqualTo(chamfer.Vertices.Take(flat)),
                "The flat faces are the chamfer's."
            );
            Assert.That(round.Vertices, Has.Length.GreaterThan(chamfer.Vertices.Length));

            HashSet<Vector2> chamferPoints = [.. chamfer.Vertices.Select(v => new Vector2(v.Position.X, v.Position.Y))];
            Assert.That(
                round.Vertices.Select(v => new Vector2(v.Position.X, v.Position.Y)),
                Is.SupersetOf(chamferPoints)
            );

            for (int i = 0; i < round.Vertices.Length; i++)
            {
                Vertex3D vertex = round.Vertices[i];
                // The vertices of the front come before those of the back, on the flat faces and on the bevels.
                int side = i < flat ? flat / 2 : flat + ((round.Vertices.Length - flat) / 2);
                bool front = i < side;
                var tangent = new Vector3(vertex.Tangent.X, vertex.Tangent.Y, vertex.Tangent.Z);
                Assert.That(vertex.Normal.Length(), Is.EqualTo(1).Within(1e-4f), $"The normal at {vertex.Position}");
                Assert.That(tangent.Length(), Is.EqualTo(1).Within(1e-4f), $"The tangent at {vertex.Position}");
                Assert.That(
                    Vector3.Dot(tangent, vertex.Normal),
                    Is.Zero.Within(1e-4f),
                    $"The tangent against the normal at {vertex.Position}"
                );
                Assert.That(
                    front ? vertex.Position.Z : -vertex.Position.Z,
                    Is.InRange(ExtrusionMeshBuilder.FrontZ, ExtrusionMeshBuilder.FrontZ + bevelCase.Depth),
                    $"The bevel at {vertex.Position}"
                );
                float u = (vertex.Position.X - mapped.Left) / mapped.Width;
                Assert.That(
                    vertex.TexCoord.X,
                    Is.EqualTo(front || forPaint ? u : 1 - u).Within(1e-4f),
                    $"U at {vertex.Position}"
                );
                Assert.That(
                    vertex.TexCoord.Y,
                    Is.EqualTo((vertex.Position.Y - mapped.Top) / mapped.Height).Within(1e-4f),
                    $"V at {vertex.Position}"
                );
            }
        }
    }

    // A size beyond any number that matters still gives a closed solid of numbers.
    [TestCase(1e30f)]
    [TestCase(float.MaxValue)]
    public void ASizeFarBeyondTheShape_GivesAClosedSolidOfNumbers(float size)
    {
        using SKPath path = Get("SquareWithHole").Create();
        (_, _, ExtrusionMeshPart faces, ExtrusionMeshPart walls) = Build(path, size);

        using (Assert.EnterMultipleScope())
        {
            ExtrusionMeshBuilderTests.MeasureClosedSolid(faces, walls, everyEdgeTwice: true);
            foreach (Vertex3D vertex in faces.Vertices)
            {
                Assert.That(vertex.Normal.Length(), Is.EqualTo(1).Within(1e-4f), $"The normal at {vertex.Position}");
                Assert.That(
                    new Vector3(vertex.Tangent.X, vertex.Tangent.Y, vertex.Tangent.Z).Length(),
                    Is.EqualTo(1).Within(1e-4f),
                    $"The tangent at {vertex.Position}"
                );
                Assert.That(
                    Rise(vertex.Position.Z),
                    Is.Zero.Within(1e-6),
                    $"{vertex.Position} lies at the outline's depth."
                );
            }
        }
    }

    // The share of the bevel's depth a point of either face has risen from the outline.
    private static double Rise(float z) =>
        1 - ((Math.Abs((double)ExtrusionMeshBuilder.FrontZ) - Math.Abs((double)z)) / Depth);

    private static (
        ExtrusionOutline Outline,
        ExtrusionBevel Bevel,
        ExtrusionMeshPart Faces,
        ExtrusionMeshPart Walls
    ) Build(SKPath path, float size)
    {
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionBevel? bevel = ExtrusionBevel.Create(outline, size);
        Assert.That(bevel, Is.Not.Null, "The bevel's outlines must be built, or the solid has no bevel to test.");
        return (
            outline,
            bevel!,
            ExtrusionMeshBuilder.BuildFaces(outline, bevel, Depth, profile: ExtrusionBevelProfile.Round),
            ExtrusionMeshBuilder.BuildWalls(outline, Depth)
        );
    }
}
