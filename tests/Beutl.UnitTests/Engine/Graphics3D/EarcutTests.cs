using System.Text.Json;
using Beutl.Graphics3D.Meshes;

namespace Beutl.UnitTests.Engine.Graphics3D;

// The checks of mapbox/earcut v3.2.4's test/test.js, on its fixtures in Assets/Earcut (ISC, see LICENSE.txt there),
// so the port can be compared with upstream case by case.
[TestFixture]
public class EarcutTests
{
    [Test]
    public void Indices2D()
    {
        Assert.That(Earcut.Triangulate([10, 0, 0, 50, 60, 60, 70, 10]), Is.EqualTo(new[] { 1, 0, 3, 1, 3, 2 }));
    }

    [Test]
    public void Indices3D()
    {
        Assert.That(
            Earcut.Triangulate([10, 0, 0, 0, 50, 0, 60, 60, 0, 70, 10, 0], default, 3),
            Is.EqualTo(new[] { 1, 0, 3, 1, 3, 2 })
        );
    }

    [Test]
    public void Empty()
    {
        Assert.That(Earcut.Triangulate([]), Is.Empty);
    }

    [Test]
    public void InfiniteLoop()
    {
        Earcut.Triangulate([1, 2, 2, 2, 1, 2, 1, 1, 1, 2, 4, 1, 5, 1, 3, 2, 4, 2, 4, 1], [5]);
    }

    [Test]
    public void CollinearPolygonHasZeroDeviationDespiteShoelaceRoundoff()
    {
        double[] vertices = [0.1, 0.2, 1.3, 2.6, 2.5, 5.0, 3.7, 7.4]; // on the line y = 2x
        List<int> triangles = Earcut.Triangulate(vertices);

        Assert.That(triangles, Is.Empty);
        Assert.That(Earcut.Deviation(vertices, default, 2, triangles), Is.Zero);
    }

    // Regression for the hole-bridge block index (upstream issue #183).
    [TestCase(0)]
    [TestCase(90)]
    [TestCase(180)]
    [TestCase(270)]
    public void BlockIndexCollinear(int rotation)
    {
        const int N = 30;
        var outer = new List<double[]>();
        for (int x = 0; x <= N; x++)
            outer.Add([x, 0]);
        for (int y = 1; y <= N; y++)
            outer.Add([N, y]);
        for (int x = N - 1; x >= 0; x--)
            outer.Add([x, N]);
        for (int y = N - 1; y >= 1; y--)
            outer.Add([0, y]);
        List<double[]>[] rings = [outer, Rect(5, 5, 2, 4), Rect(2, 23, 1, 1)];

        (double[] data, int[] holes) = Flatten(Rotate(rings, rotation));
        List<int> triangles = Earcut.Triangulate(data, holes);

        Assert.That(Earcut.Deviation(data, holes, 2, triangles), Is.LessThan(1e-9), "A hole was dropped.");

        static List<double[]> Rect(double x0, double y0, double w, double h) =>
            [
                [x0, y0],
                [x0, y0 + h],
                [x0 + w, y0 + h],
                [x0 + w, y0],
            ];
    }

    // Triangle counts are compared without rotation only, as upstream does.
    [TestCase("bad-diagonals", 7, 0, 0)]
    [TestCase("bad-hole", 42, 0.019, 0.03)]
    [TestCase("boxy", 58, 0, 0)]
    [TestCase("collinear-diagonal", 14, 0, 0)]
    [TestCase("degenerate", 0, 0, 0)]
    [TestCase("dude", 106, 2E-15, 2E-15)]
    [TestCase("eberly-3", 73, 0, 0)]
    [TestCase("empty-square", 0, 0, 0)]
    [TestCase("filtered-bridge-jhl", 25, 0, 0)]
    [TestCase("hole-touching-outer", 77, 0, 0)]
    [TestCase("hourglass", 2, 0, 0)]
    [TestCase("infinite-loop-jhl", 0, 0, 0)]
    [TestCase("issue107", 0, 0, 0)]
    [TestCase("issue111", 18, 0, 0)]
    [TestCase("issue119", 18, 0, 0)]
    [TestCase("issue131", 12, 0, 0)]
    [TestCase("issue142", 4, 0.13, 0.13)]
    [TestCase("issue147", 30, 0, 0)]
    [TestCase("issue149", 2, 0, 0)]
    [TestCase("issue16", 12, 4E-16, 1E-15)]
    [TestCase("issue17", 11, 2E-16, 2E-16)]
    [TestCase("issue186", 41, 0, 0)]
    [TestCase("issue29", 40, 1E-15, 1E-15)]
    [TestCase("issue34", 138, 0, 0)]
    [TestCase("issue45", 10, 0, 0)]
    [TestCase("issue52", 108, 0, 0)]
    [TestCase("issue83", 0, 0, 0)]
    [TestCase("outside-ring", 64, 0, 0)]
    [TestCase("self-tangent-1", 23, 0, 0)]
    [TestCase("self-tangent-2", 25, 0, 0)]
    [TestCase("self-tangent-3", 174, 0, 0)]
    [TestCase("self-touching", 124, 1E-13, 1E-13)]
    [TestCase("shared-points", 4, 0, 0)]
    [TestCase("steiner", 9, 0, 0)]
    [TestCase("touching-holes", 57, 0, 0)]
    [TestCase("touching-holes2", 10, 0, 0)]
    [TestCase("touching-holes3", 82, 0, 0)]
    [TestCase("touching-holes4", 55, 0, 0)]
    [TestCase("touching-holes5", 133, 0, 0)]
    [TestCase("touching2", 8, 0, 0)]
    [TestCase("touching3", 15, 0, 0)]
    [TestCase("touching4", 19, 0, 0)]
    public void Fixture(string name, int expectedTriangles, double expectedDeviation, double expectedRotatedDeviation)
    {
        List<List<double[]>> rings = ReadFixture(name);
        using (Assert.EnterMultipleScope())
        {
            foreach (int rotation in new[] { 0, 90, 180, 270 })
            {
                (double[] data, int[] holes) = Flatten(Rotate(rings, rotation));
                List<int> triangles = Earcut.Triangulate(data, holes);
                double deviation = Earcut.Deviation(data, holes, 2, triangles);

                if (rotation == 0)
                    Assert.That(triangles.Count / 3, Is.EqualTo(expectedTriangles), "Triangles");
                if (expectedTriangles > 0)
                {
                    Assert.That(
                        deviation,
                        Is.LessThanOrEqualTo(rotation == 0 ? expectedDeviation : expectedRotatedDeviation),
                        $"Deviation at rotation {rotation}"
                    );
                }
            }
        }
    }

    private static List<List<double[]>> ReadFixture(string name)
    {
        using Stream? stream = typeof(EarcutTests).Assembly.GetManifestResourceStream(
            $"Beutl.UnitTests.Assets.Earcut.{name}.json"
        );
        Assert.That(stream, Is.Not.Null, name);
        using JsonDocument document = JsonDocument.Parse(stream!);
        return document
            .RootElement.EnumerateArray()
            .Select(ring =>
                ring.EnumerateArray().Select(point => new[] { point[0].GetDouble(), point[1].GetDouble() }).ToList()
            )
            .ToList();
    }

    // Upstream's quarter turns, with the matrix entries rounded as Math.round does.
    private static List<List<double[]>> Rotate(IEnumerable<List<double[]>> rings, int rotation)
    {
        if (rotation == 0)
            return [.. rings];

        double theta = rotation * Math.PI / 180;
        double xx = Math.Round(Math.Cos(theta));
        double xy = Math.Round(-Math.Sin(theta));
        double yx = Math.Round(Math.Sin(theta));
        double yy = Math.Round(Math.Cos(theta));
        return rings
            .Select(ring => ring.Select(p => new[] { xx * p[0] + xy * p[1], yx * p[0] + yy * p[1] }).ToList())
            .ToList();
    }

    // Upstream's flatten(): the first ring is the outer one, the rest are holes.
    private static (double[] Data, int[] Holes) Flatten(List<List<double[]>> rings)
    {
        var data = new List<double>();
        var holes = new List<int>();
        int holeIndex = 0;
        int prevLen = 0;
        foreach (List<double[]> ring in rings)
        {
            foreach (double[] point in ring)
            {
                data.Add(point[0]);
                data.Add(point[1]);
            }

            if (prevLen != 0)
            {
                holeIndex += prevLen;
                holes.Add(holeIndex);
            }

            prevLen = ring.Count;
        }

        return ([.. data], [.. holes]);
    }
}
