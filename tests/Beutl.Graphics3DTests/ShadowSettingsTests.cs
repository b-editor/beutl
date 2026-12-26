using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;

namespace Beutl.Graphics3DTests;

/// <summary>
/// GPU tests for shadow softness and shadow map resolution. Skips when no 3D-capable GPU is present.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ShadowSettingsTests
{
    private const int Width = 128;
    private const int Height = 128;
    private const float FrameWidth = 200f;
    private const float FrameCenterX = -80f;
    private const float ShadowMapSize = 1400f;

    [Test]
    public void SoftnessWidensPenumbra_ForAllLightTypes()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            foreach (string kind in new[] { "directional", "spot", "point" })
            {
                using var harness = new ShadowSceneHarness(context);
                int w1 = MeasurePenumbra(harness, kind, 1f);
                int w10 = MeasurePenumbra(harness, kind, 10f);
                int w20 = MeasurePenumbra(harness, kind, 20f);
                TestContext.Out.WriteLine($"{kind}: softness 1={w1}, 10={w10}, 20={w20}");
                Assert.Multiple(() =>
                {
                    Assert.That(w10, Is.GreaterThan(w1), $"{kind}: softness 10 must widen the penumbra.");
                    Assert.That(w20, Is.GreaterThan(w10), $"{kind}: softness 20 must widen it further.");
                });
            }
        });
    }

    [Test]
    public void ZeroSoftness_IsNotWiderThanOne()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            foreach (string kind in new[] { "directional", "spot", "point" })
            {
                using var harness = new ShadowSceneHarness(context);
                int w0 = MeasurePenumbra(harness, kind, 0f);
                int w1 = MeasurePenumbra(harness, kind, 1f);
                TestContext.Out.WriteLine($"{kind}: softness 0={w0}, 1={w1}");
                Assert.That(w0, Is.LessThanOrEqualTo(w1), $"{kind}: softness 0 must not widen the penumbra.");
            }
        });
    }

    [Test]
    public void Resolution_DoesNotChangeTheBlurWidth()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            foreach (string kind in new[] { "directional", "spot", "point" })
            {
                using var harness = new ShadowSceneHarness(context);
                int low = MeasurePenumbra(harness, kind, 10f, ShadowResolution.Low);
                int standard = MeasurePenumbra(harness, kind, 10f, ShadowResolution.Standard);
                int high = MeasurePenumbra(harness, kind, 10f, ShadowResolution.High);
                TestContext.Out.WriteLine($"{kind}: low={low}, standard={standard}, high={high}");
                Assert.Multiple(() =>
                {
                    Assert.That(
                        high,
                        Is.InRange(standard - 2, standard + 2),
                        $"{kind}: High must keep the Standard penumbra width."
                    );
                    Assert.That(
                        low,
                        Is.InRange(standard - 2, standard + 2),
                        $"{kind}: Low must keep the Standard penumbra width."
                    );
                });
            }
        });
    }

    [Test]
    public void ZeroSoftness_LargeShadowMap_HighResolutionHasStraighterDiagonalEdge()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            double lowDeviation = 0;
            foreach (ShadowResolution resolution in new[] { ShadowResolution.Low, ShadowResolution.High })
            {
                using var harness = new ShadowSceneHarness(
                    context,
                    width: 256,
                    height: 160,
                    frameWidth: 180f,
                    frameCenterX: -20f,
                    casterRotation: new Vector3(0f, 35f, 0f)
                );
                Light3D light = CreateLight("directional", 0f, shadowMapSize: 8000f);
                byte[] shadowed = harness.Render(light, castShadows: true, resolution);
                byte[] lit = harness.Render(CreateLight("directional", 0f, shadowMapSize: 8000f), castShadows: false);
                double deviation = MeasureEdgeDeviation(shadowed, lit, 256, 160);
                TestContext.Out.WriteLine($"{resolution}: diagonal edge deviation={deviation:F3}");
                if (resolution == ShadowResolution.Low)
                {
                    lowDeviation = deviation;
                }
                else
                {
                    Assert.That(
                        deviation,
                        Is.LessThan(lowDeviation),
                        "High must trace the diagonal edge with smaller steps than Low."
                    );
                }
            }
        });
    }

    [Test]
    public void SoftFloorWithoutCaster_HasNoSelfShadowing()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            foreach (
                (string kind, Vector3? direction) in new (string, Vector3?)[]
                {
                    ("directional", new Vector3(0f, 1f, 0f)),
                    ("directional-slanted", Vector3.Normalize(new Vector3(0.6f, 1f, 0.3f))),
                    ("spot", null),
                    ("point", null),
                }
            )
            {
                using var harness = new ShadowSceneHarness(context, includeCaster: false);
                Light3D shadowModel = CreateLight(kind, 20f);
                if (shadowModel is DirectionalLight3D directional)
                    directional.Direction.Value = direction ?? directional.Direction.Value;
                byte[] shadowed = harness.Render(shadowModel, castShadows: true);

                Light3D litModel = CreateLight(kind, 20f);
                if (litModel is DirectionalLight3D litDirectional)
                    litDirectional.Direction.Value = direction ?? litDirectional.Direction.Value;
                byte[] lit = harness.Render(litModel, castShadows: false);

                float maxDiff = MaxLinearDifference(shadowed, lit);
                TestContext.Out.WriteLine($"{kind}: max linear diff={maxDiff:F4}");
                Assert.That(maxDiff, Is.LessThan(0.02f), $"{kind}: a lit floor without a caster must not self-shadow.");
            }
        });
    }

    [Test]
    public void SwitchingResolution_OnTheSameRenderer_ReturnsToTheSamePicture()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var harness = new ShadowSceneHarness(context);
            byte[] standardFirst = harness.Render(
                CreateLight("directional", 10f),
                castShadows: true,
                ShadowResolution.Standard
            );
            _ = harness.Render(CreateLight("directional", 10f), castShadows: true, ShadowResolution.High);
            _ = harness.Render(CreateLight("directional", 10f), castShadows: true, ShadowResolution.Low);
            byte[] standardLast = harness.Render(
                CreateLight("directional", 10f),
                castShadows: true,
                ShadowResolution.Standard
            );
            long differingPixels = CountDifferingPixels(standardFirst, standardLast);
            Assert.That(
                differingPixels,
                Is.Zero,
                "Returning to Standard must render byte-identically to the first Standard frame."
            );
        });
    }

    [Test]
    public void HighResolution_ResizesOnlyTheMapsOfCastingLights()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var composition = new CompositionContext(MediaTime.Zero);
            var directionalModel = new DirectionalLight3D();
            directionalModel.CastsShadow.Value = true;
            using var directionalResource = (Light3D.Resource)directionalModel.ToResource(composition);
            var pointModel = new PointLight3D();
            pointModel.CastsShadow.Value = true;
            using var pointResource = (Light3D.Resource)pointModel.ToResource(composition);

            using (var renderer = new Renderer3D(context))
            {
                renderer.Initialize(64, 64);
                Assert.That((renderer.ShadowMap2DSize, renderer.ShadowCubeFaceSize), Is.EqualTo((2048, 1024)));
                renderer.EnsureShadowResolution(ShadowResolution.High, [directionalResource]);
                Assert.Multiple(() =>
                {
                    Assert.That(renderer.ShadowMap2DSize, Is.EqualTo(4096));
                    Assert.That(renderer.ShadowCubeFaceSize, Is.EqualTo(1024));
                });
            }

            using (var renderer = new Renderer3D(context))
            {
                renderer.Initialize(64, 64);
                renderer.EnsureShadowResolution(ShadowResolution.High, [pointResource]);
                Assert.Multiple(() =>
                {
                    Assert.That(renderer.ShadowMap2DSize, Is.EqualTo(2048));
                    Assert.That(renderer.ShadowCubeFaceSize, Is.EqualTo(2048));
                });

                renderer.EnsureShadowResolution(ShadowResolution.Standard, []);
                Assert.That(
                    renderer.ShadowCubeFaceSize,
                    Is.EqualTo(1024),
                    "Maps that no light needs any more must not keep their large size."
                );
            }
        });
    }

    [Test]
    public void ALightAddedLater_GetsTheResolutionOfTheScene()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var scene = new Scene3D
            {
                RenderWidth = { Value = 64 },
                RenderHeight = { Value = 64 },
                ShadowResolution = { Value = ShadowResolution.High },
            };
            scene.Lights.Add(new DirectionalLight3D { CastsShadow = { Value = true } });
            using Scene3D.Resource resource = scene.ToResource(CompositionContext.Default);
            using var node = new Scene3DRenderNode(resource);
            Render();
            Assert.That(
                (resource.Renderer!.ShadowMap2DSize, resource.Renderer.ShadowCubeFaceSize),
                Is.EqualTo((4096, 1024))
            );

            scene.Lights.Add(new PointLight3D { CastsShadow = { Value = true } });
            Render();
            Assert.That(
                (resource.Renderer.ShadowMap2DSize, resource.Renderer.ShadowCubeFaceSize),
                Is.EqualTo((4096, 2048))
            );

            void Render()
            {
                bool changed = false;
                resource.Reconcile(scene, CompositionContext.Default, ref changed);
                node.Update(resource);
                using var renderer = new RenderNodeRenderer(
                    node,
                    new RenderNodeRenderRequest
                    {
                        Intent = RenderIntent.Preview,
                        TargetDomain = new Rect(0, 0, 64, 64),
                        OutputScale = 1,
                        MaxWorkingScale = 1,
                        CacheOptions = RenderCacheOptions.Disabled,
                    }
                );
                using RenderNodeRasterization raster = renderer.Rasterize();
            }
        });
    }

    private static int MeasurePenumbra(
        ShadowSceneHarness harness,
        string kind,
        float softness,
        ShadowResolution resolution = ShadowResolution.Standard
    )
    {
        byte[] shadowed = harness.Render(CreateLight(kind, softness), castShadows: true, resolution);
        byte[] lit = harness.Render(CreateLight(kind, softness), castShadows: false, resolution);
        return CountPenumbra(shadowed, lit);
    }

    private static Light3D CreateLight(string kind, float softness, float shadowMapSize = ShadowMapSize)
    {
        Light3D light;
        switch (kind)
        {
            case "directional":
            case "directional-slanted":
                var directional = new DirectionalLight3D();
                directional.Direction.Value = Vector3.Normalize(new Vector3(0.8f, 1f, 0f));
                directional.Intensity.Value = 2f;
                directional.ShadowDistance.Value = 2000f;
                directional.ShadowMapSize.Value = shadowMapSize;
                directional.ShadowBias.Value = 0.0005f;
                directional.ShadowNormalBias.Value = 2f;
                directional.ShadowStrength.Value = 1f;
                light = directional;
                break;
            case "spot":
                var spot = new SpotLight3D();
                spot.Position.Value = new Vector3(-440f, -450f, 0f);
                spot.Direction.Value = new Vector3(0f, 1f, 0f);
                spot.Intensity.Value = 5f;
                spot.Range.Value = 2000f;
                spot.InnerConeAngle.Value = 40f;
                spot.OuterConeAngle.Value = 55f;
                spot.ShadowBias.Value = 0.0005f;
                spot.ShadowNormalBias.Value = 2f;
                spot.ShadowStrength.Value = 1f;
                light = spot;
                break;
            case "point":
                var point = new PointLight3D();
                point.Position.Value = new Vector3(-440f, -450f, 0f);
                point.Intensity.Value = 4f;
                point.Range.Value = 2000f;
                point.ShadowBias.Value = 0.0005f;
                point.ShadowNormalBias.Value = 2f;
                point.ShadowStrength.Value = 1f;
                light = point;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        light.ShadowSoftness.Value = softness;
        light.CastsShadow.Value = true;
        return light;
    }

    private static int CountPenumbra(byte[] shadowed, byte[] lit)
    {
        var shadowedValues = MemoryMarshal.Cast<byte, Half>(shadowed);
        var litValues = MemoryMarshal.Cast<byte, Half>(lit);
        int row = Height / 2;
        int count = 0;
        for (int x = 0; x < Width; x++)
        {
            int index = (row * Width + x) * 4;
            float litLuma = (float)litValues[index] + (float)litValues[index + 1] + (float)litValues[index + 2];
            if (litLuma <= 1e-4f)
                continue;

            float shadowLuma =
                (float)shadowedValues[index] + (float)shadowedValues[index + 1] + (float)shadowedValues[index + 2];
            float ratio = shadowLuma / litLuma;
            if (ratio > 0.1f && ratio < 0.9f)
                count++;
        }

        return count;
    }

    private static double MeasureEdgeDeviation(byte[] shadowed, byte[] lit, int width, int height)
    {
        var shadowedValues = MemoryMarshal.Cast<byte, Half>(shadowed);
        var litValues = MemoryMarshal.Cast<byte, Half>(lit);
        var points = new List<(double Row, double X)>();
        // A middle band of one straight edge, clear of the shadow's corners.
        int firstRow = height / 10;
        int lastRow = height * 7 / 10;
        for (int y = firstRow; y < lastRow; y++)
        {
            double edge = double.NaN;
            double previousDarkness = 0;
            for (int x = 0; x < width; x++)
            {
                int index = (y * width + x) * 4;
                float litLuma = (float)litValues[index] + (float)litValues[index + 1] + (float)litValues[index + 2];
                if (litLuma <= 1e-4f)
                    continue;

                float shadowLuma =
                    (float)shadowedValues[index] + (float)shadowedValues[index + 1] + (float)shadowedValues[index + 2];
                double darkness = 1.0 - shadowLuma / litLuma;
                if (darkness > 0.5)
                {
                    if (x == 0)
                        break;
                    double t = (0.5 - previousDarkness) / Math.Max(darkness - previousDarkness, 1e-6);
                    edge = x - 1 + Math.Clamp(t, 0.0, 1.0);
                    break;
                }
                previousDarkness = darkness;
            }

            if (!double.IsNaN(edge))
                points.Add((y, edge));
        }

        Assert.That(points, Has.Count.GreaterThanOrEqualTo(8), "The picture shows no shadow edge to measure.");

        // Fit x = a * y + b.
        double meanY = 0,
            meanX = 0;
        foreach ((double y, double x) in points)
        {
            meanY += y;
            meanX += x;
        }
        meanY /= points.Count;
        meanX /= points.Count;
        double covariance = 0,
            varianceY = 0;
        foreach ((double y, double x) in points)
        {
            covariance += (y - meanY) * (x - meanX);
            varianceY += (y - meanY) * (y - meanY);
        }
        double slope = covariance / varianceY;
        double intercept = meanX - slope * meanY;
        double sumSquares = 0;
        foreach ((double y, double x) in points)
        {
            double residual = x - (slope * y + intercept);
            sumSquares += residual * residual;
        }
        return Math.Sqrt(sumSquares / points.Count);
    }

    private static float MaxLinearDifference(byte[] shadowed, byte[] lit)
    {
        var s = MemoryMarshal.Cast<byte, Half>(shadowed);
        var l = MemoryMarshal.Cast<byte, Half>(lit);
        float max = 0;
        for (int i = 0; i < s.Length; i++)
        {
            float diff = MathF.Abs((float)s[i] - (float)l[i]);
            if (diff > max)
                max = diff;
        }
        return max;
    }

    private static long CountDifferingPixels(byte[] first, byte[] second)
    {
        if (first.Length != second.Length)
            return -1;
        long differing = 0;
        for (int i = 0; i < first.Length; i += 8)
        {
            if (!first.AsSpan(i, 8).SequenceEqual(second.AsSpan(i, 8)))
                differing++;
        }
        return differing;
    }

    private sealed class ShadowSceneHarness : IDisposable
    {
        private readonly Renderer3D _renderer;
        private readonly CompositionContext _composition = new(MediaTime.Zero);
        private readonly Camera3D.Resource _camera;
        private readonly List<Object3D.Resource> _objects = [];
        private readonly int _width;
        private readonly int _height;

        public ShadowSceneHarness(
            IGraphicsContext context,
            int width = Width,
            int height = Height,
            float frameWidth = FrameWidth,
            float frameCenterX = FrameCenterX,
            bool includeCaster = true,
            Vector3? casterRotation = null
        )
        {
            _width = width;
            _height = height;
            _renderer = new Renderer3D(context);
            _renderer.Initialize(width, height);

            var camera = new OrthographicCamera();
            camera.Position.Value = new Vector3(frameCenterX, -1000f, 0f);
            camera.Target.Value = new Vector3(frameCenterX, 0f, 0f);
            camera.Up.Value = new Vector3(0f, 0f, -1f);
            camera.Width.Value = frameWidth;
            camera.NearPlane.Value = 1f;
            camera.FarPlane.Value = 3000f;
            _camera = (Camera3D.Resource)camera.ToResource(_composition);

            var floor = new Cube3D();
            floor.Width.Value = 2000f;
            floor.Height.Value = 20f;
            floor.Depth.Value = 2000f;
            floor.Position.Value = new Vector3(0f, 10f, 0f);
            floor.CastShadows.Value = true;
            floor.ReceiveShadows.Value = true;
            floor.Material.Value = new PBRMaterial
            {
                Albedo = { Value = new Color(255, 255, 255, 255) },
                Roughness = { Value = 0.9f },
                Metallic = { Value = 0f },
            };
            _objects.Add((Cube3D.Resource)floor.ToResource(_composition));

            if (includeCaster)
            {
                var caster = new Cube3D();
                caster.Width.Value = 120f;
                caster.Height.Value = 200f;
                caster.Depth.Value = 200f;
                caster.Position.Value = new Vector3(-300f, -100f, 0f);
                if (casterRotation is { } rotation)
                    caster.Rotation.Value = rotation;
                caster.CastShadows.Value = true;
                caster.ReceiveShadows.Value = true;
                caster.Material.Value = new PBRMaterial
                {
                    Albedo = { Value = new Color(255, 255, 255, 255) },
                    Roughness = { Value = 0.9f },
                    Metallic = { Value = 0f },
                };
                _objects.Add((Cube3D.Resource)caster.ToResource(_composition));
            }
        }

        public byte[] Render(Light3D light, bool castShadows, ShadowResolution resolution = ShadowResolution.Standard)
        {
            light.CastsShadow.Value = castShadows;
            using var lightResource = (Light3D.Resource)light.ToResource(_composition);
            _renderer.EnsureShadowResolution(resolution, [lightResource]);
            _renderer.Render(_composition, _camera, _objects, [lightResource], Colors.Black, Colors.White, 0f);
            return _renderer.DownloadPixels();
        }

        public void Dispose()
        {
            foreach (Object3D.Resource obj in _objects)
                obj.Dispose();
            _camera.Dispose();
            _renderer.Dispose();
        }
    }
}
