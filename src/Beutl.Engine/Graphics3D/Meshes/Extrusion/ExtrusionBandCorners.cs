using System.Numerics;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The vertices a bevel's band needs on one side of the solid, and which of them each corner of each triangle
/// takes: everything about the bevel's normals that the outlines decide and the depths do not.
/// </summary>
/// <remarks>
/// A vertex is a point of the band with the direction on the canvas its bevel descends in, and the distance over
/// which it descends by the bevel's depth. Corners that share a point and a normal share the vertex. The meshes
/// are rebuilt from this whenever a depth changes, which is far more often than the outlines change.
/// </remarks>
internal sealed class ExtrusionBandCorners
{
    // Which normal of a ring point a vertex takes: the one of the edge that ends there, of the edge that starts
    // there, or the one between them, which is the only one where the ring is smooth.
    private const int Between = 0;
    private const int Incoming = 1;
    private const int Outgoing = 2;

    // A corner's triangle lies on the line that halves the corner when it is within this sine of it.
    private const double OnTheLine = 1e-4;

    // A triangle slopes as an edge's bevel does when its own normal is within this cosine of the edge's.
    private static readonly double SameSlope = Math.Cos(5 * Math.PI / 180);

    private ExtrusionBandCorners(Vertex[] vertices, int[] corners, int ringPoints, bool[] pointsAreInner)
    {
        Vertices = vertices;
        Corners = corners;
        RingPoints = ringPoints;
        PointsAreInner = pointsAreInner;
    }

    /// <summary>Gets the vertices, in the order the corners of the band's triangles first take them.</summary>
    public Vertex[] Vertices { get; }

    /// <summary>Gets the one of <see cref="Vertices"/> at each corner of each triangle of the band, three by
    /// three.</summary>
    public int[] Corners { get; }

    /// <summary>Gets the number of the band's points that lie on its rings. The points after them lie inside the
    /// band.</summary>
    public int RingPoints { get; }

    /// <summary>Gets, for each point of the band, whether it is a point of the inner outline.</summary>
    public bool[] PointsAreInner { get; }

    /// <summary>
    /// Chooses the vertices of a band.
    /// </summary>
    /// <param name="band">The band.</param>
    /// <param name="ringsAreInner">For each ring of the band, whether it is a ring of the inner outline.</param>
    /// <param name="size">The bevel's size.</param>
    /// <param name="roof">The band's roof, when it has points inside it.</param>
    public static ExtrusionBandCorners Create(
        ExtrusionOutline band,
        bool[] ringsAreInner,
        float size,
        ExtrusionBandRoof? roof
    )
    {
        Vector2[] points = band.Points;
        var ringPoints = new RingPoint[points.Length];
        var pointsAreInner = new bool[points.Length];
        int count = 0;
        for (int r = 0; r < band.Rings.Length; r++)
        {
            ExtrusionRing ring = band.Rings[r];
            bool inner = ringsAreInner[r];
            for (int i = 0; i < ring.Count; i++)
            {
                int index = ring.Start + i;
                ExtrusionVector incoming = Direction(
                    points[ring.Start + (i + ring.Count - 1) % ring.Count],
                    points[index]
                );
                ExtrusionVector outgoing = Direction(points[index], points[ring.Start + (i + 1) % ring.Count]);
                ringPoints[index] = new RingPoint(
                    incoming,
                    outgoing,
                    inner,
                    ExtrusionVector.IsSmooth(incoming, outgoing)
                );
                pointsAreInner[index] = inner;
            }

            count += ring.Count;
        }

        int[] triangles = band.Triangles;
        var corners = new int[triangles.Length];
        var builder = new Builder(band, ringPoints, count, size, roof);
        for (int t = 0; t < triangles.Length; t += 3)
        {
            int a = triangles[t];
            int b = triangles[t + 1];
            int c = triangles[t + 2];
            Slope? slope = builder.GetSlope(a, b, c);
            corners[t] = builder.Corner(a, b, c, t, slope);
            corners[t + 1] = builder.Corner(b, c, a, t + 1, slope);
            corners[t + 2] = builder.Corner(c, a, b, t + 2, slope);
        }

        return new ExtrusionBandCorners([.. builder.Vertices], corners, count, pointsAreInner);
    }

    private static ExtrusionVector Direction(Vector2 from, Vector2 to)
    {
        double dx = (double)to.X - from.X;
        double dy = (double)to.Y - from.Y;
        double length = Math.Sqrt(dx * dx + dy * dy);
        return new ExtrusionVector(dx / length, dy / length);
    }

    /// <summary>
    /// A vertex of a band.
    /// </summary>
    /// <param name="Point">The point of the band it lies at.</param>
    /// <param name="NormalX">The X of the bevel's normal on the canvas there, away from the outline's area. A vertex
    /// of a level triangle has no normal on the canvas.</param>
    /// <param name="NormalY">The Y of that normal.</param>
    /// <param name="Run">The distance on the canvas over which the bevel descends by its depth there.</param>
    public readonly record struct Vertex(int Point, double NormalX, double NormalY, double Run);

    private readonly record struct RingPoint(
        ExtrusionVector Incoming,
        ExtrusionVector Outgoing,
        bool IsInner,
        bool IsSmooth
    );

    // A triangle's own normal on the canvas, and the distance on the canvas over which it descends by the
    // bevel's depth.
    private readonly record struct Slope(ExtrusionVector Normal, double Run);

    private sealed class Builder(
        ExtrusionOutline band,
        RingPoint[] points,
        int ringPoints,
        float size,
        ExtrusionBandRoof? roof
    )
    {
        // The vertex of each ring point and normal, or -1.
        private readonly int[] _cache = CreateCache(ringPoints * 3);

        // The vertex of each group of corners that share a normal at a point inside the band, or -1.
        private readonly int[] _shared = CreateCache(roof?.Slopes.Length ?? 0);

        public List<Vertex> Vertices { get; } = new(band.Points.Length * 2);

        // The vertex of the triangle's corner at the point, whose other corners are at q and r.
        public int Corner(int point, int q, int r, int corner, Slope? slope)
        {
            if (point >= ringPoints)
            {
                // A point inside the band has no ring edges to take a normal from. It takes the slope of the
                // triangles around it that slope as this one does, so the two sides of a ridge stay apart.
                int group = roof!.CornerSlopes[corner];
                // A point that no fan of triangles surrounds keeps each triangle's own slope.
                if (group < 0)
                    return slope is { } alone
                        ? Add(point, alone.Normal, alone.Run)
                        : Add(point, new ExtrusionVector(0, 0), 1);

                ref int shared = ref _shared[group];
                if (shared < 0)
                {
                    Vector2 rise = roof.Slopes[group];
                    double steepness = Math.Sqrt(((double)rise.X * rise.X) + ((double)rise.Y * rise.Y));
                    shared =
                        steepness > 0
                            ? Add(
                                point,
                                new ExtrusionVector(-rise.X / steepness, -rise.Y / steepness),
                                size / steepness
                            )
                            : Add(point, new ExtrusionVector(0, 0), 1);
                }

                return shared;
            }

            int which = ChooseNormal(point, q, r, slope);
            ExtrusionVector normal = GetNormal(point, which);
            // A triangle can slope away from the edges at its corner where the band is not a plain strip, as
            // between a ring and a part of the inner outline that belongs to other edges, or where the bevel of an
            // edge further along reaches the corner. Its own normal then lights it evenly. A normal that is off it
            // by less than a smooth turn stays, as on the bevel of a curve.
            if (slope is { } own && normal.Dot(own.Normal) < ExtrusionVector.SmoothTurnCosine)
                return Add(point, own.Normal, own.Run);

            ref int cached = ref _cache[point * 3 + which];
            if (cached < 0)
                cached = Add(point, normal, size);
            return cached;
        }

        // The slope of a triangle. With corners on both outlines only, the two on one outline are level, so it
        // descends across their edge, from the inner outline's side to the outline's.
        public Slope? GetSlope(int a, int b, int c)
        {
            if (a >= ringPoints || b >= ringPoints || c >= ringPoints)
            {
                // With a corner inside the band the three heights differ, and the triangle descends against the
                // way they rise.
                float[] heights = roof!.Heights;
                (double X, double Y)? rise = ExtrusionBandRoof.Rise(
                    band.Points[a],
                    band.Points[b],
                    band.Points[c],
                    heights[a],
                    heights[b],
                    heights[c]
                );
                if (rise is not { } up)
                    return null;

                double steepness = Math.Sqrt((up.X * up.X) + (up.Y * up.Y));
                return steepness > 1e-9
                    ? new Slope(new ExtrusionVector(-up.X / steepness, -up.Y / steepness), size / steepness)
                    : null;
            }

            bool innerA = points[a].IsInner,
                innerB = points[b].IsInner,
                innerC = points[c].IsInner;
            if (innerA == innerB && innerB == innerC)
                return null;

            // The corner alone on its outline, and the two on the other.
            (int alone, int from, int to) =
                innerA == innerB ? (c, a, b)
                : innerA == innerC ? (b, c, a)
                : (a, b, c);
            Vector2[] positions = band.Points;
            ExtrusionVector edge = Direction(positions[from], positions[to]);
            if (!double.IsFinite(edge.X) || !double.IsFinite(edge.Y))
                return null;

            var across = new ExtrusionVector(-edge.Y, edge.X);
            double distance =
                ((double)positions[alone].X - positions[from].X) * across.X
                + ((double)positions[alone].Y - positions[from].Y) * across.Y;
            if (distance == 0)
                return null;

            // Toward the corner alone when that is the outline's, away from it when it is the inner outline's.
            bool towardAlone = !points[alone].IsInner;
            if (towardAlone != distance > 0)
                across = new ExtrusionVector(-across.X, -across.Y);

            return new Slope(across, Math.Abs(distance));
        }

        // The two bevels of a sharp corner meet along the line that halves it, so the side of that line the
        // triangle lies on decides which edge's normal its corner takes. A triangle across the line, as where the
        // inner outline cuts a corner off, takes the normal between them. A triangle that slopes as one of the
        // two bevels does belongs to that one wherever it lies: where the ridges of several strokes meet, the end of
        // a crease can lie a little to the other side of the line, and a bevel can reach past the corner along
        // another edge that runs as one of the two.
        private int ChooseNormal(int point, int q, int r, Slope? slope)
        {
            RingPoint ringPoint = points[point];
            if (ringPoint.IsSmooth)
                return Between;

            if (slope is { } own)
            {
                if (GetNormal(point, Incoming).Dot(own.Normal) > SameSlope)
                    return Incoming;
                if (GetNormal(point, Outgoing).Dot(own.Normal) > SameSlope)
                    return Outgoing;
            }

            // Points on this side of the halving line are nearer the edge that starts here.
            var toOutgoing = new ExtrusionVector(
                ringPoint.Incoming.X + ringPoint.Outgoing.X,
                ringPoint.Incoming.Y + ringPoint.Outgoing.Y
            );
            double sideOfQ = Direction(band.Points[point], band.Points[q]).Dot(toOutgoing);
            double sideOfR = Direction(band.Points[point], band.Points[r]).Dot(toOutgoing);
            double low = Math.Min(sideOfQ, sideOfR);
            double high = Math.Max(sideOfQ, sideOfR);
            if (low >= -OnTheLine && high > OnTheLine)
                return Outgoing;
            if (high <= OnTheLine && low < -OnTheLine)
                return Incoming;
            return Between;
        }

        // The normal on the canvas of the bevel at the point: away from the outline's area, which lies on the left
        // of the outline's rings and on the right of the inner outline's as the band runs them.
        private ExtrusionVector GetNormal(int point, int which)
        {
            RingPoint ringPoint = points[point];
            ExtrusionVector direction = which switch
            {
                Incoming => ringPoint.Incoming,
                Outgoing => ringPoint.Outgoing,
                _ => ExtrusionVector.Average(ringPoint.Incoming, ringPoint.Outgoing),
            };
            // An edge that turns straight back has no direction between its two.
            if (!double.IsFinite(direction.X) || !double.IsFinite(direction.Y))
                direction = ringPoint.Outgoing;

            return ringPoint.IsInner
                ? new ExtrusionVector(direction.Y, -direction.X)
                : new ExtrusionVector(-direction.Y, direction.X);
        }

        private int Add(int point, ExtrusionVector normal, double run)
        {
            Vertices.Add(new Vertex(point, normal.X, normal.Y, run));
            return Vertices.Count - 1;
        }

        private static int[] CreateCache(int length)
        {
            var cache = new int[length];
            Array.Fill(cache, -1);
            return cache;
        }
    }
}
