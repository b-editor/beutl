using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;

namespace Beutl.Graphics3DTests;

/// <summary>
/// Checks that parts outside the camera's view do not reach the geometry and transparent passes.
/// Skips when no 3D-capable GPU is present.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class FrustumCullingTests
{
    private const int Size = 128;

    // Visible at z = 0 with a 90-degree field of view at distance 10 and a square target: x, y in [-10, 10].
    private const int CrossingX = 64;
    private const int CrossingY = 124;

    private IGraphicsContext _context = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _context = GpuTestEnvironment.EnsureAvailable();
    }

    [TestCase(1)]
    [TestCase(4)]
    public void OutsideObjects_DoNotChangeThePictureOrReachThePasses(int sampleCount)
    {
        var result = GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext composition = CompositionContext.Default;
            using Camera3D.Resource camera = CreateCameraResource(composition);
            List<Object3D.Resource> fullObjects = CreateObjects(composition, includeOutside: true);
            List<Object3D.Resource> reducedObjects = CreateObjects(composition, includeOutside: false);
            try
            {
                return (
                    Full: Render(composition, camera, fullObjects, sampleCount),
                    Reduced: Render(composition, camera, reducedObjects, sampleCount)
                );
            }
            finally
            {
                DisposeAll(fullObjects);
                DisposeAll(reducedObjects);
            }
        });

        Assert.Multiple(() =>
        {
            Assert.That(
                result.Full.Pixels,
                Is.EqualTo(result.Reduced.Pixels),
                "Objects outside the view must not change the picture."
            );
            Assert.That(result.Full.DrawnParts, Is.EqualTo(3), "Only the three opaque parts in view are drawn.");
            Assert.That(result.Reduced.DrawnParts, Is.EqualTo(3));
            Assert.That(
                result.Full.TransparentEntries,
                Is.EqualTo(0),
                "The transparent card outside the view must not enter the transparent list."
            );
            Assert.That(result.Reduced.TransparentEntries, Is.EqualTo(0));
            Assert.That(
                ReadPixel(result.Full.Pixels, CrossingX, CrossingY).X,
                Is.GreaterThan(0.05f),
                "The cube crossing the view edge must stay in the picture."
            );
            Assert.That(ReadPixel(result.Reduced.Pixels, CrossingX, CrossingY).X, Is.GreaterThan(0.05f));
        });
    }

    private (byte[] Pixels, int DrawnParts, int TransparentEntries) Render(
        CompositionContext composition,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        int sampleCount
    )
    {
        using var renderer = new Renderer3D(_context, sampleCount);
        renderer.Initialize(Size, Size);
        renderer.Render(composition, camera, objects, [], Colors.Black, Colors.White, 1f);
        return (renderer.DownloadPixels(), renderer.DrawnPartCount, renderer.TransparentEntryCount);
    }

    private static Camera3D.Resource CreateCameraResource(CompositionContext composition)
    {
        var camera = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, -10) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 90f },
            NearPlane = { Value = 1f },
            FarPlane = { Value = 100f },
        };
        return (Camera3D.Resource)camera.ToResource(composition);
    }

    private static List<Object3D.Resource> CreateObjects(CompositionContext composition, bool includeOutside)
    {
        var objects = new List<Object3D.Resource>
        {
            CreateCube(composition, new Vector3(-3, -2, 0), 2f, Color.FromRgb(60, 200, 90)),
            CreateCube(composition, new Vector3(3, 2, 0), 2f, Color.FromRgb(70, 130, 230)),
            // Crosses the bottom edge of the view, so only part of it is visible.
            CreateCube(composition, new Vector3(0, 9, 0), 3f, Color.FromRgb(230, 60, 60)),
        };

        if (includeOutside)
        {
            objects.Add(CreateCube(composition, new Vector3(0, 0, -15), 2f, Color.FromRgb(200, 200, 60)));
            objects.Add(CreateCube(composition, new Vector3(60, 0, 0), 2f, Color.FromRgb(200, 60, 200)));
            objects.Add(CreateCube(composition, new Vector3(0, 0, 120), 2f, Color.FromRgb(60, 200, 200)));
            objects.Add(CreateTransparentCard(composition));
        }

        return objects;
    }

    private static Cube3D.Resource CreateCube(CompositionContext composition, Vector3 position, float size, Color color)
    {
        var cube = new Cube3D
        {
            Width = { Value = size },
            Height = { Value = size },
            Depth = { Value = size },
            Position = { Value = position },
            Material =
            {
                Value = new PBRMaterial
                {
                    Albedo = { Value = color },
                    Roughness = { Value = 0.5f },
                    Metallic = { Value = 0f },
                },
            },
        };
        return (Cube3D.Resource)cube.ToResource(composition);
    }

    private static Plane3D.Resource CreateTransparentCard(CompositionContext composition)
    {
        var card = new Plane3D
        {
            Width = { Value = 20f },
            Height = { Value = 20f },
            Position = { Value = new Vector3(60, 0, 30) },
            Rotation = { Value = new Vector3(90, 0, 0) },
            Material =
            {
                Value = new UnlitMaterial
                {
                    Color = { Value = Color.FromRgb(255, 120, 170) },
                    Opacity = { Value = 0.5f },
                    AlphaMode = { Value = AlphaMode.Blend },
                },
            },
        };
        return (Plane3D.Resource)card.ToResource(composition);
    }

    private static Vector4 ReadPixel(byte[] pixels, int x, int y)
    {
        ReadOnlySpan<Half> rgba = MemoryMarshal.Cast<byte, Half>(pixels.AsSpan(((y * Size) + x) * 8, 8));
        return new Vector4((float)rgba[0], (float)rgba[1], (float)rgba[2], (float)rgba[3]);
    }

    private static void DisposeAll(List<Object3D.Resource> objects)
    {
        foreach (Object3D.Resource obj in objects)
            obj.Dispose();
    }
}
