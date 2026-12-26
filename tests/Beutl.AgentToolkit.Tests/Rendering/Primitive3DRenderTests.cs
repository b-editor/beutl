using System.Numerics;
using Beutl.AgentToolkit.Rendering;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Rendering;

// Renders each round primitive through the whole scene pipeline under the default camera. Exact values are not
// compared: the default 4x MSAA and the lighting differ from GPU to GPU, SwiftShader included.
[NonParallelizable]
public sealed class Primitive3DRenderTests
{
    private const float RenderScale = 0.5f;
    private const int Width = 960;
    private const int Height = 540;

    // Each primitive at its defaults, with a point on it whose surface faces the camera.
    private static IEnumerable<TestCaseData> Primitives()
    {
        yield return new TestCaseData(
            (Func<Object3D>)(() => new Cylinder3D()),
            new Vector3(0, 0, -100)
        ).SetArgDisplayNames(nameof(Cylinder3D));
        yield return new TestCaseData((Func<Object3D>)(() => new Cone3D()), new Vector3(0, 0, -50)).SetArgDisplayNames(
            nameof(Cone3D)
        );
        // The top of the ring, on the front of the tube.
        yield return new TestCaseData(
            (Func<Object3D>)(() => new Torus3D()),
            new Vector3(0, -80, -20)
        ).SetArgDisplayNames(nameof(Torus3D));
        yield return new TestCaseData(
            (Func<Object3D>)(() => new Capsule3D()),
            new Vector3(0, 0, -50)
        ).SetArgDisplayNames(nameof(Capsule3D));
    }

    [TestCaseSource(nameof(Primitives))]
    public async Task TheFootprint_CoversWhereTheCameraProjectsTheMesh(Func<Object3D> create, Vector3 facingPoint)
    {
        TestGpu.RequireAnyDevice();

        float[] pixels = await RenderAsync([create(), new DirectionalLight3D(), new Scene3D()]);

        (int left, int top, int right, int bottom) = OpaqueBounds(pixels);
        (float expectedLeft, float expectedTop, float expectedRight, float expectedBottom) = ProjectedBounds(create());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(left, Is.EqualTo(expectedLeft).Within(2f), "left");
            Assert.That(top, Is.EqualTo(expectedTop).Within(2f), "top");
            Assert.That(right, Is.EqualTo(expectedRight).Within(2f), "right");
            Assert.That(bottom, Is.EqualTo(expectedBottom).Within(2f), "bottom");
        }
    }

    // The default light shines along (0.5, 1, 1), from over the camera's shoulder, so the side facing the camera is
    // lit. Normals that pointed into the solid would leave it at the ambient light alone.
    [TestCaseSource(nameof(Primitives))]
    public async Task TheSideFacingTheCamera_IsLitByTheDefaultLight(Func<Object3D> create, Vector3 facingPoint)
    {
        TestGpu.RequireAnyDevice();

        float[] lit = await RenderAsync([create(), new DirectionalLight3D(), new Scene3D()]);
        float[] ambientOnly = await RenderAsync([create(), new Scene3D()]);

        Vector2 pixel = Project(ViewProjection(), facingPoint);
        float litLuminance = Luminance(lit, pixel);
        float ambientLuminance = Luminance(ambientOnly, pixel);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ambientLuminance, Is.GreaterThan(0.05f), $"the surface is drawn at {pixel}");
            Assert.That(litLuminance, Is.GreaterThan(ambientLuminance + 0.1f), $"lit at {pixel}");
        }
    }

    private static Matrix4x4 ViewProjection()
    {
        using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(CompositionContext.Default);
        return camera.GetViewMatrix() * camera.GetProjectionMatrix((float)Width / Height);
    }

    // Projects like HitTester3D unprojects: NDC y up, image y down.
    private static Vector2 Project(Matrix4x4 viewProjection, Vector3 world)
    {
        Vector4 clip = Vector4.Transform(new Vector4(world, 1), viewProjection);
        return new Vector2((clip.X / clip.W + 1) / 2 * Width, (1 - (clip.Y / clip.W)) / 2 * Height);
    }

    private static (float Left, float Top, float Right, float Bottom) ProjectedBounds(Object3D obj)
    {
        Matrix4x4 viewProjection = ViewProjection();
        using var resource = (Object3D.Resource)obj.ToResource(CompositionContext.Default);
        float left = float.MaxValue,
            top = float.MaxValue,
            right = float.MinValue,
            bottom = float.MinValue;
        foreach (Vertex3D vertex in resource.GetMesh()!.GetVertices())
        {
            Vector2 point = Project(viewProjection, vertex.Position);
            left = Math.Min(left, point.X);
            top = Math.Min(top, point.Y);
            right = Math.Max(right, point.X);
            bottom = Math.Max(bottom, point.Y);
        }

        return (left, top, right, bottom);
    }

    private static float Luminance(float[] pixels, Vector2 point)
    {
        int index = (((int)point.Y * Width) + (int)point.X) * 4;
        return (0.2126f * pixels[index]) + (0.7152f * pixels[index + 1]) + (0.0722f * pixels[index + 2]);
    }

    private static (int Left, int Top, int Right, int Bottom) OpaqueBounds(float[] pixels)
    {
        int left = int.MaxValue,
            top = int.MaxValue,
            right = int.MinValue,
            bottom = int.MinValue;
        for (int i = 0; i < pixels.Length / 4; i++)
        {
            if (pixels[(i * 4) + 3] < 0.5f)
                continue;
            int x = i % Width;
            int y = i / Width;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x + 1);
            bottom = Math.Max(bottom, y + 1);
        }

        return (left, top, right, bottom);
    }

    private static async Task<float[]> RenderAsync(EngineObject[] objects)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"beutl-3d-primitives-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var scene = new Scene(1920, 1080, "primitives")
            {
                Duration = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(Path.Combine(dir, "Scene.scene")),
            };
            var element = new Element
            {
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(Path.Combine(dir, "element.belm")),
            };
            foreach (EngineObject obj in objects)
            {
                element.AddObject(obj);
            }

            scene.Children.Add(element);
            using Bitmap bitmap = await new StillRenderer(new DecoderRegistry(new())).RenderBitmapAsync(
                scene,
                MediaTime.Zero,
                RenderScale,
                CancellationToken.None,
                TestFonts.Manager
            );
            Assert.That(bitmap.Width, Is.EqualTo(Width));
            Assert.That(bitmap.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
            return bitmap.GetPixelSpan<Half>().ToArray().Select(static v => (float)v).ToArray();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
