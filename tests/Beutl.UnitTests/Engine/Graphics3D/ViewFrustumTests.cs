using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Meshes;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public class ViewFrustumTests
{
    private const float AspectRatio = 1f;

    // Camera at z = -10 looking at the origin, with a 1..100 depth range. For both projections below the view
    // spans x and y in [-10, 10] at z = 0, and the near and far planes sit at z = -9 and z = 90.
    private const float NearWorldZ = -15f;
    private const float FarWorldZ = 120f;

    [Test]
    public void Perspective_BoxInFront_IsVisible()
    {
        Assert.That(MayContain(CreatePerspectiveCamera(), Box(Vector3.Zero, 0.5f)), Is.True);
    }

    [Test]
    public void Perspective_BoxLeft_IsCulled()
    {
        Assert.That(MayContain(CreatePerspectiveCamera(), Box(new Vector3(-20, 0, 0), 0.5f)), Is.False);
    }

    [Test]
    public void Perspective_BoxRight_IsCulled()
    {
        Assert.That(MayContain(CreatePerspectiveCamera(), Box(new Vector3(20, 0, 0), 0.5f)), Is.False);
    }

    [Test]
    public void Perspective_BoxAbove_IsCulled()
    {
        Assert.That(MayContain(CreatePerspectiveCamera(), Box(new Vector3(0, -20, 0), 0.5f)), Is.False);
    }

    [Test]
    public void Perspective_BoxBelow_IsCulled()
    {
        Assert.That(MayContain(CreatePerspectiveCamera(), Box(new Vector3(0, 20, 0), 0.5f)), Is.False);
    }

    [Test]
    public void Perspective_BoxBehindCamera_IsCulled()
    {
        Assert.That(MayContain(CreatePerspectiveCamera(), Box(new Vector3(0, 0, NearWorldZ), 0.5f)), Is.False);
    }

    [Test]
    public void Perspective_BoxBeyondFarPlane_IsCulled()
    {
        Assert.That(MayContain(CreatePerspectiveCamera(), Box(new Vector3(0, 0, FarWorldZ), 0.5f)), Is.False);
    }

    [Test]
    public void Perspective_BoxCrossingLeftPlane_IsVisible()
    {
        // At z = 0 the left plane is x = -10; the box spans x in [-10.5, -8.5].
        Assert.That(MayContain(CreatePerspectiveCamera(), Box(new Vector3(-9.5f, 0, 0), 1f)), Is.True);
    }

    [Test]
    public void Perspective_BoxAroundCamera_IsVisible()
    {
        Assert.That(MayContain(CreatePerspectiveCamera(), Box(new Vector3(0, 0, -10), 2f)), Is.True);
    }

    [Test]
    public void Orthographic_BoxInFront_IsVisible()
    {
        Assert.That(MayContain(CreateOrthographicCamera(), Box(Vector3.Zero, 0.5f)), Is.True);
    }

    [Test]
    public void Orthographic_BoxLeft_IsCulled()
    {
        Assert.That(MayContain(CreateOrthographicCamera(), Box(new Vector3(-20, 0, 0), 0.5f)), Is.False);
    }

    [Test]
    public void Orthographic_BoxRight_IsCulled()
    {
        Assert.That(MayContain(CreateOrthographicCamera(), Box(new Vector3(20, 0, 0), 0.5f)), Is.False);
    }

    [Test]
    public void Orthographic_BoxAbove_IsCulled()
    {
        Assert.That(MayContain(CreateOrthographicCamera(), Box(new Vector3(0, -20, 0), 0.5f)), Is.False);
    }

    [Test]
    public void Orthographic_BoxBelow_IsCulled()
    {
        Assert.That(MayContain(CreateOrthographicCamera(), Box(new Vector3(0, 20, 0), 0.5f)), Is.False);
    }

    [Test]
    public void Orthographic_BoxBehindCamera_IsCulled()
    {
        Assert.That(MayContain(CreateOrthographicCamera(), Box(new Vector3(0, 0, NearWorldZ), 0.5f)), Is.False);
    }

    [Test]
    public void Orthographic_BoxBeyondFarPlane_IsCulled()
    {
        Assert.That(MayContain(CreateOrthographicCamera(), Box(new Vector3(0, 0, FarWorldZ), 0.5f)), Is.False);
    }

    [Test]
    public void Orthographic_BoxCrossingLeftPlane_IsVisible()
    {
        Assert.That(MayContain(CreateOrthographicCamera(), Box(new Vector3(-9.5f, 0, 0), 1f)), Is.True);
    }

    [Test]
    public void Orthographic_BoxAroundCamera_IsVisible()
    {
        Assert.That(MayContain(CreateOrthographicCamera(), Box(new Vector3(0, 0, -10), 2f)), Is.True);
    }

    [Test]
    public void RotatedAndScaledWorldMatrix_BoxMovedIntoView_IsVisible()
    {
        var localBox = Box(Vector3.Zero, 1f);
        Matrix4x4 world =
            Matrix4x4.CreateScale(3f) * Matrix4x4.CreateRotationY(0.6f) * Matrix4x4.CreateTranslation(0f, 0f, 50f);

        Assert.That(MayContain(CreatePerspectiveCamera(), localBox, world), Is.True);
    }

    [Test]
    public void RotatedAndScaledWorldMatrix_BoxMovedOutOfView_IsCulled()
    {
        var localBox = Box(Vector3.Zero, 1f);
        Matrix4x4 world =
            Matrix4x4.CreateScale(3f) * Matrix4x4.CreateRotationY(0.6f) * Matrix4x4.CreateTranslation(200f, 0f, 50f);

        Assert.That(MayContain(CreatePerspectiveCamera(), localBox, world), Is.False);
    }

    [Test]
    public void NonFiniteBoxOrWorldMatrix_IsVisible()
    {
        var nonFiniteBox = new BoundingBox(new Vector3(float.NaN, 0, 0), new Vector3(1, 1, 1));
        Matrix4x4 nonFiniteWorld = Matrix4x4.CreateTranslation(float.NaN, 0, 0);

        Assert.Multiple(() =>
        {
            Assert.That(MayContain(CreatePerspectiveCamera(), nonFiniteBox), Is.True);
            Assert.That(MayContain(CreatePerspectiveCamera(), Box(Vector3.Zero, 0.5f), nonFiniteWorld), Is.True);
        });
    }

    private static bool MayContain(Camera3D camera, BoundingBox box, Matrix4x4? world = null)
    {
        using var resource = (Camera3D.Resource)camera.ToResource(CompositionContext.Default);
        var frustum = new ViewFrustum(camera.GetViewProjectionMatrix(resource, AspectRatio));
        return frustum.MayContain(box, world ?? Matrix4x4.Identity);
    }

    private static PerspectiveCamera CreatePerspectiveCamera() =>
        new()
        {
            Position = { Value = new Vector3(0, 0, -10) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 90f },
            NearPlane = { Value = 1f },
            FarPlane = { Value = 100f },
        };

    private static OrthographicCamera CreateOrthographicCamera() =>
        new()
        {
            Position = { Value = new Vector3(0, 0, -10) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            Width = { Value = 20f },
            NearPlane = { Value = 1f },
            FarPlane = { Value = 100f },
        };

    private static BoundingBox Box(Vector3 center, float halfSize) =>
        new(center - new Vector3(halfSize), center + new Vector3(halfSize));
}
