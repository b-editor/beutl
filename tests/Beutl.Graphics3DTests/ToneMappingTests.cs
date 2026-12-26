using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shaders;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class ToneMappingTests
{
    private static readonly Rect s_bounds = new(0, 0, 4, 4);

    [TestCase(ToneMappingOperator.Reinhard)]
    [TestCase(ToneMappingOperator.Aces)]
    [TestCase(ToneMappingOperator.Hable)]
    public void CurveMapsStraightChannelsAndPreservesPremultiplication(ToneMappingOperator op)
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            foreach (float exposure in new[] { 0f, -2f, 1f })
            {
                foreach (float alpha in new[] { 1f, 0.5f })
                {
                    foreach (float straight in new[] { 0f, 0.18f, 1f, 4f, 16f })
                    {
                        var effect = new ToneMapping { Operator = { Value = op }, Exposure = { Value = exposure } };
                        var source = new Vector4(straight * alpha, straight * alpha, straight * alpha, alpha);
                        Vector4 actual = Run(effect, source);
                        float mapped = Curve(op, straight * MathF.Pow(2f, exposure)) * alpha;
                        float tolerance = Tolerance(mapped);
                        Assert.Multiple(() =>
                        {
                            Assert.That(
                                actual.X,
                                Is.EqualTo(mapped).Within(tolerance),
                                $"Operator={op}, exposure={exposure}, alpha={alpha}, straight={straight}, R"
                            );
                            Assert.That(
                                actual.Y,
                                Is.EqualTo(mapped).Within(tolerance),
                                $"Operator={op}, exposure={exposure}, alpha={alpha}, straight={straight}, G"
                            );
                            Assert.That(
                                actual.Z,
                                Is.EqualTo(mapped).Within(tolerance),
                                $"Operator={op}, exposure={exposure}, alpha={alpha}, straight={straight}, B"
                            );
                            Assert.That(
                                actual.W,
                                Is.EqualTo(alpha).Within(tolerance),
                                $"Operator={op}, exposure={exposure}, alpha={alpha}, straight={straight}, A"
                            );
                        });
                    }
                }
            }
        });
    }

    [TestCase(ToneMappingOperator.Reinhard, 1f)]
    [TestCase(ToneMappingOperator.Reinhard, 0.5f)]
    [TestCase(ToneMappingOperator.Aces, 1f)]
    [TestCase(ToneMappingOperator.Aces, 0.5f)]
    [TestCase(ToneMappingOperator.Hable, 1f)]
    [TestCase(ToneMappingOperator.Hable, 0.5f)]
    public void CurveMapsEachChannelIndependently(ToneMappingOperator op, float alpha)
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var effect = new ToneMapping { Operator = { Value = op } };
            var straight = new Vector4(4f, 1f, 0.25f, 1f);
            var source = new Vector4(straight.X * alpha, straight.Y * alpha, straight.Z * alpha, alpha);
            Vector4 actual = Run(effect, source);
            float[] expected =
            [
                Curve(op, straight.X) * alpha,
                Curve(op, straight.Y) * alpha,
                Curve(op, straight.Z) * alpha,
                alpha,
            ];
            Assert.Multiple(() =>
            {
                Assert.That(
                    actual.X,
                    Is.EqualTo(expected[0]).Within(Tolerance(expected[0])),
                    $"Operator={op}, alpha={alpha}, R"
                );
                Assert.That(
                    actual.Y,
                    Is.EqualTo(expected[1]).Within(Tolerance(expected[1])),
                    $"Operator={op}, alpha={alpha}, G"
                );
                Assert.That(
                    actual.Z,
                    Is.EqualTo(expected[2]).Within(Tolerance(expected[2])),
                    $"Operator={op}, alpha={alpha}, B"
                );
                Assert.That(
                    actual.W,
                    Is.EqualTo(expected[3]).Within(Tolerance(expected[3])),
                    $"Operator={op}, alpha={alpha}, A"
                );
            });
        });
    }

    private const int SceneSize = 128;

    [Test]
    public void Scene3DHighlightsReachToneMappingAndKeepDetail()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            Scene3D scene = CreateLitScene();
            byte[] rawBytes;
            using (Scene3D.Resource resource = scene.ToResource(CompositionContext.Default))
            {
                bool changed = false;
                resource.Reconcile(scene, CompositionContext.Default, ref changed);
                using var node = new Scene3DRenderNode(resource);
                node.Update(resource);
                using var renderer = new RenderNodeRenderer(node, SceneRequest);
                using RenderNodeRasterization raster = renderer.Rasterize();
                Assert.That(raster.Bitmap, Is.Not.Null);
                Assert.That(resource.Renderer, Is.Not.Null);
                rawBytes = resource.Renderer!.DownloadPixels();
            }

            ReadOnlySpan<Half> raw = MemoryMarshal.Cast<byte, Half>(rawBytes);
            float maxRaw = 0f;
            int brightCount = 0;
            for (int i = 0; i < SceneSize * SceneSize; i++)
            {
                float value = (float)raw[i * 4];
                maxRaw = MathF.Max(maxRaw, value);
                if (value > 2f)
                    brightCount++;
            }

            Assert.Multiple(() =>
            {
                Assert.That(maxRaw, Is.GreaterThan(2f), "The raw 3D output must hold values clearly above 1.0.");
                Assert.That(brightCount, Is.GreaterThan(16), "Expected a bright area above 2.0.");
            });

            scene.FilterEffect.Value = new ToneMapping();
            using Scene3D.Resource filtered = scene.ToResource(CompositionContext.Default);
            bool filteredChanged = false;
            filtered.Reconcile(scene, CompositionContext.Default, ref filteredChanged);
            using var filteredNode = new DrawableRenderNode(filtered);
            using (var context = new GraphicsContext2D(filteredNode, new Size(SceneSize, SceneSize)))
            {
                filtered.Render(context);
            }

            using var filteredRenderer = new RenderNodeRenderer(filteredNode, SceneRequest);
            using RenderNodeRasterization filteredRaster = filteredRenderer.Rasterize();
            Bitmap bitmap = filteredRaster.Bitmap ?? throw new AssertionException("Expected a rasterized bitmap.");
            ReadOnlySpan<ushort> processed = bitmap.GetPixelSpan<ushort>();

            float minBright = float.MaxValue;
            float maxBright = 0f;
            int differing = 0;
            for (int i = 0; i < SceneSize * SceneSize; i++)
            {
                if ((float)raw[i * 4] <= 2f)
                    continue;

                float value = (float)BitConverter.UInt16BitsToHalf(processed[i * 4]);
                minBright = MathF.Min(minBright, value);
                maxBright = MathF.Max(maxBright, value);
                if (MathF.Abs(value - 0.5f) > 0.01f)
                    differing++;
            }

            Assert.Multiple(() =>
            {
                Assert.That(differing, Is.EqualTo(brightCount), "Every raw highlight must be tone mapped.");
                Assert.That(
                    maxBright,
                    Is.GreaterThan(0.67f),
                    "A highlight above 2.0 must map above 0.67, not clip to 0.5 at 1.0."
                );
                Assert.That(maxBright, Is.LessThan(1f), "Reinhard output stays below 1.0.");
                Assert.That(
                    maxBright - minBright,
                    Is.GreaterThan(0.01f),
                    "The bright area must keep shading instead of becoming flat."
                );
            });
        });
    }

    private static RenderNodeRenderRequest SceneRequest =>
        new()
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, SceneSize, SceneSize),
            OutputScale = 1,
            MaxWorkingScale = 1,
            CacheOptions = RenderCacheOptions.Disabled,
        };

    private static Scene3D CreateLitScene()
    {
        var scene = new Scene3D
        {
            RenderWidth = { Value = SceneSize },
            RenderHeight = { Value = SceneSize },
            BackgroundColor = { Value = Colors.Black },
            AmbientIntensity = { Value = 0.2f },
        };
        scene.Camera.Value = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, -4.8f) },
            Target = { Value = Vector3.Zero },
            Up = { Value = Vector3.UnitY },
            FieldOfView = { Value = 45f },
            NearPlane = { Value = 0.1f },
            FarPlane = { Value = 100f },
        };
        scene.Objects.Add(
            new Sphere3D
            {
                Radius = { Value = 1f },
                Material = { Value = new PBRMaterial { Albedo = { Value = Colors.White } } },
            }
        );
        scene.Lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = new Vector3(0.25f, 0.35f, 1f) },
                Color = { Value = Colors.White },
                Intensity = { Value = 6f },
            }
        );
        return scene;
    }

    private static Vector4 Run(FilterEffect effect, Vector4 source)
    {
        using FilterEffect.Resource resource = effect.ToResource(CompositionContext.Default);
        using var context = new FilterEffectContext(s_bounds);
        context.ApplyTransactional(resource);
        ShaderDescription description = ((FEItem_Shader)context.GetOrderedItems().Single()).Description;

        using var sourceNode = new RectangleRenderNode(s_bounds, Brushes.Resource.White, null);
        using var root = new ConstantShaderNode(sourceNode, description, source);
        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = s_bounds,
                OutputScale = 1,
                MaxWorkingScale = 1,
                CacheOptions = RenderCacheOptions.Disabled,
            }
        );
        using RenderNodeRasterization raster = renderer.Rasterize();
        Bitmap bitmap = raster.Bitmap ?? throw new AssertionException("Expected a rasterized bitmap.");
        ReadOnlySpan<ushort> pixels = bitmap.GetPixelSpan<ushort>();
        return new Vector4(
            (float)BitConverter.UInt16BitsToHalf(pixels[0]),
            (float)BitConverter.UInt16BitsToHalf(pixels[1]),
            (float)BitConverter.UInt16BitsToHalf(pixels[2]),
            (float)BitConverter.UInt16BitsToHalf(pixels[3])
        );
    }

    private static float Tolerance(float value) => MathF.Max(0.001f, value / 512f);

    private static float Curve(ToneMappingOperator op, float c)
    {
        c = MathF.Max(c, 0f);
        return op switch
        {
            ToneMappingOperator.Reinhard => c / (1f + c),
            ToneMappingOperator.Aces => Math.Clamp(
                (c * (2.51f * c + 0.03f)) / (c * (2.43f * c + 0.59f) + 0.14f),
                0f,
                1f
            ),
            ToneMappingOperator.Hable => HablePartial(c) / HablePartial(11.2f),
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
        };
    }

    private static float HablePartial(float x)
    {
        const float A = 0.15f,
            B = 0.50f,
            C = 0.10f,
            D = 0.20f,
            E = 0.02f,
            F = 0.30f;
        return ((x * (A * x + C * B) + D * E) / (x * (A * x + B) + D * F)) - E / F;
    }

    private sealed class ConstantShaderNode(RenderNode source, ShaderDescription description, Vector4 color)
        : RenderNode
    {
        private readonly RenderNode[] _children = [source];

        public override ReadOnlySpan<RenderNode> ChildNodes => _children;

        public override void Process(RenderNodeContext context)
        {
            foreach (RenderFragmentHandle input in context.RecordSubtree(source))
            {
                RenderFragmentHandle colored = context.ShaderGraph(input, ShaderGraphTests.ColorGraph(color));
                RenderFragmentHandle output = context.Shader(colored, description);
                context.Publish(context.Blend(output, BlendMode.SrcOver));
            }
        }
    }
}
