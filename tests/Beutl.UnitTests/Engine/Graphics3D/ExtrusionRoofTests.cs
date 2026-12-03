using System.Numerics;
using Beutl.Graphics3D.Meshes;
using SkiaSharp;
using static Beutl.UnitTests.Engine.Graphics3D.ExtrusionTestShapes;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public class ExtrusionRoofTests
{
    // The sides of a strip 40 x 4 meet along its middle before an offset of 5: the corners of each end run
    // together 2 inside it, and a ridge joins the two points.
    [Test]
    public void AStrip_HasANodeAtEachEndOfItsRidge()
    {
        ExtrusionRoof roof = CreateRoof(Polygon(SKPathFillType.Winding, Square(0, 0, 40, 4)), 5, out ExtrusionOutline outline);

        (Vector2 From, Vector2 To)[] arcs = Arcs(roof, outline);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Places(roof.Nodes.Select(n => n.Position)), Is.EquivalentTo(new Vector2[] { new(2, 2), new(38, 2) }));
            Assert.That(roof.Nodes.Select(n => n.Height), Has.All.EqualTo(2).Within(1e-6));
            Assert.That(roof.Tops, Is.Empty, "Nothing of the strip lies 5 inside it.");
            foreach ((Vector2 corner, Vector2 node) in new (Vector2, Vector2)[]
                { (new(0, 0), new(2, 2)), (new(0, 4), new(2, 2)), (new(40, 0), new(38, 2)), (new(40, 4), new(38, 2)), (new(2, 2), new(38, 2)) })
            {
                Assert.That(arcs, Has.Some.Matches<(Vector2 From, Vector2 To)>(arc => Joins(arc, corner, node)), $"An arc between {corner} and {node}");
            }
        }
    }

    // A rectangle 40 x 20 is wider than twice an offset of 5, so its corners reach the offset without meeting.
    [Test]
    public void ARectangleWiderThanTwiceTheSize_HasOnlyItsCornersPathsToTheOffset()
    {
        ExtrusionRoof roof = CreateRoof(Polygon(SKPathFillType.Winding, Square(0, 0, 40, 20)), 5, out ExtrusionOutline outline);

        (Vector2 From, Vector2 To)[] arcs = Arcs(roof, outline);
        Vector2[] offset = [new(5, 5), new(35, 5), new(35, 15), new(5, 15)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(roof.Nodes, Is.Empty);
            Assert.That(Places(roof.Tops), Is.EquivalentTo(offset));
            Vector2[] corners = [new(0, 0), new(40, 0), new(40, 20), new(0, 20)];
            for (int i = 0; i < 4; i++)
            {
                Assert.That(arcs, Has.Some.Matches<(Vector2 From, Vector2 To)>(arc => Joins(arc, corners[i], offset[i])), $"The path of the corner {corners[i]}");
                Assert.That(arcs, Has.Some.Matches<(Vector2 From, Vector2 To)>(arc => Joins(arc, offset[i], offset[(i + 1) % 4])),
                    $"The offset's side from {offset[i]}");
            }
        }
    }

    // The four concave corners of the plus run toward its middle along the lines that halve them and meet there
    // when the offset is half an arm's thickness, which is nearer than the corners themselves are.
    [Test]
    public void APlus_MeetsAtItsMiddle_AtHalfTheThicknessOfAnArm()
    {
        ExtrusionRoof roof = CreateRoof(Plus(), 3, out ExtrusionOutline outline);

        (Vector2 From, Vector2 To)[] arcs = Arcs(roof, outline);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Places(roof.Nodes.Select(n => n.Position)),
                Is.EquivalentTo(new Vector2[] { new(6, 6), new(6, 2), new(10, 6), new(6, 10), new(2, 6) }));
            Assert.That(roof.Nodes.Select(n => n.Height), Has.All.EqualTo(2).Within(1e-6));
            foreach (Vector2 corner in new Vector2[] { new(4, 4), new(8, 4), new(8, 8), new(4, 8) })
                Assert.That(arcs, Has.Some.Matches<(Vector2 From, Vector2 To)>(arc => Joins(arc, corner, new Vector2(6, 6))), $"The crease from {corner}");
        }
    }

    // The corner of a notch runs down the square five times as fast as the square's sides close in, and into the
    // offset of the side across from it long after it set out. By then it has looked ahead for edges more than
    // once: the first look reaches a part of the way.
    [Test]
    public void ANotchsCorner_PartsTheSideAcrossFromIt_FarFromWhereItSetOut()
    {
        (float X, float Y)[] notched = [(0, 0), (38, 0), (40, 10), (42, 0), (80, 0), (80, 80), (0, 80)];
        ExtrusionRoof roof = CreateRoof(Polygon(SKPathFillType.Winding, notched), 12, out _);

        // The corner moves by one over the sine of half the notch's angle for each unit of offset, from 10 down,
        // and the side at 80 comes up by one.
        double speed = Math.Sqrt(104) / 2;
        double height = 70 / (speed + 1);
        var place = new Vector2(40, (float)(80 - height));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(height, Is.EqualTo(11.477).Within(1e-3), "Just before the full size.");
            Assert.That(
                roof.Nodes,
                Has.Some.Matches<ExtrusionRoof.Node>(node => Vector2.Distance(node.Position, place) < 1e-2f && Math.Abs(node.Height - height) < 1e-3),
                $"A node at {place}, {height} high");
        }
    }

    [Test]
    public void WithoutASizeOrARing_ThereIsNoRoof()
    {
        using SKPath path = Polygon(SKPathFillType.Winding, Square(0, 0, 40, 4));
        ExtrusionOutline outline = ExtrusionOutline.Create(path)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExtrusionRoof.Create(outline, [true], 0), Is.Null);
            Assert.That(ExtrusionRoof.Create(outline, [true], float.NaN), Is.Null);
            Assert.That(ExtrusionRoof.Create(outline, [false], 5), Is.Null);
        }
    }

    // No point is reached sooner than the outline lies from it, whatever the shape. A node that claimed otherwise
    // is marked as not to be used, and text must leave few of those.
    [Test]
    public void OnText_NoNodeIsHigherThanTheOutlineLiesFromIt()
    {
        const float size = 3;
        ExtrusionRoof roof = CreateRoof(ExtrusionMeshBuilderTests.TextPath("永遠の春 Beutl", Beutl.Media.FontWeight.Regular), size, out ExtrusionOutline outline);

        int unusable = 0;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(roof.Nodes, Has.Count.GreaterThan(100), "The strokes are narrower than twice the size.");
            foreach (ExtrusionRoof.Node node in roof.Nodes)
            {
                if (double.IsNaN(node.Height))
                {
                    unusable++;
                    continue;
                }

                Assert.That(node.Height, Is.InRange(0, size));
                Assert.That(node.Height, Is.LessThanOrEqualTo(Distance(outline, node.Position) + (size * 0.021)), $"The node at {node.Position}");
            }

            Assert.That(unusable, Is.LessThanOrEqualTo(roof.Nodes.Count / 50), "Nodes that cannot be used");
        }
    }

    private static ExtrusionRoof CreateRoof(SKPath path, float size, out ExtrusionOutline outline)
    {
        using (path)
        {
            outline = ExtrusionOutline.Create(path)!;
            var selected = new bool[outline.Rings.Length];
            Array.Fill(selected, true);
            ExtrusionRoof? roof = ExtrusionRoof.Create(outline, selected, size);
            Assert.That(roof, Is.Not.Null);
            return roof!;
        }
    }

    // The places the points lie at: several events can happen at one place within rounding.
    private static Vector2[] Places(IEnumerable<Vector2> points)
    {
        return [.. points.Select(p => new Vector2(MathF.Round(p.X, 3), MathF.Round(p.Y, 3))).Distinct()];
    }

    private static (Vector2 From, Vector2 To)[] Arcs(ExtrusionRoof roof, ExtrusionOutline outline)
    {
        return [.. roof.Arcs.Select(arc => (PlaceOf(arc.From), PlaceOf(arc.To)))];

        Vector2 PlaceOf(ExtrusionRoof.End end) => end.Kind switch
        {
            ExtrusionRoof.EndKind.OutlinePoint => outline.Points[end.Index],
            ExtrusionRoof.EndKind.Node => roof.Nodes[end.Index].Position,
            _ => roof.Tops[end.Index],
        };
    }

    private static bool Joins((Vector2 From, Vector2 To) arc, Vector2 a, Vector2 b)
    {
        return (Vector2.Distance(arc.From, a) < 1e-3f && Vector2.Distance(arc.To, b) < 1e-3f)
            || (Vector2.Distance(arc.From, b) < 1e-3f && Vector2.Distance(arc.To, a) < 1e-3f);
    }

    private static double Distance(ExtrusionOutline outline, Vector2 point)
    {
        double nearest = double.PositiveInfinity;
        foreach (ExtrusionRing ring in outline.Rings)
        {
            for (int i = 0; i < ring.Count; i++)
            {
                Vector2 a = outline.Points[ring.Start + i];
                Vector2 edge = outline.Points[ring.Start + ((i + 1) % ring.Count)] - a;
                float along = Math.Clamp(Vector2.Dot(point - a, edge) / edge.LengthSquared(), 0, 1);
                nearest = Math.Min(nearest, Vector2.Distance(point, a + (edge * along)));
            }
        }

        return nearest;
    }
}
