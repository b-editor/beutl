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
        new("ConcaveL", 64, false, () =>
            Polygon(SKPathFillType.Winding, [(0, 0), (10, 0), (10, 4), (4, 4), (4, 10), (0, 10)])
        ),
        new("ConcaveC", 90, false, () =>
            Polygon(SKPathFillType.Winding, [(0, 0), (12, 0), (12, 3), (3, 3), (3, 9), (12, 9), (12, 12), (0, 12)])
        ),
        new("SquareWithHole", 800, false, () =>
            Polygon(SKPathFillType.EvenOdd, Square(0, 0, 30, 30), Square(10, 10, 20, 20))
        ),
        new("SquareWithReversedHoleUnderWinding", 800, false, () =>
            Polygon(SKPathFillType.Winding, Square(0, 0, 30, 30), Square(10, 10, 20, 20, clockwise: false))
        ),
        new("TwoHoles", 620, false, () =>
            Polygon(SKPathFillType.EvenOdd, Square(0, 0, 30, 30), Square(5, 5, 12, 25), Square(18, 5, 25, 25))
        ),
        new("IslandInsideHole", 600, false, () =>
            Polygon(SKPathFillType.EvenOdd, Square(0, 0, 30, 30), Square(5, 5, 25, 25), Square(10, 10, 20, 20))
        ),
        new("HoleTouchingOuterAtVertex", 92, true, () =>
            Polygon(SKPathFillType.EvenOdd, Square(0, 0, 10, 10), [(5, 0), (7, 4), (3, 4)])
        ),
        new("HoleTouchingEverySide", 50, true, () =>
            Polygon(SKPathFillType.EvenOdd, Square(0, 0, 10, 10), [(5, 0), (10, 5), (5, 10), (0, 5)])
        ),
        new("HolesTouchingAtCorner", 738, true, () =>
            Polygon(SKPathFillType.EvenOdd, Square(0, 0, 30, 30), Square(6, 6, 15, 15), Square(15, 15, 24, 24))
        ),
        new("SquaresTouchingAtCorner", 200, true, () =>
            Polygon(SKPathFillType.Winding, Square(0, 0, 10, 10), Square(10, 10, 20, 20))
        ),
        new("CollinearAndDuplicatePoints", 100, false, () =>
            Polygon(
                SKPathFillType.Winding,
                [(0, 0), (5, 0), (5, 0), (10, 0), (10, 5), (10, 10), (0, 10), (0, 10), (0, 5)]
            )
        ),
        new("OverlappingRectanglesUnderWinding", 700, false, () =>
            Polygon(SKPathFillType.Winding, Square(0, 0, 20, 20), Square(10, 10, 30, 30))
        ),
        new("OverlappingRectanglesUnderEvenOdd", 600, true, () =>
            Polygon(SKPathFillType.EvenOdd, Square(0, 0, 20, 20), Square(10, 10, 30, 30))
        ),
        new("SelfIntersectingBowTie", 50, true, () =>
            Polygon(SKPathFillType.Winding, [(0, 0), (10, 10), (10, 0), (0, 10)])
        ),
    ];

    public static IEnumerable<TestCaseData> All =>
        s_shapes.Select(shape => new TestCaseData(shape).SetArgDisplayNames(shape.Name));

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

    /// <summary>
    /// A block 40 x 40 with an arm 40 long and 4 thick on its right side, which a bevel of more than 2 leaves no
    /// flat face on.
    /// </summary>
    public static SKPath BlockWithThinArm()
    {
        return Polygon(
            SKPathFillType.Winding,
            [(0, 0), (40, 0), (40, 18), (80, 18), (80, 22), (40, 22), (40, 40), (0, 40)]
        );
    }

    /// <summary>
    /// A square 60 x 60 with a hole 20 x 20 that lies 4 from its left side, so the bevels of the hole and of that
    /// side meet when they are larger than 2.
    /// </summary>
    public static SKPath SquareWithHoleNearItsEdge()
    {
        return Polygon(SKPathFillType.EvenOdd, Square(0, 0, 60, 60), Square(4, 20, 24, 40));
    }

    /// <summary>
    /// A plus 12 x 12 whose four arms are 4 thick, which a bevel of more than 2 leaves no flat face on. The bevels
    /// of its four concave corners meet at its middle.
    /// </summary>
    public static SKPath Plus()
    {
        return Polygon(
            SKPathFillType.Winding,
            [(4, 0), (8, 0), (8, 4), (12, 4), (12, 8), (8, 8), (8, 12), (4, 12), (4, 8), (0, 8), (0, 4), (4, 4)]
        );
    }

    /// <summary>
    /// The ring between two circles about the same point.
    /// </summary>
    public static SKPath Ring(float x, float y, float outerRadius, float innerRadius)
    {
        using var builder = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        builder.AddCircle(x, y, outerRadius);
        builder.AddCircle(x, y, innerRadius);
        return builder.Detach();
    }

    public static SKPath Circle(float x, float y, float radius)
    {
        using var builder = new SKPathBuilder();
        builder.AddCircle(x, y, radius);
        return builder.Detach();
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
