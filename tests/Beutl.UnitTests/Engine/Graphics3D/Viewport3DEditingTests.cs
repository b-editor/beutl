using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Primitives;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;
using Beutl.Utilities;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public sealed class Viewport3DEditingTests
{
    [Test]
    public void GizmoHitTest_Translate_RespectsLocalVsWorldSpace()
    {
        var cameraObj = new PerspectiveCamera();
        cameraObj.Position.Value = new Vector3(0, 0, -500);
        cameraObj.Target.Value = Vector3.Zero;
        using var camera = (Camera3D.Resource)cameraObj.ToResource(CompositionContext.Default);

        // Rotate object 90 degrees around Z so its local X axis points along world +Y (downward on screen).
        Quaternion rotated90Z = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        const int width = 800;
        const int height = 600;

        // Screen point along +Y from center (below center in Beutl's +Y-down coordinates).
        var alongWorldY = new Point(width * 0.5f, height * 0.5f + height * 0.1f);

        GizmoAxis worldHit = GizmoHitTester.HitTest(
            alongWorldY,
            width,
            height,
            camera,
            Vector3.Zero,
            rotated90Z,
            GizmoMode.Translate,
            GizmoSpace.World
        );
        GizmoAxis localHit = GizmoHitTester.HitTest(
            alongWorldY,
            width,
            height,
            camera,
            Vector3.Zero,
            rotated90Z,
            GizmoMode.Translate,
            GizmoSpace.Local
        );

        Assert.Multiple(() =>
        {
            Assert.That(worldHit, Is.EqualTo(GizmoAxis.Y));
            Assert.That(localHit, Is.EqualTo(GizmoAxis.X));
        });
    }

    [Test]
    public void FilterTopmostSelected_ExcludesDescendantsOfSelectedGroups()
    {
        var child = new Cube3D();
        var group = new Group3D();
        group.Children.Add(child);
        var sibling = new Cube3D();

        using var groupRes = (Group3D.Resource)group.ToResource(CompositionContext.Default);
        using var siblingRes = (Cube3D.Resource)sibling.ToResource(CompositionContext.Default);
        Object3D.Resource childRes = groupRes.GetChildResources().Single();

        List<Object3D.Resource> topmost = Renderer3D.FilterTopmostSelected(
            [groupRes, siblingRes],
            [groupRes, childRes, siblingRes]
        );

        Assert.That(topmost, Is.EqualTo(new Object3D.Resource[] { groupRes, siblingRes }));
    }

    [Test]
    public void ComputeSelectionPivot_ReturnsWorldCentroidOfTopmostSelected()
    {
        var a = new Cube3D();
        a.Position.Value = new Vector3(10, 0, 0);
        var b = new Cube3D();
        b.Position.Value = new Vector3(30, 20, -10);
        var group = new Group3D();
        group.Position.Value = new Vector3(100, 0, 0);
        group.Children.Add(b);

        using var aRes = (Cube3D.Resource)a.ToResource(CompositionContext.Default);
        using var groupRes = (Group3D.Resource)group.ToResource(CompositionContext.Default);
        Object3D.Resource bRes = groupRes.GetChildResources().Single();

        // a is at (10, 0, 0), b is at (130, 20, -10) -> centroid is (70, 10, -5).
        Vector3 pivot = Renderer3D.ComputeSelectionPivot([aRes, groupRes], [aRes, bRes]);
        Assert.That(Vector3.Distance(pivot, new Vector3(70, 10, -5)), Is.LessThan(1e-4f));
    }

    [Test]
    public void TryComputeWorldBounds_CombinesMultipleTransformedObjects()
    {
        var a = new Cube3D();
        a.Width.Value = 100;
        a.Height.Value = 100;
        a.Depth.Value = 100;
        a.Position.Value = new Vector3(-200, 0, 0);

        var b = new Cube3D();
        b.Width.Value = 100;
        b.Height.Value = 100;
        b.Depth.Value = 100;
        b.Position.Value = new Vector3(200, 100, 0);

        using var aRes = (Cube3D.Resource)a.ToResource(CompositionContext.Default);
        using var bRes = (Cube3D.Resource)b.ToResource(CompositionContext.Default);

        bool ok = Renderer3D.TryComputeWorldBounds([aRes, bRes], [aRes, bRes], out BoundingBox bounds);

        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.True);
            Assert.That(bounds.Min.X, Is.EqualTo(-250f).Within(1e-2f));
            Assert.That(bounds.Max.X, Is.EqualTo(250f).Within(1e-2f));
            Assert.That(bounds.Min.Y, Is.EqualTo(-50f).Within(1e-2f));
            Assert.That(bounds.Max.Y, Is.EqualTo(150f).Within(1e-2f));
        });
    }

    [Test]
    public void ComputeTranslationDelta_SnapsToWorldGridAndLocalStep()
    {
        var startPivot = new Vector3(13f, 0f, 0f);
        var rawMove = new Vector3(14f, 0f, 0f);

        // World grid snap: 13 + 14 = 27 -> snaps to 30 -> delta = +17.
        Vector3 worldDelta = Viewport3DTransformMath.ComputeTranslationDelta(
            startPivot,
            rawMove,
            GizmoAxis.X,
            GizmoSpace.World,
            Quaternion.Identity,
            snapEnabled: true,
            snapStep: 10f
        );

        // Local step snap on 90-deg rotated X axis (= world +Y): rawMove (0, 26, 0) -> snaps to 30 along local X (= world +Y).
        Quaternion rotated90Z = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        Vector3 localDelta = Viewport3DTransformMath.ComputeTranslationDelta(
            startPivot,
            new Vector3(0f, 26f, 0f),
            GizmoAxis.X,
            GizmoSpace.Local,
            rotated90Z,
            snapEnabled: true,
            snapStep: 10f
        );

        Assert.Multiple(() =>
        {
            Assert.That(worldDelta.X, Is.EqualTo(17f).Within(1e-4f));
            Assert.That(worldDelta.Y, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(localDelta.X, Is.EqualTo(0f).Within(1e-3f));
            Assert.That(localDelta.Y, Is.EqualTo(30f).Within(1e-3f));
        });
    }

    [Test]
    public void QuaternionEulerRoundTrip_PreservesRotationAndContinuity()
    {
        Vector3[] samples =
        [
            new(15f, 30f, 45f),
            new(-40f, 120f, -65f),
            new(0f, 355f, 0f),
            new(25f, -175f, 10f),
            new(89.9f, 30f, 45f),
            new(-89.95f, -60f, 20f),
            new(89.993f, 0f, 179f),
        ];

        foreach (Vector3 euler in samples)
        {
            Quaternion q = Viewport3DTransformMath.EulerDegreesToQuaternion(euler);
            Vector3 recovered = Viewport3DTransformMath.QuaternionToEulerDegrees(q, euler);
            Quaternion q2 = Viewport3DTransformMath.EulerDegreesToQuaternion(recovered);

            float dot = MathF.Abs(Quaternion.Dot(q, q2));
            Assert.That(dot, Is.EqualTo(1f).Within(1e-4f), $"Failed for euler={euler}, recovered={recovered}");
            Assert.That(
                Vector3.Distance(recovered, euler),
                Is.LessThan(1e-2f),
                $"Discontinuous unwrap for euler={euler}"
            );
        }
    }

    [Test]
    public void ApplyWorldRotationAroundPivot_OrbitsPositionAndRotatesOrientation()
    {
        var pivot = new Vector3(0, 0, 0);
        var startPos = new Vector3(100, 0, 0);
        Quaternion rot90Y = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);

        (Vector3 newPos, Vector3 newRot) = Viewport3DTransformMath.ApplyWorldRotationAroundPivot(
            startPos,
            Vector3.Zero,
            startPos,
            Quaternion.Identity,
            Matrix4x4.Identity,
            Quaternion.Identity,
            pivot,
            rot90Y
        );

        Vector3 expectedPos = Vector3.Transform(startPos, rot90Y);
        Assert.Multiple(() =>
        {
            Assert.That(Vector3.Distance(newPos, expectedPos), Is.LessThan(1e-3f));
            Assert.That(newRot.Y, Is.EqualTo(90f).Within(1e-2f));
        });
    }

    [Test]
    public void ApplyWorldRotationAroundPivot_PreservesFullTurnsAcrossIncrementalUpdates()
    {
        Vector3 currentRot = Vector3.Zero;
        foreach (float angleDeg in new[] { 90f, 170f, 190f, 270f, 360f, 400f })
        {
            Quaternion delta = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathUtilities.Deg2Rad(angleDeg));
            (_, currentRot) = Viewport3DTransformMath.ApplyWorldRotationAroundPivot(
                Vector3.Zero,
                currentRot,
                Vector3.Zero,
                Quaternion.Identity,
                Matrix4x4.Identity,
                Quaternion.Identity,
                Vector3.Zero,
                delta
            );
            Assert.That(currentRot.Z, Is.EqualTo(angleDeg).Within(1e-2f));
        }
    }

    [Test]
    public void ComputeFramedCamera_PlacesTargetAtBoundsCenterWithValidDistance()
    {
        var bounds = new BoundingBox(new Vector3(100, 200, 300), new Vector3(300, 400, 500));

        (Vector3 perspPos, Vector3 perspTarget) = Viewport3DTransformMath.ComputeFramedPerspectiveCamera(
            bounds,
            Vector3.UnitZ,
            fieldOfViewDegrees: 60f,
            aspectRatio: 16f / 9f,
            nearPlane: 1f,
            farPlane: 10000f
        );
        (Vector3 orthoPos, Vector3 orthoTarget, float orthoWidth) =
            Viewport3DTransformMath.ComputeFramedOrthographicCamera(
                bounds,
                Vector3.UnitZ,
                -Vector3.UnitY,
                aspectRatio: 16f / 9f,
                nearPlane: 1f
            );

        var expectedCenter = new Vector3(200, 300, 400);
        Assert.Multiple(() =>
        {
            Assert.That(Vector3.Distance(perspTarget, expectedCenter), Is.LessThan(1e-3f));
            Assert.That(perspPos.Z, Is.LessThan(bounds.Min.Z));
            Assert.That(Vector3.Distance(orthoTarget, expectedCenter), Is.LessThan(1e-3f));
            Assert.That(orthoPos.Z, Is.LessThan(bounds.Min.Z));
            Assert.That(orthoWidth, Is.GreaterThan(200f));
        });
    }

    [Test]
    public void ComputeFramedOrthographicCamera_RespectsFarPlaneForLargeBounds()
    {
        var largeBounds = new BoundingBox(new Vector3(-2000, -2000, -2000), new Vector3(2000, 2000, 2000));
        const float near = 1f;
        const float far = 10000f;

        (Vector3 pos, Vector3 target, float width) = Viewport3DTransformMath.ComputeFramedOrthographicCamera(
            largeBounds,
            Vector3.UnitZ,
            -Vector3.UnitY,
            aspectRatio: 16f / 9f,
            nearPlane: near,
            farPlane: far
        );

        float dist = Vector3.Distance(pos, target);
        float halfDepth = 2000f;
        Assert.Multiple(() =>
        {
            Assert.That(dist - halfDepth, Is.GreaterThan(near));
            Assert.That(dist + halfDepth, Is.LessThan(far));
            Assert.That(width, Is.GreaterThan(4000f));
        });
    }

    [Test]
    public void NewGizmoAndPreviewCameraEditorState_IsNotSavedAndRecordsNoHistory()
    {
        var scene = new Scene3D();
        using var harness = new HistoryHarness(scene);

        scene.GizmoSpace.Value = GizmoSpace.Local;
        scene.GizmoTargets.Value = [Guid.NewGuid(), Guid.NewGuid()];
        scene.PreviewCameraOverride.Value = new OrthographicCamera { Width = { Value = 1234f } };
        harness.History.Commit();

        JsonObject json = CoreSerializer.SerializeToJsonObject(scene);

        Assert.Multiple(() =>
        {
            Assert.That(harness.History.UndoCount, Is.Zero);
            Assert.That(json.ContainsKey(nameof(Scene3D.GizmoSpace)), Is.False);
            Assert.That(json.ContainsKey(nameof(Scene3D.GizmoTargets)), Is.False);
            Assert.That(json.ContainsKey(nameof(Scene3D.PreviewCameraOverride)), Is.False);
        });

        json[nameof(Scene3D.GizmoSpace)] = JsonSerializer.SerializeToNode(
            GizmoSpace.Local,
            JsonHelper.SerializerOptions
        );
        var restored = (Scene3D)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene3D));
        Assert.Multiple(() =>
        {
            Assert.That(restored.GizmoSpace.Value, Is.EqualTo(GizmoSpace.World));
            Assert.That(restored.GizmoTargets.Value, Is.Null);
            Assert.That(restored.PreviewCameraOverride.Value, Is.Null);
        });
    }
}
