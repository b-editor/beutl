using Beutl.Graphics3D.Meshes;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

/// <summary>
/// Polygonal paths that the extrusion tests share, with the area each one fills. Their outlines need no
/// flattening, so the area is exact.
/// </summary>
public static class ExtrusionTestShapes
{
    private static readonly Shape[] s_shapes =
    [
        new("Square", 100, false, () => Polygon(SKPathFillType.Winding, Square(0, 0, 10, 10))),
        new("ConcaveL", 64, false, () => Polygon(SKPathFillType.Winding,
            [(0, 0), (10, 0), (10, 4), (4, 4), (4, 10), (0, 10)])),
        new("ConcaveC", 90, false, () => Polygon(SKPathFillType.Winding,
            [(0, 0), (12, 0), (12, 3), (3, 3), (3, 9), (12, 9), (12, 12), (0, 12)])),
        new("SquareWithHole", 800, false, () => Polygon(SKPathFillType.EvenOdd,
            Square(0, 0, 30, 30), Square(10, 10, 20, 20))),
        new("SquareWithReversedHoleUnderWinding", 800, false, () => Polygon(SKPathFillType.Winding,
            Square(0, 0, 30, 30), Square(10, 10, 20, 20, clockwise: false))),
        new("TwoHoles", 620, false, () => Polygon(SKPathFillType.EvenOdd,
            Square(0, 0, 30, 30), Square(5, 5, 12, 25), Square(18, 5, 25, 25))),
        new("IslandInsideHole", 600, false, () => Polygon(SKPathFillType.EvenOdd,
            Square(0, 0, 30, 30), Square(5, 5, 25, 25), Square(10, 10, 20, 20))),
        new("HoleTouchingOuterAtVertex", 92, true, () => Polygon(SKPathFillType.EvenOdd,
            Square(0, 0, 10, 10), [(5, 0), (7, 4), (3, 4)])),
        new("HoleTouchingEverySide", 50, true, () => Polygon(SKPathFillType.EvenOdd,
            Square(0, 0, 10, 10), [(5, 0), (10, 5), (5, 10), (0, 5)])),
        new("SquaresTouchingAtCorner", 200, true, () => Polygon(SKPathFillType.Winding,
            Square(0, 0, 10, 10), Square(10, 10, 20, 20))),
        new("CollinearAndDuplicatePoints", 100, false, () => Polygon(SKPathFillType.Winding,
            [(0, 0), (5, 0), (5, 0), (10, 0), (10, 5), (10, 10), (0, 10), (0, 10), (0, 5)])),
        new("OverlappingRectanglesUnderWinding", 700, false, () => Polygon(SKPathFillType.Winding,
            Square(0, 0, 20, 20), Square(10, 10, 30, 30))),
        new("OverlappingRectanglesUnderEvenOdd", 600, true, () => Polygon(SKPathFillType.EvenOdd,
            Square(0, 0, 20, 20), Square(10, 10, 30, 30))),
        new("SelfIntersectingBowTie", 50, true, () => Polygon(SKPathFillType.Winding,
            [(0, 0), (10, 10), (10, 0), (0, 10)])),
    ];

    public static IEnumerable<TestCaseData> All => s_shapes.Select(shape => new TestCaseData(shape).SetArgDisplayNames(shape.Name));

    public static Shape Get(string name) => s_shapes.Single(shape => shape.Name == name);

    public static SKPath Polygon(SKPathFillType fillType, params (float X, float Y)[][] contours)
    {
        using var builder = new SKPathBuilder { FillType = fillType };
        foreach ((float X, float Y)[] contour in contours)
        {
            builder.MoveTo(contour[0].X, contour[0].Y);
            for (int i = 1; i < contour.Length; i++)
                builder.LineTo(contour[i].X, contour[i].Y);
            builder.Close();
        }

        return builder.Detach();
    }

    public static (float X, float Y)[] Square(float left, float top, float right, float bottom, bool clockwise = true)
    {
        return clockwise
            ? [(left, top), (right, top), (right, bottom), (left, bottom)]
            : [(left, top), (left, bottom), (right, bottom), (right, top)];
    }

    internal static ExtrusionOutline CreateOutline(Shape shape)
    {
        using SKPath path = shape.Create();
        ExtrusionOutline? outline = ExtrusionOutline.Create(path);
        Assert.That(outline, Is.Not.Null, $"{shape.Name} fills an area.");
        return outline!;
    }

    /// <param name="Name">The test name.</param>
    /// <param name="Area">The area the path fills.</param>
    /// <param name="Pinched">
    /// Whether the filled area touches itself at a point, where the walls of the solid meet along a line.
    /// </param>
    /// <param name="Create">Creates the path.</param>
    public sealed record Shape(string Name, double Area, bool Pinched, Func<SKPath> Create)
    {
        public override string ToString() => Name;
    }
}
