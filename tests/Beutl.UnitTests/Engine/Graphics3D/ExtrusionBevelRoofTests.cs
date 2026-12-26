using System.Numerics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using SkiaSharp;
using static Beutl.UnitTests.Engine.Graphics3D.ExtrusionTestShapes;

namespace Beutl.UnitTests.Engine.Graphics3D;

/// <summary>
/// The bevel where a shape is narrower than twice the bevel's size: the bevels of its sides meet in a ridge below
/// the face, and every slope is as steep as a bevel is elsewhere.
/// </summary>
/// <remarks>
/// A point's height is the offset at which a mitred inward offset of the outline reaches it, at most the size. The
/// front lies at FrontZ + depth * (1 - height / size), and the back is its mirror.
/// </remarks>
[TestFixture]
public class ExtrusionBevelRoofTests
{
    private const float Depth = 0.2f;

    // The share of the size a height may be off by. The roof counts lengths within 0.2% of the size as equal, and
    // a ray's hit is worked out in float.
    private const double HeightTolerance = 2e-3;

    // A strip 40 x 4 bevelled by 5 has no flat face. Its bevels meet in a ridge 2 high along its middle, from
    // (2, 2) to (38, 2), and each end is the triangle of a hip.
    [Test]
    public void AStripNarrowerThanTwiceTheSize_MeetsInARidgeAtHalfItsWidth_AndSlopesAsABevelDoes()
    {
        const float size = 5;
        using SKPath path = Polygon(SKPathFillType.Winding, Square(0, 0, 40, 4));
        Solid solid = Build(path, size);

        float ridge = FrontZAtHeight(2, size);
        Vector2[] corners = [new(0, 0), new(40, 0), new(40, 4), new(0, 4)];
        Vector2[] ridgeEnds = [new(2, 2), new(38, 2)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(solid.Bevel.Inner, Is.Null, "Nothing of the strip lies 5 inside it.");
            Assert.That(ridge, Is.EqualTo(-0.38f).Within(1e-6f), "The ridge is 2 of 5 high.");
            AssertPositions(
                ExtrusionMeshBuilderTests.BevelVertices(solid.Faces).Select(v => v.Position),
                [
                    .. corners.Select(p => new Vector3(p, -0.3f)),
                    .. ridgeEnds.Select(p => new Vector3(p, ridge)),
                    .. corners.Select(p => new Vector3(p, 0.3f)),
                    .. ridgeEnds.Select(p => new Vector3(p, -ridge)),
                ]
            );

            int slopes = AssertTheNormalsOfTheNearestSide(solid.Faces, size, new Vector2(40, 4));
            Assert.That(
                slopes,
                Is.EqualTo(12),
                "Two triangles for each long side and one for each end, front and back."
            );

            double volume = ExtrusionMeshBuilderTests.MeasureClosedSolid(
                solid.Faces,
                solid.Walls,
                everyEdgeTwice: true
            );
            // The heights fill a hipped roof: a prism 36 long under the ridge and the two halves of a pyramid.
            double heights = (36 * 4 * 2 / 2.0) + (4 * 4 * 2 / 3.0);
            Assert.That(volume, Is.EqualTo(ExpectedVolume(160, heights, size)).Within(1e-5).Percent);
        }
    }

    // A square 10 x 10 bevelled by 6: the bevels of its four sides meet in a point 5 high at its middle.
    [Test]
    public void ASquareSmallerThanTwiceTheSize_IsAPyramid()
    {
        const float size = 6;
        using SKPath path = Polygon(SKPathFillType.Winding, Square(0, 0, 10, 10));
        Solid solid = Build(path, size);

        float apex = FrontZAtHeight(5, size);
        Vector2[] corners = [new(0, 0), new(10, 0), new(10, 10), new(0, 10)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(solid.Bevel.Inner, Is.Null);
            AssertPositions(
                ExtrusionMeshBuilderTests.BevelVertices(solid.Faces).Select(v => v.Position),
                [
                    .. corners.Select(p => new Vector3(p, -0.3f)),
                    new Vector3(5, 5, apex),
                    .. corners.Select(p => new Vector3(p, 0.3f)),
                    new Vector3(5, 5, -apex),
                ]
            );

            int slopes = AssertTheNormalsOfTheNearestSide(solid.Faces, size, new Vector2(10, 10));
            Assert.That(slopes, Is.EqualTo(8), "One triangle for each side, front and back.");

            double volume = ExtrusionMeshBuilderTests.MeasureClosedSolid(
                solid.Faces,
                solid.Walls,
                everyEdgeTwice: true
            );
            Assert.That(volume, Is.EqualTo(ExpectedVolume(100, 100 * 5 / 3.0, size)).Within(1e-5).Percent);
        }
    }

    // The hole lies 4 from the plate's left side, so the bevels of the two meet in a ridge 2 from each. The side's
    // own bevel is still one plane from end to end: no fan toward the flat face beyond the hole.
    [Test]
    public void ALongEdgeBesideAHole_KeepsOnePlane_AndMeetsTheHolesBevelInARidge()
    {
        const float size = 5;
        using SKPath path = SquareWithHoleNearItsEdge();
        Solid solid = Build(path, size);
        using ModelMesh.Resource mesh = CreateMesh(solid.Faces);

        using (Assert.EnterMultipleScope())
        {
            // Inside the ridge, which is nearer the side than half the size.
            for (float y = 2.03f; y < 58; y += 0.37f)
                AssertHeight(mesh, 1.5f, y, 1.5, size, "1.5 inside the left side");

            // Half the size inside the side across from the hole, and inside the top.
            for (float y = 3.03f; y < 57; y += 0.37f)
                AssertHeight(mesh, 57.5f, y, 2.5, size, "2.5 inside the right side");
            for (float x = 3.03f; x < 57; x += 0.37f)
                AssertHeight(mesh, x, 2.5f, 2.5, size, "2.5 inside the top");

            for (float y = 20.03f; y < 40; y += 0.37f)
            {
                AssertHeight(mesh, 2, y, 2, size, "on the ridge between the side and the hole");
                AssertHeight(mesh, 3.25f, y, 0.75, size, "on the hole's bevel");
            }
        }
    }

    // The arm is 4 thick, so a bevel of 5 meets in a ridge 2 high along it. The block's side that the arm leaves
    // keeps one plane past the arm's mouth.
    [Test]
    public void ALongEdgeBesideAThinArm_KeepsOnePlane_AndTheArmHasARidge()
    {
        const float size = 5;
        using SKPath path = BlockWithThinArm();
        Solid solid = Build(path, size);
        using ModelMesh.Resource mesh = CreateMesh(solid.Faces);

        using (Assert.EnterMultipleScope())
        {
            // The flat face is the block's, as it was. Where the arm's crease meets its right side it has a point a
            // float off the line as well, for the crease to end at.
            Assert.That(
                solid.Bevel.Inner!.Points,
                Is.SupersetOf(new Vector2[] { new(5, 5), new(35, 5), new(35, 35), new(5, 35) }),
                "The flat face keeps the block's corners"
            );
            Assert.That(
                solid.Bevel.Inner.Points.Where(p => !ExtrusionOutlineTests.IsOnSquare(p, 5, 35)),
                Is.Empty,
                "and has no point off its sides."
            );
            for (float y = 3.03f; y < 37; y += 0.37f)
            {
                AssertHeight(mesh, 37.5f, y, 2.5, size, "2.5 inside the block's right side");
                AssertHeight(mesh, 2.5f, y, 2.5, size, "2.5 inside the block's left side");
            }

            for (float x = 42.03f; x < 78; x += 0.37f)
            {
                AssertHeight(mesh, x, 20, 2, size, "on the arm's ridge");
                AssertHeight(mesh, x, 19, 1, size, "on the arm's upper slope");
                AssertHeight(mesh, x, 21, 1, size, "on the arm's lower slope");
            }
        }
    }

    // The arms are 4 thick and the bevel is 3. In the concave corner at (4, 4) the bevels of the two inner sides
    // meet as a mitre does: along the line that halves the corner, from the corner down to the ridges at (2, 2).
    // A point beside that line is as high as it lies from the farther of the two sides, not from the corner.
    [Test]
    public void AnLWithArmsThinnerThanTwiceTheSize_IsClosed_AndCreasesItsConcaveCornerAlongTheLineThatHalvesIt()
    {
        const float size = 3;
        ExtrusionOutline outline = CreateOutline(Get("ConcaveL"));
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, size)!;
        ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(outline, bevel, Depth);
        ExtrusionMeshPart walls = ExtrusionMeshBuilder.BuildWalls(outline, Depth);
        using ModelMesh.Resource mesh = CreateMesh(faces);

        using (Assert.EnterMultipleScope())
        {
            ExtrusionMeshBuilderTests.MeasureClosedSolid(faces, walls, everyEdgeTwice: true);
            ExtrusionMeshBuilderTests.AssertWindsInward(faces);
            Assert.That(
                ExtrusionMeshBuilderTests.BevelVertices(faces).Select(v => v.Position),
                Has.Some.Matches<Vector3>(p => Vector3.Distance(p, new Vector3(2, 2, FrontZAtHeight(2, size))) < 1e-5f),
                "The crease ends where the ridges of the two arms meet."
            );

            for (float along = 2.2f; along < 3.9f; along += 0.17f)
            {
                AssertHeight(mesh, along, along, 4 - along, size, "on the crease");
                foreach (float aside in new[] { 0.15f, 0.4f, 0.9f })
                {
                    // Below the crease the side along y = 4 is the farther one, and right of it the one along x = 4.
                    if (along - aside > 2)
                    {
                        AssertHeight(mesh, along, along - aside, 4 - (along - aside), size, "above the crease");
                        AssertHeight(mesh, along - aside, along, 4 - (along - aside), size, "left of the crease");
                    }
                }
            }

            // Four slopes meet where the crease ends: those of the two outer sides, and on each side of the crease that
            // of one inner side. Each keeps the normal of its own plane there.
            Vector3[] normals =
            [
                .. faces
                    .Vertices.Where(v =>
                        v.Normal.Z < 0
                        && Vector2.Distance(new Vector2(v.Position.X, v.Position.Y), new Vector2(2, 2)) < 1e-4f
                    )
                    .Select(v => v.Normal)
                    .Distinct(),
            ];
            Assert.That(normals, Has.Length.EqualTo(4), "A normal for each slope at the end of the crease");
            foreach (Vector2 outward in new Vector2[] { new(-1, 0), new(0, -1), new(1, 0), new(0, 1) })
            {
                Vector3 expected = Vector3.Normalize(new Vector3(outward * Depth, -size));
                Assert.That(
                    normals,
                    Has.Some.Matches<Vector3>(n => Vector3.Distance(n, expected) < 1e-5f),
                    $"The normal of the slope that descends toward {outward}"
                );
            }
        }
    }

    internal static IEnumerable<TestCaseData> AxisAlignedCases()
    {
        (string Name, Func<SKPath> Create, float Size)[] cases =
        [
            ("Strip", () => Polygon(SKPathFillType.Winding, Square(0, 0, 40, 4)), 5),
            ("Square", () => Polygon(SKPathFillType.Winding, Square(0, 0, 10, 10)), 6),
            ("BlockWithThinArm", BlockWithThinArm, 5),
            ("SquareWithHoleNearItsEdge", SquareWithHoleNearItsEdge, 5),
            ("Plus", Plus, 3),
            ("ConcaveL", Get("ConcaveL").Create, 3),
            ("ConcaveC", Get("ConcaveC").Create, 2),
            ("SquareWithHole", Get("SquareWithHole").Create, 6),
            ("TwoHoles", Get("TwoHoles").Create, 4),
            ("IslandInsideHole", Get("IslandInsideHole").Create, 4),
            // Nothing here is narrower than twice the size, so the bevel is the plain band.
            ("SquareWithHoleByLess", Get("SquareWithHole").Create, 2),
            // Exactly twice the size wide: the bevels meet at the full size, in a line or a point with no flat face
            // around it.
            ("StripTwiceTheSizeWide", () => Polygon(SKPathFillType.Winding, Square(0, 0, 40, 10)), 5),
            ("SquareTwiceTheSizeWide", () => Polygon(SKPathFillType.Winding, Square(0, 0, 10, 10)), 5),
            ("SquareWithHoleTwiceTheSizeWide", Get("SquareWithHole").Create, 5),
        ];
        foreach ((string name, Func<SKPath> create, float size) in cases)
            yield return new TestCaseData(create, size).SetArgDisplayNames(name, $"By{size}");
    }

    // The mitred offset of an outline whose edges all run along X or Y is the outline moved in by the same
    // distance along both, so a point's height is its distance from the nearest edge with the larger of the two
    // coordinates' differences as the distance, which is exact and needs no roof to work out. Every vertex of the
    // front and every point a ray is sent at must be that high, and the back must be the front's mirror.
    [TestCaseSource(nameof(AxisAlignedCases))]
    public void OnAnAxisAlignedShape_TheBevelIsAsHighAsTheMitredOffsetReaches_EverywhereOnBothFaces(
        Func<SKPath> create,
        float size
    )
    {
        using SKPath path = create();
        Solid solid = Build(path, size);
        using ModelMesh.Resource mesh = CreateMesh(solid.Faces);
        Beutl.Graphics.Rect bounds = solid.Outline.Bounds;

        using (Assert.EnterMultipleScope())
        {
            ExtrusionMeshBuilderTests.MeasureClosedSolid(solid.Faces, solid.Walls, everyEdgeTwice: true);
            ExtrusionMeshBuilderTests.AssertWindsInward(solid.Faces);

            Vertex3D[] front = [.. solid.Faces.Vertices.Where(v => v.Normal.Z < 0)];
            Vertex3D[] back = [.. solid.Faces.Vertices.Where(v => v.Normal.Z > 0)];
            foreach (Vertex3D vertex in front)
            {
                double ideal = IdealHeight(solid.Outline, vertex.Position.X, vertex.Position.Y, size);
                Assert.That(
                    HeightOf(vertex.Position.Z, size),
                    Is.EqualTo(ideal).Within(HeightTolerance * size),
                    $"The height of the vertex at {vertex.Position}"
                );
            }

            Assert.That(
                back.Select(v => v.Position with { Z = -v.Position.Z }).Distinct(),
                Is.EquivalentTo(front.Select(v => v.Position).Distinct()),
                "The back is the mirror of the front."
            );

            int sent = 0;
            float stepX = (float)bounds.Width / 61,
                stepY = (float)bounds.Height / 61;
            for (float y = (float)bounds.Top + (stepY * 0.31f); y < bounds.Bottom; y += stepY)
            {
                for (float x = (float)bounds.Left + (stepX * 0.43f); x < bounds.Right; x += stepX)
                {
                    if (!path.Contains(x, y))
                        continue;

                    AssertHeight(mesh, x, y, IdealHeight(solid.Outline, x, y, size), size, "a ray");
                    sent++;
                }
            }

            Assert.That(sent, Is.GreaterThan(500), "The rays must cover the shape.");
        }
    }

    private static IEnumerable<TestCaseData> CurvedCases()
    {
        yield return new TestCaseData((Func<SKPath>)(() => Ring(50, 60, 10, 7)), 5f).SetArgDisplayNames(
            "RingThinnerThanTwiceTheSize"
        );
        yield return new TestCaseData(
            (Func<SKPath>)(() => ExtrusionMeshBuilderTests.TextPath("Beutl ag", FontWeight.Regular)),
            4f
        ).SetArgDisplayNames("LatinText");
        yield return new TestCaseData(
            (Func<SKPath>)(() => ExtrusionMeshBuilderTests.TextPath("永遠の春", FontWeight.Regular)),
            3f
        ).SetArgDisplayNames("JapaneseText");
    }

    // A curve has no exact heights to compare with, but what holds for every bevel still must: the solid is
    // closed, its silhouette is the outline's, the bevel stays between the outline's depth and the face, and no
    // triangle of the front folds over to face the back.
    [TestCaseSource(nameof(CurvedCases))]
    public void OnACurvedShapeNarrowerThanTwiceTheSize_TheBevelIsClosed_StaysBetweenTheOutlineAndTheFace_AndDoesNotFold(
        Func<SKPath> create,
        float size
    )
    {
        using SKPath path = create();
        Solid solid = Build(path, size);
        float frontEdge = ExtrusionMeshBuilder.FrontZ + Depth;
        var outlinePoints = new HashSet<Vector2>(solid.Outline.Points);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                solid.Bevel.BandHeights,
                Is.Not.Null,
                "The shape must have a part whose bevels meet for this to test them."
            );
            ExtrusionMeshBuilderTests.MeasureClosedSolid(solid.Faces, solid.Walls, everyEdgeTwice: true);
            ExtrusionMeshBuilderTests.AssertWindsInward(solid.Faces);

            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);
            var atTheOutline = new HashSet<Vector2>();
            int ridges = 0;
            foreach (Vertex3D vertex in solid.Faces.Vertices.Where(v => v.Normal.Z < 0))
            {
                var point = new Vector2(vertex.Position.X, vertex.Position.Y);
                min = Vector2.Min(min, point);
                max = Vector2.Max(max, point);
                Assert.That(
                    vertex.Position.Z,
                    Is.InRange(ExtrusionMeshBuilder.FrontZ, frontEdge),
                    $"The front at {point}"
                );
                if (outlinePoints.Contains(point))
                {
                    Assert.That(vertex.Position.Z, Is.EqualTo(frontEdge), $"{point}: a point of the outline");
                    atTheOutline.Add(point);
                }
                else if (vertex.Position.Z > ExtrusionMeshBuilder.FrontZ)
                {
                    ridges++;
                }
            }

            Assert.That(
                atTheOutline,
                Is.EquivalentTo(outlinePoints),
                "Every point of the outline is a point of the bevel."
            );
            Assert.That(
                min,
                Is.EqualTo(new Vector2(solid.Outline.Bounds.Left, solid.Outline.Bounds.Top)),
                "The faces reach the outline's bounds"
            );
            Assert.That(
                max,
                Is.EqualTo(new Vector2(solid.Outline.Bounds.Right, solid.Outline.Bounds.Bottom)),
                "and no farther."
            );
            Assert.That(ridges, Is.Positive, "The bevels meet below the face.");

            foreach ((Vertex3D a, Vertex3D b, Vertex3D c) in ExtrusionMeshBuilderTests.Triangles(solid.Faces))
            {
                if (a.Normal.Z >= 0)
                    continue;

                // A front triangle winds into the solid, toward +Z, however it slopes.
                double turn =
                    (((double)b.Position.X - a.Position.X) * ((double)c.Position.Y - a.Position.Y))
                    - (((double)b.Position.Y - a.Position.Y) * ((double)c.Position.X - a.Position.X));
                Assert.That(turn, Is.GreaterThanOrEqualTo(0), $"The front triangle at {a.Position} faces the front.");
            }
        }
    }

    // The bevels of a stroke meet at half its width whatever the size beyond that. A size far larger than the
    // strokes must not blur the ridges: nearly all of the band still rises by one for each unit of distance, as it
    // does at a size just above the strokes. What is left is where the outline turns too sharply for a crease.
    [TestCase(8f)]
    [TestCase(60f)]
    [TestCase(400f)]
    [TestCase(1500f)]
    public void OnText_ASizeFarLargerThanTheStrokes_LeavesTheBevelsAsSteep(float size)
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath("永遠の春夏秋冬風景画", FontWeight.Regular);

        Assert.That(ShareOffTheSlopeOfABevel(path, size), Is.LessThan(0.02));
    }

    // The two sides of the lower bowl of a "g" run along each other and part slowly, so their bevels meet in a
    // ridge that rises with the stroke's width. A ridge that stays level along the bowl leaves the band beside it
    // less steep than a bevel is.
    [Test]
    public void WhereTheSidesOfAStrokePartSlowly_TheRidgeRisesWithTheStrokesWidth()
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath("g", FontWeight.Regular, 300);

        Assert.That(ShareOffTheSlopeOfABevel(path, 22), Is.LessThan(0.005));
    }

    // Where the bevels of a stroke's two sides meet, they rise from the outline to a ridge. A triangle with all its
    // corners on the outline is level, as if there were no bevel, and stands out on a letter as a flat facet.
    // The end of a ridge lies beside a triangle thinner than the tolerance, along a stem and at the tip of a stroke.
    [TestCase("竹", FontWeight.Regular, 4f)]
    [TestCase("ら", FontWeight.Regular, 3f)]
    // The end of a ridge lies within the tolerance of the flat face.
    [TestCase("段", FontWeight.Bold, 4f)]
    // Two concave corners of the outline lie across a neck that is nearly closed.
    [TestCase("種", FontWeight.Regular, 3f)]
    // Beside a notch sharper than a stroke's usual miter, the flat face was cut off where the creases were not.
    [TestCase("張", FontWeight.Bold, 2.2f)]
    public void OnALetter_NoTriangleBetweenTheBevelsIsLevel(string letter, FontWeight weight, float size)
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath(letter, weight);
        Solid solid = Build(path, size);
        float[]? heights = solid.Bevel.BandHeights;
        Assert.That(heights, Is.Not.Null, "The strokes are narrower than twice the size.");

        ExtrusionOutline band = solid.Bevel.Band;
        double level = band
            .Triangles.Chunk(3)
            .Where(corners => corners.All(corner => heights![corner] == 0))
            .Sum(corners => AreaOf(band.Points[corners[0]], band.Points[corners[1]], band.Points[corners[2]]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(level, Is.LessThan(1e-3), "The area of the level triangles");
            AssertClosedWithEveryProfile(solid, everyEdgeTwice: true);
        }
    }

    // Beside a notch, however sharp, the flat face and the creases follow one mitred offset. The bevels of the
    // notch's two sides meet in a crease along the line that halves it, which reaches the full size at
    // size / sin(half the opening) beyond the notch's tip, and the flat face's corner lies there.
    [TestCase(20.0, 5f)]
    [TestCase(10.0, 5f)]
    [TestCase(20.0, 10f)]
    public void BesideASharpNotch_TheFlatFaceReachesAsFarAsTheCrease_AndEveryFacetSlopesAsABevelDoes(
        double opening,
        float size
    )
    {
        // A plate 200 x 140 with a notch 60 deep in the middle of its top edge.
        double halfOpening = opening / 2 * Math.PI / 180;
        float halfWidth = (float)(60 * Math.Tan(halfOpening));
        using var builder = new SKPathBuilder();
        builder.MoveTo(0, 0);
        builder.LineTo(100 - halfWidth, 0);
        builder.LineTo(100, 60);
        builder.LineTo(100 + halfWidth, 0);
        builder.LineTo(200, 0);
        builder.LineTo(200, 140);
        builder.LineTo(0, 140);
        builder.Close();
        using SKPath path = builder.Detach();
        Solid solid = Build(path, size);
        Assert.That(solid.Bevel.Inner, Is.Not.Null, "The plate is wider than twice the size.");

        var corner = new Vector2(100, (float)(60 + (size / Math.Sin(halfOpening))));
        float nearest = solid.Bevel.Inner!.Points.Min(point => Vector2.Distance(point, corner));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nearest, Is.LessThan(0.05f), $"How far the flat face's nearest corner lies from {corner}");
            Assert.That(
                ShareOffTheSlopeOfABevel(solid.Bevel),
                Is.LessThan(1e-4),
                "The share of the bevel off a bevel's slope"
            );
            AssertClosedWithEveryProfile(solid, everyEdgeTwice: true);
        }
    }

    // Every part of a letter's bevel slopes as a bevel does. The crotch of "林" lies beside a notch sharper than a
    // stroke's usual miter. In "N" and "掌", the band's triangles were less steep than a bevel but not by half, or
    // steeper, and their parts got no roof.
    [TestCase("林", FontWeight.Regular, 3f)]
    [TestCase("N", FontWeight.Bold, 5f)]
    [TestCase("掌", FontWeight.Regular, 2f)]
    // Beside a convex corner with a short edge, a stroke's inset reaches farther than the mitred offset of the creases,
    // and made two flat faces where the creases have one.
    [TestCase("段", FontWeight.Bold, 3f)]
    [TestCase("金", FontWeight.Bold, 3f)]
    // Where the two sides of a stroke meet just before its oblique end closes, the end's face closed at the place
    // the sides met.
    [TestCase("タ", FontWeight.Bold, 10f)]
    public void OnALetter_EveryPartOfTheBevelSlopesAsABevelDoes(string letter, FontWeight weight, float size)
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath(letter, weight);
        Solid solid = Build(path, size);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                ShareOffTheSlopeOfABevel(solid.Bevel),
                Is.LessThan(1e-3),
                "The share of the bevel off a bevel's slope"
            );
            AssertClosedWithEveryProfile(solid, everyEdgeTwice: true);
        }
    }

    // Far from the origin, where a float holds fewer digits, the front of the offset of "む" turns over on itself just
    // before the full size and leaves a ring that runs as a hole inside no outer ring. It encloses nothing: taken for
    // a flat face it left a level triangle in the bevel, and the creases that lead to it sloped the band around it
    // wrongly.
    [TestCase(2.76f)]
    [TestCase(2.88f)]
    public void WhereTheFrontTurnsOverOnItself_ItMakesNoFlatFaceAndNoCreases(float size)
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath("む", FontWeight.Regular);
        // Where a text block puts the letter on a canvas of 1920 x 1080.
        path.Transform(SKMatrix.CreateTranslation(924, 571.392f));
        Solid solid = Build(path, size);
        float[]? heights = solid.Bevel.BandHeights;
        Assert.That(heights, Is.Not.Null, "The strokes are narrower than twice the size.");

        ExtrusionOutline band = solid.Bevel.Band;
        double level = band
            .Triangles.Chunk(3)
            .Where(corners => corners.All(corner => heights![corner] == 0))
            .Sum(corners => AreaOf(band.Points[corners[0]], band.Points[corners[1]], band.Points[corners[2]]));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(level, Is.LessThan(1e-3), "The area of the level triangles");
            Assert.That(
                ShareOffTheSlopeOfABevel(solid.Bevel),
                Is.LessThan(1e-3),
                "The share of the bevel off a bevel's slope"
            );
        }
    }

    // A triangle of the band along a crease of "む" has its third corner on the edge across and no area. Cut into steps
    // for the rounded profile, it gave pieces with two corners at one point, whose edges belonged to more than two
    // triangles. Every edge of the solid belongs to two with either profile.
    [Test]
    public void ATriangleWithoutArea_CutIntoSteps_LeavesEveryEdgeInTwoTriangles()
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath("む", FontWeight.Regular);
        Solid solid = Build(path, 2.88f);

        using (Assert.EnterMultipleScope())
        {
            foreach (ExtrusionBevelProfile profile in Enum.GetValues<ExtrusionBevelProfile>())
            {
                ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(
                    solid.Outline,
                    solid.Bevel,
                    Depth,
                    profile: profile
                );
                ExtrusionMeshBuilderTests.MeasureClosedSolid(faces, solid.Walls, everyEdgeTwice: true);
            }
        }
    }

    // Far from the origin, the front of the offset of "道" bold reaches the full size at a point on a level edge of
    // the flat face, and the flat face's ring leaves out a point in line with its neighbours. The creases that end
    // there found no point to end at, and the band beside them sloped wrongly.
    [Test]
    public void WhereCreasesEndOnALevelEdgeOfTheFlatFace_TheBandBesideThemSlopesAsABevelDoes()
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath("道", FontWeight.Bold);
        // Where a text block puts the letter on a canvas of 1920 x 1080.
        path.Transform(SKMatrix.CreateTranslation(924, 571.392f));
        Solid solid = Build(path, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                ShareOffTheSlopeOfABevel(solid.Bevel),
                Is.LessThan(1e-4),
                "The share of the bevel off a bevel's slope"
            );
            AssertClosedWithEveryProfile(solid, everyEdgeTwice: true);
        }
    }

    // A point of the flat face exactly in line with its neighbours moves off the line, so the outline keeps it: on a
    // level edge far from the origin, on an upright one, and on a slanted one beside zero, where the least step of a
    // float is lost against the neighbours.
    [TestCase(948.53516f, 520.18304f, 959.96906f, 520.18304f, 973.9838f, 520.18304f)]
    [TestCase(0f, -10f, 0f, 0f, 0f, 10f)]
    [TestCase(-10f, -10f, 0f, 0f, 10f, 10f)]
    public void APointOfTheFlatFaceInLineWithItsNeighbours_MovesOffTheLine(
        float ax,
        float ay,
        float bx,
        float by,
        float cx,
        float cy
    )
    {
        Vector2[] ring = [new(ax, ay), new(bx, by), new(cx, cy), new(cx + 5, cy + 20)];

        ExtrusionBevel.KeepPointsInLine(ring);

        double cross =
            ((double)(ring[1].Y - ring[0].Y) * (ring[2].X - ring[1].X))
            - ((double)(ring[1].X - ring[0].X) * (ring[2].Y - ring[1].Y));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cross, Is.Not.Zero, "The point lies off the line");
            Assert.That(Vector2.Distance(ring[1], new Vector2(bx, by)), Is.LessThan(1e-3f), "by little.");
        }
    }

    private static IEnumerable<TestCaseData> TouchingCases()
    {
        foreach (string name in new[] { "HoleTouchingOuterAtVertex", "HoleTouchingEverySide", "HolesTouchingAtCorner" })
            yield return new TestCaseData(Get(name)).SetArgDisplayNames(name);
    }

    // Where a hole touches the outline or another hole, the area comes to one point from two sides, and the ridges of
    // both start there. Each side must get its own.
    [TestCaseSource(nameof(TouchingCases))]
    public void WhereRingsTouch_TheBevelsOnBothSidesOfThePointMeetInRidges(Shape shape)
    {
        // Beyond half the width of any part, so the bevels meet everywhere.
        const float size = 20;
        using SKPath path = shape.Create();
        Solid solid = Build(path, size);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ShareOffTheSlopeOfABevel(path, size), Is.LessThan(1e-6));
            AssertClosedWithEveryProfile(solid, everyEdgeTwice: false);
        }
    }

    // A triangle of the band is a plane, so a corner whose normal is off the triangle's own lights the triangle
    // unevenly, as a dark or bright wedge under a light from the side. Where the outline bends, a corner may be off
    // by less than the turn below which the walls' normals are smoothed, as on the bevel of a curve.
    // The end of a crease lies a little to the other side of the line that halves a corner.
    [TestCase("田", FontWeight.Bold, 10f)]
    [TestCase("は", FontWeight.Bold, 3f)]
    // The bevel of an edge further along reaches a corner, and slopes as neither of the corner's edges does.
    [TestCase("掌", FontWeight.Regular, 2f)]
    [TestCase("林", FontWeight.Regular, 3f)]
    [TestCase("煮", FontWeight.Regular, 3f)]
    public void OnALetter_EveryCornerOfABevelsTriangleIsLitAsTheTriangleSlopes(
        string letter,
        FontWeight weight,
        float size
    )
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath(letter, weight);
        ExtrusionBevel bevel = Build(path, size).Bevel;
        ExtrusionBandCorners corners = bevel.BandCorners;
        double limit = Math.Cos(31 * Math.PI / 180);

        int sloped = 0;
        var off = new List<string>();
        foreach ((int triangle, double x, double y) in TrianglesThatSlopeAsABevel(bevel))
        {
            sloped++;
            for (int k = triangle; k < triangle + 3; k++)
            {
                ExtrusionBandCorners.Vertex vertex = corners.Vertices[corners.Corners[k]];
                double cosine = (vertex.NormalX * x) + (vertex.NormalY * y);
                if (cosine < limit)
                    off.Add(
                        $"{bevel.Band.Points[vertex.Point]}: {Math.Acos(Math.Clamp(cosine, -1, 1)) * 180 / Math.PI:F0} degrees"
                    );
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sloped, Is.Positive, "Triangles that slope as a bevel does");
            Assert.That(off, Is.Empty, "Corners more than 31 degrees off the slope of their triangle");
        }
    }

    // At a sharp corner of a ring, a triangle that slopes as the bevel of one of the corner's two edges is a part of
    // that bevel wherever it lies, and takes the edge's normal there as the rest of the bevel does. Where the ridges
    // of several strokes meet, the end of a crease lies a little to the other side of the line that halves the
    // corner, and a bevel can reach past the corner along another edge that runs as one of the two.
    [TestCase("は", FontWeight.Bold, 3f)]
    [TestCase("別", FontWeight.Bold, 5f)]
    public void AtASharpCorner_ATriangleThatSlopesAsAnEdgesBevelTakesTheEdgesNormal(
        string letter,
        FontWeight weight,
        float size
    )
    {
        using SKPath path = ExtrusionMeshBuilderTests.TextPath(letter, weight);
        ExtrusionBevel bevel = Build(path, size).Bevel;
        ExtrusionOutline band = bevel.Band;
        ExtrusionBandCorners corners = bevel.BandCorners;

        // The normals of the edges that end and start at each point of the rings.
        var edges = new ((double X, double Y) Incoming, (double X, double Y) Outgoing)[corners.RingPoints];
        for (int r = 0; r < band.Rings.Length; r++)
        {
            ExtrusionRing ring = band.Rings[r];
            bool inner = bevel.BandRingsAreInner[r];
            for (int i = 0; i < ring.Count; i++)
            {
                Vector2 previous = band.Points[ring.Start + ((i + ring.Count - 1) % ring.Count)];
                Vector2 point = band.Points[ring.Start + i];
                Vector2 next = band.Points[ring.Start + ((i + 1) % ring.Count)];
                edges[ring.Start + i] = (NormalOfEdge(previous, point, inner), NormalOfEdge(point, next, inner));
            }
        }

        double sameSlope = Math.Cos(1 * Math.PI / 180);
        int sloped = 0;
        var wrong = new List<string>();
        foreach ((int triangle, double x, double y) in TrianglesThatSlopeAsABevel(bevel))
        {
            for (int k = triangle; k < triangle + 3; k++)
            {
                int point = band.Triangles[k];
                if (point >= corners.RingPoints)
                    continue;

                ((double X, double Y) incoming, (double X, double Y) outgoing) = edges[point];
                if ((incoming.X * outgoing.X) + (incoming.Y * outgoing.Y) > ExtrusionVector.SmoothTurnCosine)
                    continue;

                (double X, double Y)? edge =
                    (incoming.X * x) + (incoming.Y * y) > sameSlope ? incoming
                    : (outgoing.X * x) + (outgoing.Y * y) > sameSlope ? outgoing
                    : null;
                if (edge is not { } expected)
                    continue;

                sloped++;
                ExtrusionBandCorners.Vertex vertex = corners.Vertices[corners.Corners[k]];
                if (Math.Abs(vertex.NormalX - expected.X) > 1e-9 || Math.Abs(vertex.NormalY - expected.Y) > 1e-9)
                    wrong.Add(
                        $"{band.Points[point]}: ({vertex.NormalX:F4}, {vertex.NormalY:F4}) for ({expected.X:F4}, {expected.Y:F4})"
                    );
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sloped, Is.Positive, "Corners of triangles that slope as an edge's bevel");
            Assert.That(wrong, Is.Empty, "Corners that did not take the normal of the edge their triangle slopes as");
        }
    }

    // The heights of the band's points. Without a roof, they lie on the outline at height 0 and on the inner outline
    // at the size.
    private static float[] HeightsOf(ExtrusionBevel bevel)
    {
        if (bevel.BandHeights is { } roof)
            return roof;

        ExtrusionOutline band = bevel.Band;
        var heights = new float[band.Points.Length];
        for (int r = 0; r < band.Rings.Length; r++)
        {
            if (bevel.BandRingsAreInner[r])
                Array.Fill(heights, bevel.Size, band.Rings[r].Start, band.Rings[r].Count);
        }

        return heights;
    }

    // The band's triangles that slope as a bevel does, within a tenth, with the normal on the canvas they descend
    // along.
    private static IEnumerable<(int Triangle, double X, double Y)> TrianglesThatSlopeAsABevel(ExtrusionBevel bevel)
    {
        ExtrusionOutline band = bevel.Band;
        float[] heights = HeightsOf(bevel);
        for (int t = 0; t < band.Triangles.Length; t += 3)
        {
            int a = band.Triangles[t],
                b = band.Triangles[t + 1],
                c = band.Triangles[t + 2];
            if (
                ExtrusionBandRoof.Rise(
                    band.Points[a],
                    band.Points[b],
                    band.Points[c],
                    heights[a],
                    heights[b],
                    heights[c]
                )
                is not { } rise
            )
                continue;

            double steepness = Math.Sqrt((rise.X * rise.X) + (rise.Y * rise.Y));
            if (Math.Abs(steepness - 1) <= 0.1)
                yield return (t, -rise.X / steepness, -rise.Y / steepness);
        }
    }

    // The normal on the canvas of the bevel along an edge of a band's ring, away from the outline's area, which lies
    // on the left of the outline's rings and on the right of the inner outline's.
    private static (double X, double Y) NormalOfEdge(Vector2 from, Vector2 to, bool inner)
    {
        double dx = (double)to.X - from.X;
        double dy = (double)to.Y - from.Y;
        double length = Math.Sqrt((dx * dx) + (dy * dy));
        return inner ? (dy / length, -dx / length) : (-dy / length, dx / length);
    }

    private static void AssertClosedWithEveryProfile(Solid solid, bool everyEdgeTwice)
    {
        foreach (ExtrusionBevelProfile profile in Enum.GetValues<ExtrusionBevelProfile>())
        {
            ExtrusionMeshPart faces = ExtrusionMeshBuilder.BuildFaces(
                solid.Outline,
                solid.Bevel,
                Depth,
                profile: profile
            );
            ExtrusionMeshBuilderTests.MeasureClosedSolid(faces, solid.Walls, everyEdgeTwice);
            ExtrusionMeshBuilderTests.AssertWindsInward(faces);
        }
    }

    // The share of the band's area that does not rise by one for each unit of distance, within a twentieth.
    private static double ShareOffTheSlopeOfABevel(SKPath path, float size)
    {
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, size)!;
        Assert.That(bevel.BandHeights, Is.Not.Null, "The strokes are narrower than twice the size.");
        return ShareOffTheSlopeOfABevel(bevel);
    }

    private static double ShareOffTheSlopeOfABevel(ExtrusionBevel bevel)
    {
        ExtrusionOutline band = bevel.Band;
        float[] heights = HeightsOf(bevel);
        float size = bevel.Size;
        double area = 0,
            offSlope = 0;
        for (int t = 0; t < band.Triangles.Length; t += 3)
        {
            int a = band.Triangles[t],
                b = band.Triangles[t + 1],
                c = band.Triangles[t + 2];
            Vector2 pa = band.Points[a],
                pb = band.Points[b],
                pc = band.Points[c];
            double triangle = AreaOf(pa, pb, pc);
            (double X, double Y)? rise = ExtrusionBandRoof.Rise(pa, pb, pc, heights[a], heights[b], heights[c]);
            double steepness = rise is { } r ? Math.Sqrt((r.X * r.X) + (r.Y * r.Y)) : 0;
            area += triangle;
            // A triangle level at the full size is a part of the flat face the band reaches into.
            bool flat = Math.Min(heights[a], Math.Min(heights[b], heights[c])) >= size;
            if (!flat && Math.Abs(steepness - 1) > 0.05)
                offSlope += triangle;
        }

        return offSlope / area;
    }

    private static double AreaOf(Vector2 a, Vector2 b, Vector2 c)
    {
        return Math.Abs((((double)b.X - a.X) * ((double)c.Y - a.Y)) - (((double)b.Y - a.Y) * ((double)c.X - a.X))) / 2;
    }

    // A size beyond any number that matters still gives a solid: its bevels rise by nothing that shows, so the faces
    // are level at the outline's depth, and every normal is a number.
    [TestCase(1e30f)]
    [TestCase(float.MaxValue)]
    public void ASizeFarBeyondTheShape_LeavesTheFacesLevel_WithNormalsThatAreNumbers(float size)
    {
        using SKPath path = Get("SquareWithHole").Create();
        Solid solid = Build(path, size);

        using (Assert.EnterMultipleScope())
        {
            ExtrusionMeshBuilderTests.MeasureClosedSolid(solid.Faces, solid.Walls, everyEdgeTwice: true);
            ExtrusionMeshBuilderTests.AssertWindsInward(solid.Faces);
            foreach (Vertex3D vertex in solid.Faces.Vertices)
            {
                bool front = vertex.Normal.Z < 0;
                Assert.That(
                    vertex.Position.Z,
                    Is.EqualTo(front ? ExtrusionMeshBuilder.FrontZ + Depth : ExtrusionMeshBuilder.BackZ - Depth)
                        .Within(1e-6f)
                );
                Assert.That(
                    Vector3.Distance(vertex.Normal, new Vector3(0, 0, front ? -1 : 1)),
                    Is.LessThan(1e-6f),
                    $"The normal at {vertex.Position}"
                );
                Assert.That(
                    float.IsFinite(vertex.Tangent.X)
                        && float.IsFinite(vertex.Tangent.Y)
                        && float.IsFinite(vertex.Tangent.Z),
                    $"The tangent at {vertex.Position}"
                );
            }
        }
    }

    // A ring 3 thick bevelled by 5: the ridge runs around its middle, half its thickness high. The circles are
    // polygons within a tenth of a unit of them, so the heights are off by that much at most.
    [Test]
    public void ARingThinnerThanTwiceTheSize_HasARidgeAroundItsMiddle()
    {
        const float size = 5;
        using SKPath path = Ring(50, 60, 10, 7);
        Solid solid = Build(path, size);
        using ModelMesh.Resource mesh = CreateMesh(solid.Faces);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < 90; i++)
            {
                (float sin, float cos) = MathF.SinCos((i + 0.37f) * MathF.PI / 45);
                foreach ((float radius, double height) in new[] { (8.5f, 1.5), (7.6f, 0.6), (9.4f, 0.6) })
                {
                    float? z = FrontZAt(mesh, 50 + (cos * radius), 60 + (sin * radius));
                    Assert.That(z, Is.Not.Null, $"A ray at radius {radius} must hit the front.");
                    if (z is { } hit)
                        Assert.That(
                            HeightOf(hit, size),
                            Is.EqualTo(height).Within(0.15),
                            $"The height at radius {radius}, step {i}"
                        );
                }
            }
        }
    }

    private static Solid Build(SKPath path, float size)
    {
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        ExtrusionBevel? bevel = ExtrusionBevel.Create(outline, size);
        Assert.That(bevel, Is.Not.Null, "The bevel's outlines must be built, or the solid has no bevel to test.");
        return new Solid(
            outline,
            bevel!,
            ExtrusionMeshBuilder.BuildFaces(outline, bevel, Depth),
            ExtrusionMeshBuilder.BuildWalls(outline, Depth)
        );
    }

    private static ModelMesh.Resource CreateMesh(ExtrusionMeshPart part)
    {
        return new ModelMesh.Resource { Vertices = [.. part.Vertices], Indices = [.. part.Indices] };
    }

    // The Z of the front face at a point of the canvas, as a ray from before the solid finds it.
    internal static float? FrontZAt(Mesh.Resource mesh, float x, float y)
    {
        return HitTester3D.RayIntersectsMesh(
            new Ray3D(new Vector3(x, y, -10), Vector3.UnitZ),
            mesh,
            cullBackFaces: true,
            mirrored: false,
            cutout: null,
            out float distance
        )
            ? distance - 10
            : null;
    }

    private static void AssertHeight(Mesh.Resource mesh, float x, float y, double height, float size, string what)
    {
        float? z = FrontZAt(mesh, x, y);
        Assert.That(z, Is.Not.Null, $"A ray at ({x}, {y}) must hit the front: {what}.");
        if (z is { } hit)
            Assert.That(
                HeightOf(hit, size),
                Is.EqualTo(height).Within(HeightTolerance * size),
                $"The height at ({x}, {y}): {what}"
            );
    }

    private static double HeightOf(float frontZ, float size)
    {
        return size * (1 - (((double)frontZ - ExtrusionMeshBuilder.FrontZ) / Depth));
    }

    private static float FrontZAtHeight(double height, float size)
    {
        return (float)(ExtrusionMeshBuilder.FrontZ + ((double)Depth * (1 - (height / size))));
    }

    // The walls' part is the area times what the bevels leave of the unit depth, and each bevel adds its depth
    // times the mean of height / size over the area.
    private static double ExpectedVolume(double area, double heights, float size)
    {
        return ((1 - (2.0 * Depth)) * area) + (2.0 * Depth / size * heights);
    }

    // How far inside an outline whose edges all run along X or Y its mitred offset reaches a point of its area,
    // at most the size.
    internal static double IdealHeight(ExtrusionOutline outline, double x, double y, float size)
    {
        double nearest = size;
        foreach (ExtrusionRing ring in outline.Rings)
        {
            for (int i = 0; i < ring.Count; i++)
            {
                Vector2 a = outline.Points[ring.Start + i];
                Vector2 b = outline.Points[ring.Start + ((i + 1) % ring.Count)];
                double dx = Math.Max(Math.Max(Math.Min(a.X, b.X) - x, x - Math.Max(a.X, b.X)), 0);
                double dy = Math.Max(Math.Max(Math.Min(a.Y, b.Y) - y, y - Math.Max(a.Y, b.Y)), 0);
                nearest = Math.Min(nearest, Math.Max(dx, dy));
            }
        }

        return nearest;
    }

    private static void AssertPositions(IEnumerable<Vector3> actual, Vector3[] expected)
    {
        Vector3[] distinct = [.. actual.Distinct()];
        Assert.That(distinct, Has.Length.EqualTo(expected.Length), "The number of places the bevels' vertices lie at");
        foreach (Vector3 position in expected)
        {
            Assert.That(
                distinct,
                Has.Some.Matches<Vector3>(p => Vector3.Distance(p, position) < 1e-5f),
                $"A vertex of the bevels at {position}"
            );
        }
    }

    // Asserts that every triangle of the bevels of a rectangle from the origin has, at all its corners, the normal
    // of the chamfer on the side nearest its middle, and returns the number of triangles.
    private static int AssertTheNormalsOfTheNearestSide(ExtrusionMeshPart faces, float size, Vector2 extent)
    {
        int count = 0;
        foreach ((Vertex3D a, Vertex3D b, Vertex3D c) in ExtrusionMeshBuilderTests.Triangles(faces))
        {
            Vector3 middle = (a.Position + b.Position + c.Position) / 3;
            (float Distance, Vector2 Normal)[] sides =
            [
                (middle.X, new(-1, 0)),
                (extent.X - middle.X, new(1, 0)),
                (middle.Y, new(0, -1)),
                (extent.Y - middle.Y, new(0, 1)),
            ];
            Vector2 outward = sides.MinBy(side => side.Distance).Normal;
            Vector3 expected = Vector3.Normalize(new Vector3(outward * Depth, middle.Z < 0 ? -size : size));
            foreach (Vertex3D vertex in new[] { a, b, c })
            {
                Assert.That(
                    Vector3.Distance(vertex.Normal, expected),
                    Is.LessThan(1e-5f),
                    $"The normal at {vertex.Position} of the slope around {middle}"
                );
            }

            count++;
        }

        return count;
    }

    private sealed record Solid(
        ExtrusionOutline Outline,
        ExtrusionBevel Bevel,
        ExtrusionMeshPart Faces,
        ExtrusionMeshPart Walls
    );
}
