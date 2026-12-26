using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public sealed class LightGizmoTests
{
    private const int Width = 1600;
    private const int Height = 900;

    [Test]
    public void GetOrientation_TurnsForwardToEveryDirection()
    {
        Vector3[] directions =
        [
            Vector3.UnitX,
            -Vector3.UnitX,
            Vector3.UnitY,
            -Vector3.UnitY,
            Vector3.UnitZ,
            -Vector3.UnitZ,
            new(0.5f, 1f, 1f),
            new(0f, 0f, -1f),
            new(0.001f, 0f, -1f),
        ];

        foreach (Vector3 direction in directions)
        {
            Quaternion orientation = LightGizmo.GetOrientation(direction);
            Vector3 expected = Vector3.Normalize(direction);
            Vector3 actual = Vector3.Transform(Vector3.UnitZ, orientation);

            Assert.Multiple(() =>
            {
                Assert.That(actual.X, Is.EqualTo(expected.X).Within(1e-4f), $"direction={direction}");
                Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(1e-4f), $"direction={direction}");
                Assert.That(actual.Z, Is.EqualTo(expected.Z).Within(1e-4f), $"direction={direction}");
                Assert.That(orientation.Length(), Is.EqualTo(1f).Within(1e-5f), $"direction={direction}");
            });
        }

        Assert.That(LightGizmo.GetOrientation(Vector3.Zero), Is.EqualTo(Quaternion.Identity));
    }

    [Test]
    public void GetEffectiveMode_ReturnsTheModeForEachShape()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Point, GizmoMode.None),
                Is.EqualTo(GizmoMode.None)
            );
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Point, GizmoMode.Translate),
                Is.EqualTo(GizmoMode.Translate)
            );
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Point, GizmoMode.Rotate),
                Is.EqualTo(GizmoMode.Translate)
            );
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Point, GizmoMode.Scale),
                Is.EqualTo(GizmoMode.Translate)
            );

            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Directional, GizmoMode.None),
                Is.EqualTo(GizmoMode.None)
            );
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Directional, GizmoMode.Translate),
                Is.EqualTo(GizmoMode.Rotate)
            );
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Directional, GizmoMode.Rotate),
                Is.EqualTo(GizmoMode.Rotate)
            );
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Directional, GizmoMode.Scale),
                Is.EqualTo(GizmoMode.Rotate)
            );

            Assert.That(LightGizmo.GetEffectiveMode(LightMarkerShape.Spot, GizmoMode.None), Is.EqualTo(GizmoMode.None));
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Spot, GizmoMode.Translate),
                Is.EqualTo(GizmoMode.Translate)
            );
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Spot, GizmoMode.Rotate),
                Is.EqualTo(GizmoMode.Rotate)
            );
            Assert.That(
                LightGizmo.GetEffectiveMode(LightMarkerShape.Spot, GizmoMode.Scale),
                Is.EqualTo(GizmoMode.Translate)
            );
        });
    }

    [Test]
    public void CreateMarkers_SkipsDisabledAndBehindCameraLights()
    {
        using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(CompositionContext.Default);
        using var enabled = (PointLight3D.Resource)new PointLight3D().ToResource(CompositionContext.Default);
        using var disabled = (PointLight3D.Resource)
            new PointLight3D { IsEnabled = { Value = false } }.ToResource(CompositionContext.Default);
        using var behind = (PointLight3D.Resource)
            new PointLight3D { Position = { Value = new Vector3(0, 0, -2000) } }.ToResource(CompositionContext.Default);
        using var directional = (DirectionalLight3D.Resource)
            new DirectionalLight3D().ToResource(CompositionContext.Default);

        List<LightMarker> markers = LightGizmo.CreateMarkers(
            camera,
            [enabled, disabled, behind, directional],
            (float)Width / Height
        );

        Assert.That(
            markers.Select(static m => m.Shape),
            Is.EquivalentTo(new[] { LightMarkerShape.Point, LightMarkerShape.Directional })
        );
    }

    [Test]
    public void CreateMarkers_PlacesTheFirstDirectionalMarkerAtTheTopLeft()
    {
        using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(CompositionContext.Default);
        using var directional = (DirectionalLight3D.Resource)
            new DirectionalLight3D().ToResource(CompositionContext.Default);

        List<LightMarker> markers = LightGizmo.CreateMarkers(camera, [directional], (float)Width / Height);
        Assert.That(markers, Has.Count.EqualTo(1));
        Point screen = Project(markers[0].Position, camera, (float)Width / Height);

        Assert.Multiple(() =>
        {
            Assert.That(screen.X, Is.EqualTo(Height * 0.2f).Within(0.1f));
            Assert.That(screen.Y, Is.EqualTo(Height * 0.2f).Within(0.1f));
        });
    }

    [Test]
    public void CreateMarkers_PlacesTheFirstDirectionalMarkerAtTheTopLeft_ForOtherCameras()
    {
        using var orthographic = (Camera3D.Resource)
            new OrthographicCamera { Width = { Value = Width } }.ToResource(CompositionContext.Default);
        using var side = (Camera3D.Resource)
            new PerspectiveCamera
            {
                Position = { Value = new Vector3(935.3074f, 0, 0) },
                Target = { Value = Vector3.Zero },
            }.ToResource(CompositionContext.Default);
        using var directional = (DirectionalLight3D.Resource)
            new DirectionalLight3D().ToResource(CompositionContext.Default);

        foreach (Camera3D.Resource camera in new[] { orthographic, side })
        {
            List<LightMarker> markers = LightGizmo.CreateMarkers(camera, [directional], (float)Width / Height);
            Assert.That(markers, Has.Count.EqualTo(1));
            Point screen = Project(markers[0].Position, camera, (float)Width / Height);

            Assert.Multiple(() =>
            {
                Assert.That(screen.X, Is.EqualTo(Height * 0.2f).Within(0.2f), camera.GetType().Name);
                Assert.That(screen.Y, Is.EqualTo(Height * 0.2f).Within(0.2f), camera.GetType().Name);
            });
        }
    }

    [Test]
    public void CreateMarkers_LaysTwelveDirectionalLightsInsideTheViewWithoutOverlap()
    {
        using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(CompositionContext.Default);
        var resources = new List<DirectionalLight3D.Resource>();
        try
        {
            for (int i = 0; i < 12; i++)
                resources.Add(
                    (DirectionalLight3D.Resource)new DirectionalLight3D().ToResource(CompositionContext.Default)
                );

            List<LightMarker> markers = LightGizmo.CreateMarkers(camera, resources, (float)Width / Height);
            Assert.That(markers, Has.Count.EqualTo(12));

            var points = new List<(Point Screen, float Radius)>(12);
            foreach (LightMarker marker in markers)
            {
                Point screen = Project(marker.Position, camera, (float)Width / Height);
                float pixelsPerUnit = Height * GizmoHitTester.ViewHeightFraction / marker.Scale;
                float radius = 0.16f * marker.Scale * pixelsPerUnit;
                points.Add((screen, radius));

                Assert.Multiple(() =>
                {
                    Assert.That(screen.X, Is.InRange(0f, Width), "marker must stay inside the view horizontally");
                    Assert.That(screen.Y, Is.InRange(0f, Height), "marker must stay inside the view vertically");
                });
            }

            for (int i = 0; i < points.Count; i++)
            {
                for (int j = i + 1; j < points.Count; j++)
                {
                    double dx = points[i].Screen.X - points[j].Screen.X;
                    double dy = points[i].Screen.Y - points[j].Screen.Y;
                    double distance = Math.Sqrt(dx * dx + dy * dy);
                    Assert.That(
                        distance,
                        Is.GreaterThan(points[i].Radius + points[j].Radius),
                        $"markers {i} and {j} overlap"
                    );
                }
            }
        }
        finally
        {
            foreach (DirectionalLight3D.Resource resource in resources)
                resource.Dispose();
        }
    }

    [Test]
    public void HitTest_ReturnsTheMarkerAtItsProjectedCenterAndMissesFarAway()
    {
        using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(CompositionContext.Default);
        using var point = (PointLight3D.Resource)new PointLight3D().ToResource(CompositionContext.Default);
        using var spot = (SpotLight3D.Resource)
            new SpotLight3D
            {
                Position = { Value = new Vector3(250, 0, 0) },
                Direction = { Value = new Vector3(0, 1, 0) },
            }.ToResource(CompositionContext.Default);
        using var directional = (DirectionalLight3D.Resource)
            new DirectionalLight3D().ToResource(CompositionContext.Default);

        List<LightMarker> markers = LightGizmo.CreateMarkers(camera, [point, spot, directional], (float)Width / Height);
        foreach (LightMarker marker in markers)
        {
            Point center = Project(marker.Position, camera, (float)Width / Height);
            LightMarker? hit = LightGizmo.HitTest(center, Width, Height, camera, markers);

            Assert.That(hit, Is.Not.Null);
            Assert.That(hit.GetValueOrDefault().Light, Is.SameAs(marker.Light));

            float pixelsPerUnit = Height * GizmoHitTester.ViewHeightFraction / marker.Scale;
            var away = new Point(center.X + 0.3f * marker.Scale * pixelsPerUnit, center.Y);
            Assert.That(LightGizmo.HitTest(away, Width, Height, camera, markers), Is.Null);
        }
    }

    [Test]
    public void HitTest_CoversTheWholeConeOfASpotLight()
    {
        using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(CompositionContext.Default);
        using var spot = (SpotLight3D.Resource)
            new SpotLight3D { Position = { Value = Vector3.Zero }, Direction = { Value = Vector3.UnitX } }.ToResource(
                CompositionContext.Default
            );

        List<LightMarker> markers = LightGizmo.CreateMarkers(camera, [spot], (float)Width / Height);
        LightMarker marker = markers.Single();

        Assert.Multiple(() =>
        {
            Assert.That(Hits(0.01f), Is.True, "the tip");
            Assert.That(Hits(0.27f), Is.True, "the wide end");
            Assert.That(Hits(-0.1f), Is.False, "behind the light");
        });

        bool Hits(float along) =>
            LightGizmo.HitTest(
                Project(marker.Position + Vector3.UnitX * (along * marker.Scale), camera, (float)Width / Height),
                Width,
                Height,
                camera,
                markers
            )
                is not null;
    }

    [Test]
    public void AHiddenRollRing_LeavesItsPlaceToTheRingsItCrosses()
    {
        using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(CompositionContext.Default);
        float scale = GizmoHitTester.GetWorldScale(camera, Vector3.Zero, (float)Width / Height);
        int takenByZ = 0;
        int lost = 0;
        for (int degrees = 0; degrees < 360; degrees += 2)
        {
            float angle = degrees * MathF.PI / 180f;
            // Around the X ring, seen from the side.
            var orientation = Quaternion.CreateFromYawPitchRoll(0.6f, 0.4f, 0f);
            Vector3 onXRing =
                new Vector3(0, MathF.Cos(angle), MathF.Sin(angle)) * GizmoDimensions.RotateRingRadius * scale;
            Point point = Project(Vector3.Transform(onXRing, orientation), camera, (float)Width / Height);
            if (Hit(hasZHandle: true) == GizmoAxis.Z)
                takenByZ++;
            if (Hit(hasZHandle: false) is not (GizmoAxis.X or GizmoAxis.Y))
                lost++;

            GizmoAxis Hit(bool hasZHandle) =>
                GizmoHitTester.HitTest(
                    point,
                    Width,
                    Height,
                    camera,
                    Vector3.Zero,
                    orientation,
                    GizmoMode.Rotate,
                    GizmoSpace.Local,
                    hasZHandle
                );
        }

        Assert.Multiple(() =>
        {
            Assert.That(takenByZ, Is.GreaterThan(0), "the control: the Z ring takes some of the X ring's points");
            Assert.That(lost, Is.Zero);
        });
    }

    [Test]
    public void HitTest_ChoosesTheMarkerNearerToTheClick()
    {
        using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(CompositionContext.Default);
        using var first = (PointLight3D.Resource)
            new PointLight3D { Position = { Value = Vector3.Zero } }.ToResource(CompositionContext.Default);
        using var second = (PointLight3D.Resource)
            new PointLight3D { Position = { Value = new Vector3(0, 10, 0) } }.ToResource(CompositionContext.Default);

        List<LightMarker> markers = LightGizmo.CreateMarkers(camera, [first, second], (float)Width / Height);
        Assert.That(markers, Has.Count.EqualTo(2));

        Point secondCenter = Project(markers[1].Position, camera, (float)Width / Height);
        LightMarker? hit = LightGizmo.HitTest(secondCenter, Width, Height, camera, markers);

        Assert.That(hit, Is.Not.Null);
        Assert.That(hit.GetValueOrDefault().Light, Is.SameAs(markers[1].Light));
    }

    private static Point Project(Vector3 position, Camera3D.Resource camera, float aspectRatio)
    {
        Matrix4x4 viewProjection = camera.GetViewMatrix() * camera.GetProjectionMatrix(aspectRatio);
        Vector4 clip = Vector4.Transform(new Vector4(position, 1f), viewProjection);
        Vector3 ndc = new(clip.X / clip.W, clip.Y / clip.W, clip.Z / clip.W);
        return new Point((ndc.X + 1f) * 0.5f * Width, (1f - ndc.Y) * 0.5f * Height);
    }
}
