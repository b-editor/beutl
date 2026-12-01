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

        Assert.That(outline.Rings.Select(ring => (ring.Count, ring.IsHole)),
            Is.EqualTo(new[] { (4, false), (4, true), (4, false) }));
        Assert.That(RingPoints(outline, 2).Select(p => (p.X, p.Y)),
            Is.EquivalentTo(new[] { (10f, 10f), (20f, 10f), (20f, 20f), (10f, 20f) }), "The island");
    }

    [TestCase("SquareWithHole", 1)]
    [TestCase("TwoHoles", 2)]
    [TestCase("HoleTouchingOuterAtVertex", 1)]
    [TestCase("HoleTouchingEverySide", 1)]
    public void HolesFollowTheirOuterRing(string name, int holes)
    {
        ExtrusionOutline outline = CreateOutline(Get(name));

        Assert.That(outline.Rings.Select(ring => ring.IsHole),
            Is.EqualTo(new[] { false }.Concat(Enumerable.Repeat(true, holes))));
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
        const float cx = 50, cy = 60, radius = 40;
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
        Vector2 p0 = new(0, 0), p1 = new(100, 200), p2 = new(200, 0);
        using var builder = new SKPathBuilder();
        builder.MoveTo(p0.X, p0.Y);
        if (weight == 1)
            builder.QuadTo(p1.X, p1.Y, p2.X, p2.Y);
        else
            builder.ConicTo(p1.X, p1.Y, p2.X, p2.Y, weight);
        using SKPath path = builder.Detach();

        AssertFlattenedOnto(path, t =>
        {
            float a = (1 - t) * (1 - t), b = 2 * weight * t * (1 - t), c = t * t;
            return (a * p0 + b * p1 + c * p2) / (a + b + c);
        });
    }

    [TestCase(60, -50, 140, 150)]
    [TestCase(100, 150, 100, -150)]
    [TestCase(200, 100, 0, 100)]
    public void Cubic_IsFlattenedOntoTheCurveWithinTheTolerance(float x1, float y1, float x2, float y2)
    {
        Vector2 p0 = new(0, 0), p1 = new(x1, y1), p2 = new(x2, y2), p3 = new(200, 0);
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
        Vector2 p0 = new(0, 0), p1 = new(60, -50), p2 = new(140, 150), p3 = new(200, 0);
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
            double t = i / 100_000.0, u = 1 - t;
            boundary.Add(new Vector2(
                (float)(u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X),
                (float)(u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y)));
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
    public void Create_ReturnsNull_WhenSimplifyFails()
    {
        using SKPath path = Get("SquareWithHole").Create();
        bool called = false;

        ExtrusionOutline? outline = ExtrusionOutline.Create(path, Tolerance, _ =>
        {
            called = true;
            return null;
        });

        Assert.That(called, Is.True);
        Assert.That(outline, Is.Null);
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
            Vector2 centroid = (outline.Points[triangles[i]] + outline.Points[triangles[i + 1]] + outline.Points[triangles[i + 2]]) / 3;
            Assert.That(cross, Is.Negative, $"Triangle {i / 3} runs counter-clockwise and has an area.");
            Assert.That(path.Contains(centroid.X, centroid.Y), Is.True, $"The centroid of triangle {i / 3}, {centroid}, is filled.");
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
            Assert.That(Math.Sign(Shoelace(points)), Is.EqualTo(ring.IsHole ? 1 : -1),
                "Outer rings run counter-clockwise on the canvas and holes clockwise.");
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
                Assert.That(DistanceToCurve(middle), Is.LessThanOrEqualTo(Tolerance + 1e-4), $"The middle of segment {i}");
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

            double lo = Math.Max(0, (nearest - 1.0) / samples), hi = Math.Min(1, (nearest + 1.0) / samples);
            for (int i = 0; i < 60; i++)
            {
                double m1 = lo + (hi - lo) * 0.382, m2 = lo + (hi - lo) * 0.618;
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
