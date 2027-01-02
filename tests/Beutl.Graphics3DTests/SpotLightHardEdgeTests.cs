using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public class SpotLightHardEdgeTests
{
    private const int Size = 128;

    [TestCase(0.5f, 0.5f, false)]
    [TestCase(0.5f, 0.5f, true)]
    [TestCase(1f, 0.5f, false)]
    [TestCase(30f, 30f, false)]
    [TestCase(45f, 30f, true)]
    public void InnerConeNotNarrowerThanOuter_LightsTheWholeCone(float inner, float outer, bool transparent)
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(context);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);

            // The cone covers a quarter of the frame's width on each side of the center.
            float distance = 100f / MathF.Tan(outer * MathF.PI / 180f);
            var camera = new OrthographicCamera
            {
                Position = { Value = new Vector3(0f, -1000f, 0f) },
                Target = { Value = Vector3.Zero },
                Up = { Value = new Vector3(0f, 0f, -1f) },
                Width = { Value = 400f },
                NearPlane = { Value = 1f },
                FarPlane = { Value = 3000f },
            };
            using var cameraResource = (Camera3D.Resource)camera.ToResource(composition);
            var floor = new Cube3D
            {
                Width = { Value = 2000f },
                Height = { Value = 20f },
                Depth = { Value = 2000f },
                Position = { Value = new Vector3(0f, 10f, 0f) },
            };
            floor.Material.Value = transparent
                ? new TransparentMaterial { Color = { Value = Colors.White }, Opacity = { Value = 0.5f }, Roughness = { Value = 0.9f } }
                : new PBRMaterial { Albedo = { Value = Colors.White }, Roughness = { Value = 0.9f }, Metallic = { Value = 0f } };
            using var floorResource = (Object3D.Resource)floor.ToResource(composition);

            float[] Render(float innerAngle, float outerAngle)
            {
                var light = new SpotLight3D
                {
                    Position = { Value = new Vector3(0f, -distance, 0f) },
                    Direction = { Value = Vector3.UnitY },
                    Intensity = { Value = 2f },
                    Range = { Value = distance * 2 },
                    InnerConeAngle = { Value = innerAngle },
                    OuterConeAngle = { Value = outerAngle },
                    ConstantAttenuation = { Value = 1f },
                    LinearAttenuation = { Value = 0f },
                    QuadraticAttenuation = { Value = 0f },
                };
                using var lightResource = (Light3D.Resource)light.ToResource(composition);
                renderer.Render(composition, cameraResource, [floorResource], [lightResource], Colors.Black, Colors.White, 0f);
                ReadOnlySpan<Half> pixels = MemoryMarshal.Cast<byte, Half>(renderer.DownloadPixels());
                var row = new float[Size];
                for (int x = 0; x < Size; x++)
                    row[x] = (float)pixels[(Size / 2 * Size + x) * 4];
                return row;
            }

            float[] full = Render(80f, 85f);
            float[] actual = Render(inner, outer);

            Assert.That(full[Size / 2], Is.GreaterThan(0.05f));
            foreach (int x in new[] { Size / 2, Size / 2 + Size / 8, Size / 2 + Size / 5 })
                Assert.That(actual[x], Is.EqualTo(full[x]).Within(0.005f), $"inside the cone at {x}");
            Assert.That(actual[Size / 2 + Size * 3 / 10], Is.LessThan(0.005f), "outside the cone");
        });
    }
}
