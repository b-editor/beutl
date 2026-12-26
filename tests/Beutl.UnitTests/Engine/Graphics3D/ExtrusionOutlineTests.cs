using System.Numerics;
using Beutl.Graphics3D.Meshes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;
using static Beutl.UnitTests.Engine.Graphics3D.ExtrusionTestShapes;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public class ExtrusionOutlineTests
{
    private const float Tolerance = ExtrusionOutline.DefaultTolerance;

    // How far a path operation moves a point at most: a few thousandths of a unit at these coordinates.
    private const double Rounding = 5e-3;

    [Test]
    public void EdgesOfALongRing_DoNotShareHashCodes()
    {
        const int Count = 20_000;
        IEnumerable<ExtrusionEdge> ring = Enumerable.Range(0, Count).Select(i => new ExtrusionEdge(i, (i + 1) % Count));

        int hashCodes = ring.SelectMany(edge => new[] { edge, edge.Reversed })
            .Select(edge => edge.GetHashCode())
            .Distinct()
            .Count();

        // The tables of edges take time quadratic in the ring when its edges share their hash codes.
        Assert.That(hashCodes, Is.GreaterThan(2 * Count * 9 / 10));
    }

    [TestCaseSource(typeof(ExtrusionTestShapes), nameof(All))]
    public void TrianglesCoverExactlyTheFilledArea(Shape shape)
    {
        using SKPath path = shape.Create();
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        Assert.That(outline, Is.Not.Null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TriangleArea(outline), Is.EqualTo(shape.Area).Within(1e-9 * shape.Area));
            AssertTriangles(outline, path);
            AssertRings(outline);
            SKRect bounds = path.TightBounds;
            Assert.That(outline.Bounds.Left, Is.EqualTo(bounds.Left));
            Assert.That(outline.Bounds.Top, Is.EqualTo(bounds.Top));
            Assert.That(outline.Bounds.Right, Is.EqualTo(bounds.Right));
            Assert.That(outline.Bounds.Bottom, Is.EqualTo(bounds.Bottom));
        }
    }

    [Test]
    public void RingsNestedInsideEachOther_AlternateBetweenFilledAndHoles()
    {
        ExtrusionOutline outline = CreateOutline(Get("IslandInsideHole"));

        Assert.That(
            outline.Rings.Select(ring => (ring.Count, ring.IsHole)),
            Is.EqualTo(new[] { (4, false), (4, true), (4, false) })
        );
        Assert.That(
            RingPoints(outline, 2).Select(p => (p.X, p.Y)),
            Is.EquivalentTo(new[] { (10f, 10f), (20f, 10f), (20f, 20f), (10f, 20f) }),
            "The island"
        );
    }

    [TestCase("SquareWithHole", 1)]
    [TestCase("TwoHoles", 2)]
    [TestCase("HoleTouchingOuterAtVertex", 1)]
    public void HolesFollowTheirOuterRing(string name, int holes)
    {
        ExtrusionOutline outline = CreateOutline(Get(name));

        Assert.That(
            outline.Rings.Select(ring => ring.IsHole),
            Is.EqualTo(new[] { false }.Concat(Enumerable.Repeat(true, holes)))
        );
    }

    [Test]
    public void Text_TrianglesCoverTheAreaTheTextPaints()
    {
        _ = TypefaceProvider.Typeface();
        using var text = new FormattedText(TestFonts.Manager)
        {
            Text = "B8 日本",
            Font = new FontFamily("Noto Sans JP"),
            Size = 72,
        };
        SKPath path = text.GetFillPath();

        ExtrusionOutline? outline = ExtrusionOutline.Create(path);

        Assert.That(outline, Is.Not.Null);
        using SKPath flattened = FlattenedPath(path);
        using (Assert.EnterMultipleScope())
        {
            // B, 8 and 日 have two counters each.
            Assert.That(outline!.Rings.Count(ring => ring.IsHole), Is.EqualTo(6));
            Assert.That(TriangleArea(outline), Is.EqualTo(RasterArea(path)).Within(1).Percent);
            AssertTriangles(outline, flattened);
            AssertRings(outline);
        }
    }

    [Test]
    public void Circle_IsFlattenedOntoTheCircleWithinTheTolerance()
    {
        const float cx = 50,
            cy = 60,
            radius = 40;
        using var builder = new SKPathBuilder();
        builder.AddCircle(cx, cy, radius);
        using SKPath path = builder.Detach();

        List<Vector2[]> contours = ExtrusionOutline.Flatten(path, Tolerance);

        Assert.That(contours, Has.Count.EqualTo(1));
        Vector2[] points = contours[0];
        var center = new Vector2(cx, cy);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(points.Select(p => Vector2.Distance(p, center)), Has.All.EqualTo(radius).Within(1e-4));
            for (int i = 0; i < points.Length; i++)
            {
                Vector2 middle = (points[i] + points[(i + 1) % points.Length]) / 2;
                Assert.That(radius - Vector2.Distance(middle, center), Is.LessThanOrEqualTo(Tolerance + 1e-4));
            }

            // A polyline within 0.1 of a circle of radius 40 needs at least 45 points.
            Assert.That(points, Has.Length.InRange(45, 128));
        }

        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        double exact = Math.PI * radius * radius;
        Assert.That(TriangleArea(outline), Is.InRange(exact - 2 * Math.PI * radius * Tolerance, exact));
    }

    [TestCase(1f)]
    [TestCase(0.25f)]
    [TestCase(3f)]
    public void QuadOrConic_IsFlattenedOntoTheCurveWithinTheTolerance(float weight)
    {
        Vector2 p0 = new(0, 0),
            p1 = new(100, 200),
            p2 = new(200, 0);
        using var builder = new SKPathBuilder();
        builder.MoveTo(p0.X, p0.Y);
        if (weight == 1)
            builder.QuadTo(p1.X, p1.Y, p2.X, p2.Y);
        else
            builder.ConicTo(p1.X, p1.Y, p2.X, p2.Y, weight);
        using SKPath path = builder.Detach();

        AssertFlattenedOnto(path, t =>
        {
            float a = (1 - t) * (1 - t),
                b = 2 * weight * t * (1 - t),
                c = t * t;
            return (a * p0 + b * p1 + c * p2) / (a + b + c);
        });
    }

    [TestCase(60, -50, 140, 150)]
    [TestCase(100, 150, 100, -150)]
    [TestCase(200, 100, 0, 100)]
    public void Cubic_IsFlattenedOntoTheCurveWithinTheTolerance(float x1, float y1, float x2, float y2)
    {
        Vector2 p0 = new(0, 0),
            p1 = new(x1, y1),
            p2 = new(x2, y2),
            p3 = new(200, 0);
        using var builder = new SKPathBuilder();
        builder.MoveTo(p0.X, p0.Y);
        builder.CubicTo(p1.X, p1.Y, p2.X, p2.Y, p3.X, p3.Y);
        using SKPath path = builder.Detach();

        AssertFlattenedOnto(path, t =>
        {
            float u = 1 - t;
            return u * u * u * p0 + 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t * p3;
        });
    }

    [Test]
    public void CubicShape_FillsCloseToItsExactArea()
    {
        Vector2 p0 = new(0, 0),
            p1 = new(60, -50),
            p2 = new(140, 150),
            p3 = new(200, 0);
        using var builder = new SKPathBuilder();
        builder.MoveTo(p0.X, p0.Y);
        builder.CubicTo(p1.X, p1.Y, p2.X, p2.Y, p3.X, p3.Y);
        builder.LineTo(200, 100);
        builder.LineTo(0, 100);
        builder.Close();
        using SKPath path = builder.Detach();

        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;

        // The shoelace area of the boundary sampled finely enough to be exact here.
        var boundary = new List<Vector2>();
        for (int i = 0; i <= 100_000; i++)
        {
            double t = i / 100_000.0,
                u = 1 - t;
            boundary.Add(
                new Vector2(
                    (float)(u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X),
                    (float)(u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y)
                )
            );
        }

        boundary.Add(new Vector2(200, 100));
        boundary.Add(new Vector2(0, 100));
        double exact = Math.Abs(Shoelace(boundary)) / 2;
        double curveLength = 0;
        for (int i = 1; i <= 100_000; i++)
            curveLength += Vector2.Distance(boundary[i - 1], boundary[i]);

        Assert.That(TriangleArea(outline), Is.EqualTo(exact).Within(curveLength * Tolerance));
    }

    [Test]
    public void Create_ReturnsNull_WhenThePathFillsNothing()
    {
        using var empty = new SKPath();
        using SKPath line = Polygon(SKPathFillType.Winding, [(0, 0), (10, 0)]);
        using SKPath collinear = Polygon(SKPathFillType.Winding, [(0, 0), (10, 0), (20, 0)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExtrusionOutline.Create(empty), Is.Null);
            Assert.That(ExtrusionOutline.Create(line), Is.Null);
            Assert.That(ExtrusionOutline.Create(collinear), Is.Null);
        }
    }

    [Test]
    public void OpenContour_IsClosedAsFillingDoes()
    {
        using var builder = new SKPathBuilder();
        builder.MoveTo(0, 0);
        builder.LineTo(10, 0);
        builder.LineTo(10, 10);
        using SKPath path = builder.Detach();

        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;

        Assert.That(TriangleArea(outline), Is.EqualTo(50));
    }

    private static IEnumerable<TestCaseData> BevelCases()
    {
        yield return Case("Rectangle", () => Polygon(SKPathFillType.Winding, Square(0, 0, 100, 60)), 5);
        yield return Case("Circle", () => Circle(50, 60, 40), 5);
        yield return Case("CircleWithAHole", CircleWithAHole, 5);
        yield return Case("BlockWithAnArmNarrowerThanTwiceTheSize", BlockWithThinArm, 5);
        yield return Case("HoleWhoseBevelMeetsTheEdges", SquareWithHoleNearItsEdge, 5);
        yield return Case("ConcaveL", Get("ConcaveL").Create, 1);
        yield return Case("IslandInsideHole", Get("IslandInsideHole").Create, 1.4f);
        yield return Case("BoldText", () => TextPath(FontWeight.Bold), 1.5f);
        yield return Case("BoldTextBy3", () => TextPath(FontWeight.Bold), 3);
        yield return Case("TextWithStrokesNarrowerThanTwiceTheSize", () => TextPath(FontWeight.Regular), 3);
        // Sizes beyond the strokes' width but within the glyphs' extent, which the stroker is still given.
        yield return Case("BoldTextBy10", () => TextPath(FontWeight.Bold), 10);
        yield return Case("BoldTextBy20", () => TextPath(FontWeight.Bold), 20);
        yield return Case("PlateWithASlotAndAHole", PlateWithASlotAndAHole, 16);

        static TestCaseData Case(string name, Func<SKPath> create, float size) =>
            new TestCaseData(create, size).SetArgDisplayNames(name);
    }

    // Skia does not resolve the stroke along the slot: it takes the same stroke in pieces.
    [Test]
    public void Bevel_WhereTheStrokeAlongAHoleDoesNotResolve_LeavesTheFlatFace()
    {
        using SKPath path = PlateWithASlotAndAHole();

        ExtrusionBevel bevel = ExtrusionBevel.Create(ExtrusionOutline.Create(path)!, 16)!;

        // The plate is 180 by 180, the slot 40.5 by 8.1 with round ends, and the hole 10.5 across.
        double slot = ((72.5 - 40.1) * 40.1) + (Math.PI * 20.05 * 20.05);
        double hole = Math.PI * 21.25 * 21.25;
        Assert.That(bevel.Inner, Is.Not.Null);
        Assert.That(TriangleArea(bevel.Inner!), Is.EqualTo((148 * 148) - slot - hole).Within(1).Percent);
    }

    // Resolved in one operation, the strokes along all the rings of the plate leave out parts of them. The flat face
    // then touches the outline, and there is no bevel.
    [Test]
    public void Bevel_OnAPlateWithManyHoles_IsBuilt()
    {
        using SKPath path = PlateWithTextCutOut();
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;

        ExtrusionBevel? bevel = ExtrusionBevel.Create(outline, 1);

        Assert.That(bevel?.Inner, Is.Not.Null);
        double area = TriangleArea(outline);
        double perimeter = RingEdges(outline).Sum(edge => Vector2.Distance(edge.Item1, edge.Item2));
        // The band is about as wide as the bevel along every ring.
        Assert.That(TriangleArea(bevel!.Band), Is.EqualTo(perimeter).Within(5).Percent);
        Assert.That(TriangleArea(bevel.Band) + TriangleArea(bevel.Inner!), Is.EqualTo(area).Within(1e-6 * area));
    }

    private static SKPath CircleWithAHole()
    {
        using var builder = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        builder.AddCircle(50, 60, 40);
        builder.AddCircle(50, 60, 20);
        return builder.Detach();
    }

    private static SKPath PlateWithTextCutOut()
    {
        using SKPath text = TextPath(FontWeight.Regular, "吾輩は猫である。名前はまだ無い。どこで生れたかとん");
        SKRect plate = text.TightBounds;
        plate.Inflate(40, 40);
        using var builder = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        builder.AddRect(plate);
        builder.AddPath(text);
        return builder.Detach();
    }

    private static SKPath PlateWithASlotAndAHole()
    {
        SKPath path = SKPath.ParseSvgPathData(
            "M160,-20 L-20,-20 -20,160 160,160Z"
                + " M32.4,50.1 L32.9,49.1 33.5,48.4 34.3,48.2 70.8,48.2 71.5,48.4 72.2,49.1 72.6,50.1 72.8,51.2 72.8,53.2"
                + " 72.6,54.4 72.2,55.4 71.5,56 70.8,56.3 34.3,56.3 33.5,56 32.9,55.4 32.4,54.4 32.3,53.2 32.3,51.2Z"
                + " M87.9,86.8 L87.4,87.7 86.7,88.5 85.9,89.1 85,89.6 84,89.9 83,90 82,89.9 81,89.6 80.1,89.1 79.3,88.5"
                + " 78.7,87.7 78.2,86.8 77.9,85.8 77.8,84.8 77.9,83.8 78.2,82.8 78.7,81.9 79.3,81.1 80.1,80.4 81,79.9"
                + " 82,79.6 83,79.5 84,79.6 85,79.9 85.9,80.4 86.7,81.1 87.4,81.9 87.9,82.8 88.2,83.8 88.3,84.8 88.2,85.8Z"
        )!;
        path.FillType = SKPathFillType.EvenOdd;
        return path;
    }

    private static SKPath TextPath(FontWeight weight, string content = "B8 日本")
    {
        _ = TypefaceProvider.Typeface();
        using var text = new FormattedText(TestFonts.Manager)
        {
            Text = content,
            Font = new FontFamily("Noto Sans JP"),
            Size = 72,
            Weight = weight,
        };
        return new SKPath(text.GetFillPath());
    }

    // The flat face a bevel leaves lies its size inside the outline, and four times that at most where a sharp
    // concave corner keeps the face's corner sharp. The band takes the rest of the outline's area, on the rings of
    // the two outlines as they are.
    [TestCaseSource(nameof(BevelCases))]
    public void Bevel_LeavesAFlatFaceItsSizeInsideTheOutline_AndABandOnTheRingsOfBoth(Func<SKPath> create, float size)
    {
        using SKPath path = create();
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;

        ExtrusionBevel? bevel = ExtrusionBevel.Create(outline, size);

        Assert.That(bevel, Is.Not.Null);
        ExtrusionOutline? inner = bevel!.Inner;
        ExtrusionOutline band = bevel.Band;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bevel.Size, Is.EqualTo(size));
            if (inner != null)
            {
                foreach (Vector2 point in inner.Points)
                    Assert.That(
                        DistanceToRings(point, outline),
                        Is.InRange(size - Rounding, (4 * size) + Rounding),
                        $"{point} of the flat face"
                    );

                for (int i = 0; i < inner.Triangles.Length; i += 3)
                {
                    Vector2 middle =
                        (
                            inner.Points[inner.Triangles[i]]
                            + inner.Points[inner.Triangles[i + 1]]
                            + inner.Points[inner.Triangles[i + 2]]
                        ) / 3;
                    Assert.That(
                        DistanceToRings(middle, outline),
                        Is.GreaterThan(size - Rounding),
                        $"{middle} inside the flat face"
                    );
                }
            }

            Assert.That(
                RingEdges(band),
                Is.EquivalentTo(inner == null ? RingEdges(outline) : RingEdges(outline).Concat(RingEdges(inner))),
                "The band's rings are the rings of the two outlines, edge for edge."
            );
            Assert.That(bevel.BandRingsAreInner, Has.Length.EqualTo(band.Rings.Length));
            var innerPoints = new HashSet<Vector2>(inner?.Points ?? []);
            for (int r = 0; r < band.Rings.Length; r++)
            {
                Assert.That(
                    RingPoints(band, r).Select(innerPoints.Contains),
                    Has.All.EqualTo(bevel.BandRingsAreInner[r]),
                    $"Ring {r} of the band belongs to one outline."
                );
            }

            Assert.That(band.Bounds, Is.EqualTo(outline.Bounds));
            double area = TriangleArea(outline);
            Assert.That(
                TriangleArea(band) + (inner == null ? 0 : TriangleArea(inner)),
                Is.EqualTo(area).Within(1e-6 * area),
                "The band and the flat face cover the outline's area once."
            );
            for (int i = 0; i < band.Triangles.Length; i += 3)
                Assert.That(
                    Cross(band, i),
                    Is.Negative,
                    $"Triangle {i / 3} of the band runs counter-clockwise and has an area."
                );
        }
    }

    // Earcut alone clips ears off a curve's points until one would hold a point of the other outline, which leaves
    // triangles on one outline reaching across the band: a ledge where the bevel should slope. Where a part of the
    // band gets a roof, a point of the roof inside the band joins a triangle's corners on one outline as well, and a
    // sliver too thin to show is no ledge.
    [TestCase("Circle", 5f)]
    [TestCase("CircleWithAHole", 5f)]
    [TestCase("BoldText", 1.5f)]
    [TestCase("BoldText", 3f)]
    public void Bevel_OnCurves_JoinsTheTwoOutlinesInEveryTriangleOfTheBand(string name, float size)
    {
        using SKPath path = name switch
        {
            "Circle" => Circle(50, 60, 40),
            "CircleWithAHole" => CircleWithAHole(),
            _ => TextPath(FontWeight.Bold),
        };
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;

        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, size)!;

        Assert.That(bevel.Inner, Is.Not.Null);
        var innerPoints = new HashSet<Vector2>(bevel.Inner!.Points);
        var outerPoints = new HashSet<Vector2>(outline.Points);
        ExtrusionOutline band = bevel.Band;
        int onOneOutline = 0;
        for (int i = 0; i < band.Triangles.Length; i += 3)
        {
            int inner = Enumerable.Range(i, 3).Count(k => innerPoints.Contains(band.Points[band.Triangles[k]]));
            int outer = Enumerable.Range(i, 3).Count(k => outerPoints.Contains(band.Points[band.Triangles[k]]));
            if ((inner == 3 || outer == 3) && Math.Abs(Cross(band, i)) > 1e-3)
                onOneOutline++;
        }

        Assert.That(onOneOutline, Is.Zero);
    }

    [Test]
    public void Bevel_WhereTheOutlineIsNarrowerThanTwiceTheSize_HasNoFlatFaceThere()
    {
        using SKPath path = BlockWithThinArm();
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;

        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, 5)!;

        // The block covers (0, 0) to (40, 40), and the arm, 4 thick, x from 40 to 80.
        using (Assert.EnterMultipleScope())
        {
            // The block's own flat face, with a point a float off its right side where the arm's crease ends.
            Assert.That(
                bevel.Inner!.Points.Select(p => (p.X, p.Y)),
                Is.SupersetOf(new[] { (5f, 5f), (35f, 5f), (35f, 35f), (5f, 35f) })
            );
            Assert.That(
                bevel.Inner.Points.Where(p => !IsOnSquare(p, 5, 35)),
                Is.Empty,
                "No point of the flat face lies off the block's."
            );
            Assert.That(bevel.Band.Points.Count(p => p.X == 80), Is.EqualTo(2), "The band reaches the arm's end.");
        }
    }

    // Whether the point lies on the sides of the square from (low, low) to (high, high), within a few floats.
    internal static bool IsOnSquare(Vector2 point, float low, float high)
    {
        const float Near = 1e-4f;
        bool across = point.X > low - Near && point.X < high + Near,
            down = point.Y > low - Near && point.Y < high + Near;
        return (across && (Math.Abs(point.Y - low) < Near || Math.Abs(point.Y - high) < Near))
            || (down && (Math.Abs(point.X - low) < Near || Math.Abs(point.X - high) < Near));
    }

    // The hole lies 4 from the left side, so what the bevels of 5 leave is one ring around the hole's three other
    // sides, without a hole of its own.
    [Test]
    public void Bevel_AroundAHoleNearAnEdge_LeavesAFlatFaceOpenTowardThatEdge()
    {
        using SKPath path = SquareWithHoleNearItsEdge();
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;

        ExtrusionBevel bevel = ExtrusionBevel.Create(outline, 5)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bevel.Inner!.Rings.Select(ring => ring.IsHole), Is.EqualTo(new[] { false }));
            Assert.That(
                bevel.Inner.Points.Select(p => (p.X, p.Y)),
                Is.EquivalentTo(
                    new[] { (5f, 5f), (55f, 5f), (55f, 55f), (5f, 55f), (5f, 45f), (29f, 45f), (29f, 15f), (5f, 15f) }
                )
            );
            // The outline's two rings and the flat face's one all bound the same part of the band.
            Assert.That(bevel.Band.Rings.Select(ring => ring.IsHole), Is.EqualTo(new[] { false, true, true }));
            Assert.That(bevel.BandRingsAreInner.Count(isInner => isInner), Is.EqualTo(1));
        }
    }

    [TestCase(0f)]
    [TestCase(0.04f)]
    [TestCase(-5f)]
    [TestCase(float.NaN)]
    public void Bevel_BelowTheSmallestSize_IsNotBuilt(float size)
    {
        ExtrusionOutline outline = CreateOutline(Get("Square"));

        Assert.That(ExtrusionBevel.Create(outline, size), Is.Null);
        Assert.That(ExtrusionBevel.Create(outline, ExtrusionBevel.MinSize), Is.Not.Null);
    }

    // No point lies farther inside a shape than half its extent, so such a size never reaches the stroker. The
    // band's rings are the outline's, and the only points it has besides them are those where the bevels meet.
    [TestCase(5f)]
    [TestCase(1e30f)]
    [TestCase(float.MaxValue)]
    [TestCase(float.PositiveInfinity)]
    public void Bevel_LargerThanTheShape_LeavesNoFlatFace_AndItsBandHasTheOutlinesRings(float size)
    {
        ExtrusionOutline outline = CreateOutline(Get("SquareWithHole"));

        ExtrusionBevel? bevel = ExtrusionBevel.Create(outline, size);

        Assert.That(bevel, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bevel!.Inner, Is.Null);
            Assert.That(bevel.Band.Rings, Is.EqualTo(outline.Rings));
            Assert.That(bevel.Band.Points.AsSpan(0, outline.Points.Length).ToArray(), Is.EqualTo(outline.Points));
            Assert.That(bevel.BandRingsAreInner, Is.EqualTo(new[] { false, false }));
            // A size that is no number leaves the faces level, so the band is the outline itself.
            if (float.IsInfinity(size))
                Assert.That(bevel.Band, Is.SameAs(outline));
        }
    }

    [Test]
    public void CreateBand_ReturnsNull_WhenTheInnerOutlineSharesAPointWithTheOuter_OrDoesNotLieInsideIt()
    {
        ExtrusionOutline square = CreateOutline(Get("Square"));
        using SKPath insidePath = Polygon(SKPathFillType.Winding, Square(2, 2, 8, 8));
        using SKPath touchingPath = Polygon(SKPathFillType.Winding, [(0, 0), (8, 2), (8, 8), (2, 8)]);
        using SKPath aroundPath = Polygon(SKPathFillType.Winding, Square(-5, -5, 15, 15));
        using SKPath besidePath = Polygon(SKPathFillType.Winding, Square(20, 2, 26, 8));
        ExtrusionOutline inside = ExtrusionOutline.Create(insidePath)!;

        ExtrusionOutline? band = ExtrusionOutline.CreateBand(square, inside, out bool[] innerRings);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(band, Is.Not.Null);
            Assert.That(innerRings, Is.EqualTo(new[] { false, true }));
            Assert.That(TriangleArea(band!), Is.EqualTo(100 - 36));
            Assert.That(
                ExtrusionOutline.CreateBand(square, ExtrusionOutline.Create(touchingPath)!, out _),
                Is.Null,
                "A shared point"
            );
            Assert.That(
                ExtrusionOutline.CreateBand(square, ExtrusionOutline.Create(aroundPath)!, out _),
                Is.Null,
                "Around the outer outline"
            );
            Assert.That(
                ExtrusionOutline.CreateBand(square, ExtrusionOutline.Create(besidePath)!, out _),
                Is.Null,
                "Beside the outer outline"
            );
        }
    }

    private static double DistanceToRings(Vector2 point, ExtrusionOutline outline)
    {
        double distance = double.MaxValue;
        foreach (ExtrusionRing ring in outline.Rings)
        {
            for (int i = 0; i < ring.Count; i++)
            {
                distance = Math.Min(
                    distance,
                    DistanceToSegment(
                        point,
                        outline.Points[ring.Start + i],
                        outline.Points[ring.Start + ((i + 1) % ring.Count)]
                    )
                );
            }
        }

        return distance;
    }

    // Every ring edge by the positions of its ends, the lesser first.
    private static IEnumerable<(Vector2, Vector2)> RingEdges(ExtrusionOutline outline)
    {
        foreach (ExtrusionRing ring in outline.Rings)
        {
            for (int i = 0; i < ring.Count; i++)
            {
                Vector2 a = outline.Points[ring.Start + i];
                Vector2 b = outline.Points[ring.Start + ((i + 1) % ring.Count)];
                yield return (a.X, a.Y).CompareTo((b.X, b.Y)) <= 0 ? (a, b) : (b, a);
            }
        }
    }

    internal static double TriangleArea(ExtrusionOutline outline)
    {
        double area = 0;
        for (int i = 0; i < outline.Triangles.Length; i += 3)
            area += Math.Abs(Cross(outline, i)) / 2;
        return area;
    }

    internal static SKPath FlattenedPath(SKPath path)
    {
        using var builder = new SKPathBuilder { FillType = path.FillType };
        foreach (Vector2[] contour in ExtrusionOutline.Flatten(path, Tolerance))
        {
            builder.MoveTo(contour[0].X, contour[0].Y);
            for (int i = 1; i < contour.Length; i++)
                builder.LineTo(contour[i].X, contour[i].Y);
            builder.Close();
        }

        return builder.Detach();
    }

    // The area the path covers when Skia rasterizes it at 4x with antialiasing.
    internal static double RasterArea(SKPath path)
    {
        const int scale = 4;
        SKRect bounds = path.TightBounds;
        int width = (int)Math.Ceiling(bounds.Width * scale) + 4;
        int height = (int)Math.Ceiling(bounds.Height * scale) + 4;
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale(scale);
        surface.Canvas.Translate(-bounds.Left + 0.5f, -bounds.Top + 0.5f);
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Black };
        surface.Canvas.DrawPath(path, paint);
        using SKImage image = surface.Snapshot();
        using SKPixmap pixmap = image.PeekPixels();
        ReadOnlySpan<byte> pixels = pixmap.GetPixelSpan();
        double sum = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
                sum += pixels[y * pixmap.RowBytes + x];
        }

        return sum / 255 / (scale * scale);
    }

    // Twice the signed area of the triangle at index i: positive when it runs clockwise on the canvas.
    private static double Cross(ExtrusionOutline outline, int i)
    {
        Vector2 a = outline.Points[outline.Triangles[i]];
        Vector2 b = outline.Points[outline.Triangles[i + 1]];
        Vector2 c = outline.Points[outline.Triangles[i + 2]];
        return ((double)b.X - a.X) * ((double)c.Y - a.Y) - ((double)b.Y - a.Y) * ((double)c.X - a.X);
    }

    private static double Shoelace(IReadOnlyList<Vector2> points)
    {
        double sum = 0;
        for (int i = 0; i < points.Count; i++)
        {
            Vector2 p = points[i];
            Vector2 q = points[(i + 1) % points.Count];
            sum += (double)p.X * q.Y - (double)q.X * p.Y;
        }

        return sum;
    }

    private static Vector2[] RingPoints(ExtrusionOutline outline, int ring)
    {
        return outline.Points.AsSpan(outline.Rings[ring].Start, outline.Rings[ring].Count).ToArray();
    }

    private static void AssertTriangles(ExtrusionOutline outline, SKPath path)
    {
        int[] triangles = outline.Triangles;
        Assert.That(triangles, Is.Not.Empty);
        Assert.That(triangles.Length % 3, Is.Zero);
        Assert.That(triangles, Has.All.InRange(0, outline.Points.Length - 1));
        for (int i = 0; i < triangles.Length; i += 3)
        {
            double cross = Cross(outline, i);
            Vector2 centroid =
                (outline.Points[triangles[i]] + outline.Points[triangles[i + 1]] + outline.Points[triangles[i + 2]])
                / 3;
            Assert.That(cross, Is.Negative, $"Triangle {i / 3} runs counter-clockwise and has an area.");
            Assert.That(
                path.Contains(centroid.X, centroid.Y),
                Is.True,
                $"The centroid of triangle {i / 3}, {centroid}, is filled."
            );
        }
    }

    private static void AssertRings(ExtrusionOutline outline)
    {
        Assert.That(outline.Rings, Is.Not.Empty);
        Assert.That(outline.Rings[0].IsHole, Is.False, "An outer ring comes first.");
        Assert.That(outline.Rings.Sum(ring => ring.Count), Is.EqualTo(outline.Points.Length));
        foreach (ExtrusionRing ring in outline.Rings)
        {
            Vector2[] points = outline.Points.AsSpan(ring.Start, ring.Count).ToArray();
            Assert.That(points, Has.Length.GreaterThanOrEqualTo(3));
            Assert.That(
                Math.Sign(Shoelace(points)),
                Is.EqualTo(ring.IsHole ? 1 : -1),
                "Outer rings run counter-clockwise on the canvas and holes clockwise."
            );
        }
    }

    // Checks the one contour of the path, a curve from t = 0 to 1 followed by the line that closes it: every
    // point lies on the curve, no point of the curve is farther than the tolerance from the polyline, and no
    // point of the polyline is farther than the tolerance from the curve.
    private static void AssertFlattenedOnto(SKPath path, Func<float, Vector2> curve)
    {
        List<Vector2[]> contours = ExtrusionOutline.Flatten(path, Tolerance);
        Assert.That(contours, Has.Count.EqualTo(1));
        Vector2[] polyline = contours[0];
        Assert.That(polyline[0], Is.EqualTo(curve(0)));
        Assert.That(polyline[^1], Is.EqualTo(curve(1)));

        const int samples = 4000;
        var sampled = new Vector2[samples + 1];
        for (int i = 0; i <= samples; i++)
            sampled[i] = curve((float)i / samples);

        using (Assert.EnterMultipleScope())
        {
            foreach (Vector2 point in polyline)
                Assert.That(DistanceToCurve(point), Is.LessThan(1e-3), $"{point} lies on the curve.");

            for (int i = 0; i + 1 < polyline.Length; i++)
            {
                Vector2 middle = (polyline[i] + polyline[i + 1]) / 2;
                Assert.That(
                    DistanceToCurve(middle),
                    Is.LessThanOrEqualTo(Tolerance + 1e-4),
                    $"The middle of segment {i}"
                );
            }

            foreach (Vector2 point in sampled)
            {
                double distance = double.MaxValue;
                for (int i = 0; i + 1 < polyline.Length; i++)
                    distance = Math.Min(distance, DistanceToSegment(point, polyline[i], polyline[i + 1]));
                Assert.That(distance, Is.LessThanOrEqualTo(Tolerance + 1e-4), $"{point} on the curve");
            }
        }

        // The nearest sample, refined by a golden-section search around it.
        double DistanceToCurve(Vector2 point)
        {
            int nearest = 0;
            for (int i = 1; i <= samples; i++)
            {
                if (Vector2.DistanceSquared(sampled[i], point) < Vector2.DistanceSquared(sampled[nearest], point))
                    nearest = i;
            }

            double lo = Math.Max(0, (nearest - 1.0) / samples),
                hi = Math.Min(1, (nearest + 1.0) / samples);
            for (int i = 0; i < 60; i++)
            {
                double m1 = lo + (hi - lo) * 0.382,
                    m2 = lo + (hi - lo) * 0.618;
                if (Vector2.Distance(curve((float)m1), point) < Vector2.Distance(curve((float)m2), point))
                    hi = m2;
                else
                    lo = m1;
            }

            return Vector2.Distance(curve((float)((lo + hi) / 2)), point);
        }
    }

    private static double DistanceToSegment(Vector2 point, Vector2 a, Vector2 b)
    {
        Vector2 edge = b - a;
        float t = Math.Clamp(Vector2.Dot(point - a, edge) / edge.LengthSquared(), 0, 1);
        return Vector2.Distance(point, a + edge * t);
    }
}
