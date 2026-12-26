using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Primitives;

namespace Beutl.UnitTests.Engine.Graphics3D;

// The round primitives keep the rules CubeMesh's faces set: front faces wound into the solid, textures upright and
// unmirrored, smooth sides with hard-edged caps, and closed surfaces. Positions are in Beutl's frame, +Y down and
// +Z away from the default camera.
[TestFixture]
public class PrimitiveMeshTests
{
    private const float Tolerance = 1e-3f;

    private static readonly Vector3 s_camera = new(0, 0, -Camera3D.DefaultDistance);

    // Each shape at its defaults, at its least detail, with odd segment counts, open where it can be, and the
    // capsule at and below the height where it becomes a sphere.
    private static readonly Dictionary<string, Func<GeneratedMesh>> s_meshes = new()
    {
        ["Cylinder"] = () => Cylinder(100, 200, 32, capped: true),
        ["Cylinder, least detail"] = () => Cylinder(100, 200, 3, capped: true),
        ["Cylinder, odd segments"] = () => Cylinder(37.5f, 80, 7, capped: true),
        ["Cylinder, open"] = () => Cylinder(100, 200, 32, capped: false),
        ["Cylinder, open, least detail"] = () => Cylinder(100, 200, 3, capped: false),
        ["Cylinder, open, odd segments"] = () => Cylinder(37.5f, 80, 7, capped: false),
        ["Cone"] = () => Cone(100, 200, 32, capped: true),
        ["Cone, least detail"] = () => Cone(100, 200, 3, capped: true),
        ["Cone, odd segments"] = () => Cone(60, 45, 9, capped: true),
        ["Cone, open"] = () => Cone(100, 200, 32, capped: false),
        ["Cone, open, least detail"] = () => Cone(100, 200, 3, capped: false),
        ["Cone, open, odd segments"] = () => Cone(60, 45, 9, capped: false),
        ["Torus"] = () => Torus(80, 20, 48, 24),
        ["Torus, least detail"] = () => Torus(80, 20, 3, 3),
        ["Torus, odd segments"] = () => Torus(60, 25, 7, 5),
        ["Capsule"] = () => Capsule(50, 200, 32, 8),
        ["Capsule, least detail"] = () => Capsule(50, 200, 3, 1),
        ["Capsule, odd segments"] = () => Capsule(30, 150, 7, 3),
        ["Capsule, as tall as it is wide"] = () => Capsule(50, 100, 16, 4),
        ["Capsule, as tall as it is wide, least detail"] = () => Capsule(50, 100, 3, 1),
        ["Capsule, shorter than it is wide"] = () => Capsule(50, 60, 16, 4),
        ["Sphere"] = () => Sphere(100, 32, 16),
        ["Sphere, least detail"] = () => Sphere(100, 3, 2),
        ["Sphere, odd segments"] = () => Sphere(60, 7, 5),
    };

    private static IEnumerable<string> AllMeshes() => s_meshes.Keys;

    private static IEnumerable<string> ClosedMeshes() => s_meshes.Keys.Where(name => s_meshes[name]().IsClosed);

    private static IEnumerable<string> OpenMeshes() => s_meshes.Keys.Where(name => !s_meshes[name]().IsClosed);

    // Points on each shape at its defaults, the way they face, and the texture coordinates they carry: U grows to
    // the right and V downward where the default camera looks, and the caps lie as the cube's top and bottom do.
    private static IEnumerable<TestCaseData> TextureLandmarks()
    {
        static TestCaseData Landmark(string label, string name, Vector3 position, Vector3 facing, Vector2 expected) =>
            new TestCaseData(name, position, facing, expected).SetArgDisplayNames(label);

        // The capsule's V follows the distance along its surface, which is pi * 50 + 100 long.
        float capsuleLength = (MathF.PI * 50) + 100;

        yield return Landmark("Cylinder side, front top", "Cylinder", new(0, -100, -100), -Vector3.UnitZ, new(0.5f, 0));
        yield return Landmark(
            "Cylinder side, right bottom",
            "Cylinder",
            new(100, 100, 0),
            Vector3.UnitX,
            new(0.75f, 1)
        );
        yield return Landmark("Cylinder top, front edge", "Cylinder", new(0, -100, -100), -Vector3.UnitY, new(0.5f, 1));
        yield return Landmark("Cylinder top, right edge", "Cylinder", new(100, -100, 0), -Vector3.UnitY, new(1, 0.5f));
        yield return Landmark("Cone side, front bottom", "Cone", new(0, 100, -100), -Vector3.UnitZ, new(0.5f, 1));
        yield return Landmark("Cone side, right bottom", "Cone", new(100, 100, 0), Vector3.UnitX, new(0.75f, 1));
        yield return Landmark("Cone base, front edge", "Cone", new(0, 100, -100), Vector3.UnitY, new(0.5f, 0));
        yield return Landmark("Torus, front of the top", "Torus", new(0, -80, -20), -Vector3.UnitZ, new(0.5f, 0.5f));
        yield return Landmark("Torus, outside of the top", "Torus", new(0, -100, 0), -Vector3.UnitY, new(0.5f, 0.25f));
        yield return Landmark("Torus, front of the right", "Torus", new(80, 0, -20), -Vector3.UnitZ, new(0.75f, 0.5f));
        yield return Landmark(
            "Capsule, front top of the straight part",
            "Capsule",
            new(0, -50, -50),
            -Vector3.UnitZ,
            new(0.5f, MathF.PI * 25 / capsuleLength)
        );
        yield return Landmark(
            "Capsule, right bottom of the straight part",
            "Capsule",
            new(50, 50, 0),
            Vector3.UnitX,
            new(0.75f, ((MathF.PI * 25) + 100) / capsuleLength)
        );
        yield return Landmark("Sphere, front", "Sphere", new(0, 0, -100), -Vector3.UnitZ, new(0.5f, 0.5f));
        yield return Landmark("Sphere, right", "Sphere", new(100, 0, 0), Vector3.UnitX, new(0.75f, 0.5f));
        // On the equator V reads 0.5 either way up, so this one sits a quarter of the way down from the top pole.
        yield return Landmark(
            "Sphere, upper front",
            "Sphere",
            new(0, -50 * MathF.Sqrt(2), -50 * MathF.Sqrt(2)),
            Vector3.Normalize(new Vector3(0, -1, -1)),
            new(0.5f, 0.25f)
        );
    }

    [TestCaseSource(nameof(AllMeshes))]
    public void Indices_FormWholeTriangles_WithinTheVertices_AndNoneIsDegenerate(string name)
    {
        GeneratedMesh mesh = s_meshes[name]();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh.Indices, Is.Not.Empty);
            Assert.That(mesh.Indices.Length % 3, Is.Zero);
            Assert.That(mesh.Indices, Is.All.LessThan((uint)mesh.Vertices.Length));
            Assert.That(
                Triangles(mesh)
                    .Where(t =>
                        Vector3.Cross(t.B.Position - t.A.Position, t.C.Position - t.A.Position).Length() < Tolerance
                    )
                    .Select(t => t.Index),
                Is.Empty,
                "triangles without area"
            );
        }
    }

    // HitTester3D's rule: a front face's winding normal points into the solid, against its vertex normals.
    [TestCaseSource(nameof(AllMeshes))]
    public void FrontFaces_WindIntoTheSolid(string name)
    {
        GeneratedMesh mesh = s_meshes[name]();

        Assert.That(
            Triangles(mesh)
                .Where(t =>
                    Vector3.Dot(
                        Vector3.Cross(t.B.Position - t.A.Position, t.C.Position - t.A.Position),
                        t.A.Normal + t.B.Normal + t.C.Normal
                    ) >= 0
                )
                .Select(t => t.Index),
            Is.Empty
        );
    }

    [TestCaseSource(nameof(AllMeshes))]
    public void NormalsAndTangents_AreUnitLength_AndOrthogonal_WithRightHandedTangents(string name)
    {
        GeneratedMesh mesh = s_meshes[name]();

        Assert.That(
            mesh.Vertices.Index()
                .Where(item =>
                {
                    Vector3 normal = item.Item.Normal;
                    var tangent = new Vector3(item.Item.Tangent.X, item.Item.Tangent.Y, item.Item.Tangent.Z);
                    return MathF.Abs(normal.Length() - 1) > 1e-4f
                        || MathF.Abs(tangent.Length() - 1) > 1e-4f
                        || MathF.Abs(Vector3.Dot(normal, tangent)) > 1e-4f
                        || item.Item.Tangent.W != 1;
                })
                .Select(item => item.Index),
            Is.Empty
        );
    }

    // Seen from the front side, U grows to the right and V downward, the tangent points along +U, and
    // cross(N, T) * w points up the image, as on CubeMesh's faces.
    [TestCaseSource(nameof(AllMeshes))]
    public void Textures_MapUpright_AndUnmirrored(string name)
    {
        Assert.That(TrianglesWithMisorientedTexture(s_meshes[name]()), Is.Empty);
    }

    // The control: the cube's faces are what the check above holds the round meshes to.
    [Test]
    public void TheTextureOrientationCheck_AcceptsTheCubesFaces()
    {
        CubeMesh.GenerateCube(200, 120, 80, out Vertex3D[] vertices, out uint[] indices);

        Assert.That(TrianglesWithMisorientedTexture(new GeneratedMesh(vertices, indices, IsClosed: true)), Is.Empty);
    }

    // The check above holds each triangle to its own coordinates, so a mapping turned half around or mirrored as a
    // whole would still pass it. These pin the coordinates where the default camera looks.
    [TestCaseSource(nameof(TextureLandmarks))]
    public void Textures_ReadUpright_WhereTheCameraLooks(
        string name,
        Vector3 position,
        Vector3 facing,
        Vector2 expected
    )
    {
        Vertex3D[] found =
        [
            .. s_meshes[name]
                ()
                .Vertices.Where(vertex =>
                    Vector3.Distance(vertex.Position, position) < Tolerance && Vector3.Dot(vertex.Normal, facing) > 0.7f
                ),
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.Not.Empty, "a vertex there");
            Assert.That(
                found.Select(vertex => Vector2.Distance(vertex.TexCoord, expected)),
                Is.All.LessThan(1e-4f),
                $"texture coordinates {string.Join(", ", found.Select(vertex => vertex.TexCoord))}"
            );
        }
    }

    // Welded by position, every edge of a closed surface belongs to exactly two triangles, which run along it in
    // opposite directions.
    [TestCaseSource(nameof(ClosedMeshes))]
    public void ClosedSurfaces_ShareEveryEdgeOnceInEachDirection(string name)
    {
        GeneratedMesh mesh = s_meshes[name]();
        int[] welded = Weld(mesh.Vertices);
        var edges = new Dictionary<(int From, int To), int>();
        foreach (Triangle triangle in Triangles(mesh))
        {
            int a = welded[triangle.IndexA],
                b = welded[triangle.IndexB],
                c = welded[triangle.IndexC];
            foreach ((int from, int to) in new[] { (a, b), (b, c), (c, a) })
            {
                edges[(from, to)] = edges.GetValueOrDefault((from, to)) + 1;
            }
        }

        Assert.That(
            edges
                .Where(edge =>
                    edge.Key.From == edge.Key.To
                    || edge.Value != 1
                    || edges.GetValueOrDefault((edge.Key.To, edge.Key.From)) != 1
                )
                .Select(edge => edge.Key),
            Is.Empty
        );
    }

    // An open end shows an inside wall: every triangle has a twin on the same corners, wound the other way, whose
    // normals point the other way.
    [TestCaseSource(nameof(OpenMeshes))]
    public void OpenSurfaces_HaveAnInsideWallThatMirrorsTheOutside(string name)
    {
        GeneratedMesh mesh = s_meshes[name]();
        int[] welded = Weld(mesh.Vertices);
        var normalsByCorners = new Dictionary<(int, int, int), Vector3>();
        var repeated = new List<int>();
        foreach (Triangle triangle in Triangles(mesh))
        {
            if (
                !normalsByCorners.TryAdd(
                    Corners(welded[triangle.IndexA], welded[triangle.IndexB], welded[triangle.IndexC]),
                    triangle.A.Normal + triangle.B.Normal + triangle.C.Normal
                )
            )
            {
                repeated.Add(triangle.Index);
            }
        }

        Assert.That(repeated, Is.Empty, "triangles that repeat another");
        Assert.That(
            normalsByCorners
                .Where(triangle =>
                {
                    (int a, int b, int c) = triangle.Key;
                    return !normalsByCorners.TryGetValue(Corners(a, c, b), out Vector3 twin)
                        || Vector3.Dot(twin, triangle.Value) >= 0;
                })
                .Select(triangle => triangle.Key),
            Is.Empty
        );
        Assert.That(
            mesh.Vertices.Index()
                .Where(vertex =>
                    !mesh.Vertices.Any(other =>
                        Vector3.Distance(other.Position, vertex.Item.Position) < Tolerance
                        && Vector3.Distance(other.Normal, -vertex.Item.Normal) < 1e-6f
                    )
                )
                .Select(vertex => vertex.Index),
            Is.Empty,
            "vertices without a twin facing the other way"
        );
    }

    // Taller than it is wide, so a cylinder lying along X or Z would have other bounds.
    [Test]
    public void Cylinder_StandsUpright_CenteredOnTheOrigin()
    {
        AssertBounds(Cylinder(60, 200, 32, capped: true), new Vector3(60, 100, 60));
    }

    [Test]
    public void Cone_StandsUpright_WithItsApexAtTheTopOfTheImage()
    {
        GeneratedMesh cone = Cone(100, 200, 32, capped: true);

        AssertBounds(cone, new Vector3(100, 100, 100));
        Vertex3D[] apex = [.. cone.Vertices.Where(vertex => vertex.Position.Y < -100 + Tolerance)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(apex, Has.Length.EqualTo(32));
            Assert.That(
                apex.Select(vertex => new Vector2(vertex.Position.X, vertex.Position.Z).Length()),
                Is.All.LessThan(Tolerance)
            );
        }
    }

    [Test]
    public void Torus_FacesTheCamera()
    {
        GeneratedMesh torus = Torus(80, 20, 48, 24);

        AssertBounds(torus, new Vector3(100, 100, 20));
        Assert.That(
            torus.Vertices.Select(vertex => MathF.Abs(vertex.Position.Z)),
            Is.All.LessThanOrEqualTo(20 + Tolerance)
        );
    }

    // Height is the total height, rounded ends included, and never less than the diameter.
    [TestCase(200f, 200f)]
    [TestCase(100f, 100f)]
    [TestCase(60f, 100f)]
    public void Capsule_StandsUpright_AsTallAsItsHeight_ButNoShorterThanItsDiameter(float height, float expected)
    {
        AssertBounds(Capsule(50, height, 32, 8), new Vector3(50, expected / 2, 50));
    }

    [Test]
    public void Capsule_ShorterThanItsDiameter_IsASphere()
    {
        Assert.That(
            Capsule(50, 60, 16, 4).Vertices.Select(vertex => vertex.Position.Length()),
            Is.All.EqualTo(50).Within(Tolerance)
        );
    }

    [Test]
    public void Sphere_IsAsWideAsItsDiameter_CenteredOnTheOrigin()
    {
        AssertBounds(Sphere(100, 32, 16), new Vector3(100, 100, 100));
    }

    [Test]
    public void ARadiusChange_ReachesTheMesh()
    {
        using (Assert.EnterMultipleScope())
        {
            AssertWidthFollowsRadius(new Cylinder3D(), cylinder => cylinder.Radius, radius => 2 * radius);
            AssertWidthFollowsRadius(new Cone3D(), cone => cone.Radius, radius => 2 * radius);
            AssertWidthFollowsRadius(new Torus3D(), torus => torus.Radius, radius => 2 * (radius + 20));
            AssertWidthFollowsRadius(new Capsule3D(), capsule => capsule.Radius, radius => 2 * radius);
        }
    }

    // A render cannot tell reversed winding on a closed convex shape: culling the front faces shows the inside of
    // the far ones, which looks much the same. A ray from the default camera that skips back faces, as rendering
    // does, has to stop at the near side.
    [Test]
    public void TheDefaultCamera_SeesTheNearSideOfEachPrimitive()
    {
        var ringTop = new Vector3(0, -80, -20);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                HitDistance(new Cylinder3D(), Vector3.Zero),
                Is.EqualTo(Camera3D.DefaultDistance - 100).Within(0.01f),
                "cylinder"
            );
            Assert.That(
                HitDistance(new Capsule3D(), Vector3.Zero),
                Is.EqualTo(Camera3D.DefaultDistance - 50).Within(0.01f),
                "capsule"
            );
            // Halfway up, the cone is half as wide as its base.
            Assert.That(
                HitDistance(new Cone3D(), Vector3.Zero),
                Is.EqualTo(Camera3D.DefaultDistance - 50).Within(0.01f),
                "cone"
            );
            Assert.That(
                HitDistance(new Torus3D(), ringTop),
                Is.EqualTo(Vector3.Distance(s_camera, ringTop)).Within(0.01f),
                "torus"
            );
            Assert.That(
                HitDistance(new Sphere3D(), Vector3.Zero),
                Is.EqualTo(Camera3D.DefaultDistance - 100).Within(0.01f),
                "sphere"
            );
        }
    }

    [Test]
    public void TheDefaultCamera_SeesThroughTheTorusHole()
    {
        Assert.That(HitDistance(new Torus3D(), Vector3.Zero), Is.Null);
    }

    private static GeneratedMesh Cylinder(float radius, float height, int segments, bool capped)
    {
        CylinderMesh.GenerateCylinder(radius, height, segments, capped, out Vertex3D[] vertices, out uint[] indices);
        return new GeneratedMesh(vertices, indices, capped);
    }

    private static GeneratedMesh Cone(float radius, float height, int segments, bool capped)
    {
        ConeMesh.GenerateCone(radius, height, segments, capped, out Vertex3D[] vertices, out uint[] indices);
        return new GeneratedMesh(vertices, indices, capped);
    }

    private static GeneratedMesh Torus(float radius, float tubeRadius, int segments, int tubeSegments)
    {
        TorusMesh.GenerateTorus(
            radius,
            tubeRadius,
            segments,
            tubeSegments,
            out Vertex3D[] vertices,
            out uint[] indices
        );
        return new GeneratedMesh(vertices, indices, IsClosed: true);
    }

    private static GeneratedMesh Capsule(float radius, float height, int segments, int rings)
    {
        CapsuleMesh.GenerateCapsule(radius, height, segments, rings, out Vertex3D[] vertices, out uint[] indices);
        return new GeneratedMesh(vertices, indices, IsClosed: true);
    }

    private static GeneratedMesh Sphere(float radius, int segments, int rings)
    {
        SphereMesh.GenerateSphere(radius, segments, rings, out Vertex3D[] vertices, out uint[] indices);
        return new GeneratedMesh(vertices, indices, IsClosed: true);
    }

    private static IEnumerable<Triangle> Triangles(GeneratedMesh mesh)
    {
        for (int i = 0; i + 2 < mesh.Indices.Length; i += 3)
        {
            yield return new Triangle(
                i / 3,
                (int)mesh.Indices[i],
                (int)mesh.Indices[i + 1],
                (int)mesh.Indices[i + 2],
                mesh.Vertices
            );
        }
    }

    // Solves each triangle's dP/dU and dP/dV from its positions and texture coordinates, and holds them to the
    // averaged tangent frame.
    private static IEnumerable<int> TrianglesWithMisorientedTexture(GeneratedMesh mesh)
    {
        foreach (Triangle t in Triangles(mesh))
        {
            Vector3 e1 = t.B.Position - t.A.Position;
            Vector3 e2 = t.C.Position - t.A.Position;
            Vector2 d1 = t.B.TexCoord - t.A.TexCoord;
            Vector2 d2 = t.C.TexCoord - t.A.TexCoord;
            float determinant = (d1.X * d2.Y) - (d2.X * d1.Y);
            if (MathF.Abs(determinant) < 1e-12f)
            {
                yield return t.Index;
                continue;
            }

            Vector3 dPdU = ((e1 * d2.Y) - (e2 * d1.Y)) / determinant;
            Vector3 dPdV = ((e2 * d1.X) - (e1 * d2.X)) / determinant;
            Vector3 normal = Vector3.Normalize(t.A.Normal + t.B.Normal + t.C.Normal);
            Vector4 tangentSum = t.A.Tangent + t.B.Tangent + t.C.Tangent;
            Vector3 tangent = Vector3.Normalize(new Vector3(tangentSum.X, tangentSum.Y, tangentSum.Z));
            Vector3 bitangent = Vector3.Cross(normal, tangent) * t.A.Tangent.W;

            if (
                Vector3.Dot(tangent, dPdU) <= 0
                || Vector3.Dot(bitangent, dPdV) >= 0
                || Vector3.Dot(Vector3.Cross(dPdU, -dPdV), normal) <= 0
            )
            {
                yield return t.Index;
            }
        }
    }

    // Gives vertices at the same position, to a thousandth, the same id.
    private static int[] Weld(Vertex3D[] vertices)
    {
        var ids = new Dictionary<(long, long, long), int>();
        var welded = new int[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            Vector3 p = vertices[i].Position;
            (long, long, long) key = (
                (long)Math.Round(p.X * 1000.0),
                (long)Math.Round(p.Y * 1000.0),
                (long)Math.Round(p.Z * 1000.0)
            );
            if (!ids.TryGetValue(key, out int id))
            {
                id = ids.Count;
                ids.Add(key, id);
            }

            welded[i] = id;
        }

        return welded;
    }

    // The same corners in the same winding give the same key, whichever corner a triangle starts from.
    private static (int, int, int) Corners(int a, int b, int c)
    {
        if (a <= b && a <= c)
            return (a, b, c);
        return b <= c ? (b, c, a) : (c, a, b);
    }

    private static void AssertBounds(GeneratedMesh mesh, Vector3 halfSize)
    {
        Vector3 min = mesh.Vertices[0].Position;
        Vector3 max = min;
        foreach (Vertex3D vertex in mesh.Vertices)
        {
            min = Vector3.Min(min, vertex.Position);
            max = Vector3.Max(max, vertex.Position);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Vector3.Distance(min, -halfSize), Is.LessThan(Tolerance), $"min {min}");
            Assert.That(Vector3.Distance(max, halfSize), Is.LessThan(Tolerance), $"max {max}");
        }
    }

    private static void AssertWidthFollowsRadius<T>(
        T obj,
        Func<T, IExpressionProperty<float>> radius,
        Func<float, float> width
    )
        where T : Object3D
    {
        CompositionContext context = CompositionContext.Default;
        float defaultRadius = radius(obj).Value;
        using var resource = (Object3D.Resource)obj.ToResource(context);
        float before = resource.GetMesh()!.GetBoundingBox().Size.X;

        radius(obj).Value = 60;
        bool changed = false;
        resource.Reconcile(obj, context, ref changed);

        Assert.That(before, Is.EqualTo(width(defaultRadius)).Within(Tolerance), typeof(T).Name);
        Assert.That(changed, Is.True, typeof(T).Name);
        Assert.That(
            resource.GetMesh()!.GetBoundingBox().Size.X,
            Is.EqualTo(width(60)).Within(Tolerance),
            typeof(T).Name
        );
    }

    private static float? HitDistance(Object3D obj, Vector3 target)
    {
        using var resource = (Object3D.Resource)obj.ToResource(CompositionContext.Default);
        var ray = new Ray3D(s_camera, target - s_camera);
        return HitTester3D.RayIntersectsMesh(
            ray,
            resource.GetMesh()!,
            cullBackFaces: true,
            mirrored: false,
            cutout: null,
            out float distance
        )
            ? distance
            : null;
    }

    private sealed record GeneratedMesh(Vertex3D[] Vertices, uint[] Indices, bool IsClosed);

    private readonly record struct Triangle(int Index, int IndexA, int IndexB, int IndexC, Vertex3D[] Vertices)
    {
        public Vertex3D A => Vertices[IndexA];

        public Vertex3D B => Vertices[IndexB];

        public Vertex3D C => Vertices[IndexC];
    }
}
