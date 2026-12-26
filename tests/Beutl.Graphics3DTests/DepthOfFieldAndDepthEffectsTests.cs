using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class DepthOfFieldAndDepthEffectsTests
{
    private const int Size = 128;

    [Test]
    public void DepthExportPass_ExportsLinearTopDownDepthForPerspectiveAndOrthographic()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            IGraphicsContext? ctx = GraphicsContextFactory.GetOrCreateShared();
            Assert.That(ctx, Is.Not.Null);

            // Perspective test: cube center at z = 0 (depth 10), face at z = -1 (depth 9).
            var perspCam = new PerspectiveCamera
            {
                Position = { Value = new Vector3(0, 0, -10) },
                Target = { Value = Vector3.Zero },
                Up = { Value = -Vector3.UnitY },
                NearPlane = { Value = 1f },
                FarPlane = { Value = 100f },
                FieldOfView = { Value = 60f },
            };
            var cube = new Cube3D
            {
                Width = { Value = 3 },
                Height = { Value = 3 },
                Depth = { Value = 2 },
                Position = { Value = new Vector3(0, -2.5f, 0) }, // upper half (y < 0 in Beutl +Y-down space)
                Material =
                {
                    Value = new UnlitMaterial
                    {
                        Color = { Value = Colors.Red },
                        AlphaMode = { Value = AlphaMode.Opaque },
                    },
                },
            };

            using var camRes = (PerspectiveCamera.Resource)perspCam.ToResource(CompositionContext.Default);
            using var cubeRes = (Cube3D.Resource)cube.ToResource(CompositionContext.Default);
            using var renderer = new Renderer3D(ctx!, sampleCount: 4);
            renderer.Initialize(Size, Size, 4);
            renderer.Render(
                CompositionContext.Default,
                camRes,
                [cubeRes],
                [],
                Colors.Transparent,
                Colors.White,
                1f,
                gizmoTarget: null,
                gizmoMode: GizmoMode.None,
                skybox: null,
                exportDepth: true
            );

            ITexture2D? depthTex = renderer.ExportedDepthTexture;
            Assert.That(depthTex, Is.Not.Null);
            Assert.That(depthTex!.Format, Is.EqualTo(TextureFormat.R32Float));

            float[] depths = MemoryMarshal.Cast<byte, float>(depthTex.DownloadPixels()).ToArray();
            // Top half (y < Size / 2) contains cube front face at linear depth ~9.0; bottom half is background (0.0).
            float topDepth = depths[(Size / 4) * Size + (Size / 2)];
            float bottomDepth = depths[(Size * 3 / 4) * Size + (Size / 2)];
            Assert.That(
                topDepth,
                Is.EqualTo(9f).Within(0.15f),
                "Front face of 2-unit cube at distance 10 should have linear depth 9."
            );
            Assert.That(bottomDepth, Is.EqualTo(0f), "Background pixels should encode 0.0.");

            // Orthographic test:
            var orthoCam = new OrthographicCamera
            {
                Position = { Value = new Vector3(0, 0, -10) },
                Target = { Value = Vector3.Zero },
                Up = { Value = -Vector3.UnitY },
                NearPlane = { Value = 1f },
                FarPlane = { Value = 100f },
                Width = { Value = 10f },
            };
            using var orthoRes = (OrthographicCamera.Resource)orthoCam.ToResource(CompositionContext.Default);
            renderer.Render(
                CompositionContext.Default,
                orthoRes,
                [cubeRes],
                [],
                Colors.Transparent,
                Colors.White,
                1f,
                gizmoTarget: null,
                gizmoMode: GizmoMode.None,
                skybox: null,
                exportDepth: true
            );

            float[] orthoDepths = MemoryMarshal
                .Cast<byte, float>(renderer.ExportedDepthTexture!.DownloadPixels())
                .ToArray();
            float orthoTop = orthoDepths[(Size / 3) * Size + (Size / 2)];
            float orthoBottom = orthoDepths[(Size * 3 / 4) * Size + (Size / 2)];
            Assert.That(orthoTop, Is.EqualTo(9f).Within(0.15f));
            Assert.That(orthoBottom, Is.EqualTo(0f));
        });
    }

    [Test]
    public void PerspectiveCamera_DepthOfField_KeepsFocusPlaneSharpAndBlursFarAndNearObjects()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            // Three objects:
            // - In-focus green cube at z=0 (depth ~9.5), centered at x=-2 (screen x ~32)
            // - Far blue cube at z=+20 (depth ~29.5), centered at x=+6 (screen x ~96)
            // - Near red foreground cube at z=-5.5 (depth ~4.25), centered at x=-1.4, y=-0.9 (upper-left, overlapping top of green cube)
            Scene3D sceneOff = CreateFocusComparisonScene(dofEnabled: false, includeNearForeground: true);
            Scene3D sceneOn = CreateFocusComparisonScene(dofEnabled: true, includeNearForeground: true);

            float[] sharpPixels = RenderRgbaFloat(sceneOff);
            float[] dofPixels = RenderRgbaFloat(sceneOn);

            // Lower half of in-focus green strip (away from the upper-left foreground cube) stays sharp.
            int focusRow = Size * 5 / 8;
            float focusDiff = MaxChannelDiff(sharpPixels, dofPixels, x: Size / 4, y: focusRow);
            Assert.That(focusDiff, Is.LessThan(0.05f), "In-focus object interior should remain sharp.");

            // Far blue strip silhouette spreads smoothly into neighboring background pixels.
            int midRow = Size / 2;
            float farSpillWithoutDof = MeasureHorizontalSpread(
                sharpPixels,
                xStart: Size / 2 + 2,
                xEnd: Size - 2,
                y: midRow,
                channel: 2
            );
            float farSpillWithDof = MeasureHorizontalSpread(
                dofPixels,
                xStart: Size / 2 + 2,
                xEnd: Size - 2,
                y: midRow,
                channel: 2
            );
            Assert.That(
                farSpillWithDof,
                Is.GreaterThan(farSpillWithoutDof + 0.05f),
                "Far out-of-focus object should have a wider blurred transition than when DoF is off."
            );

            // Near foreground red cube (closer than FocusDistance) blurs across its silhouette AND bleeds over the sharp green cube behind it.
            int nearRow = Size / 4;
            float nearSpillWithoutDof = MeasureHorizontalSpread(
                sharpPixels,
                xStart: 2,
                xEnd: Size / 2 + 12,
                y: nearRow,
                channel: 0
            );
            float nearSpillWithDof = MeasureHorizontalSpread(
                dofPixels,
                xStart: 2,
                xEnd: Size / 2 + 12,
                y: nearRow,
                channel: 0
            );
            Assert.That(
                nearSpillWithDof,
                Is.GreaterThan(nearSpillWithoutDof + 0.05f),
                "Near foreground out-of-focus object should blur across its edges."
            );

            // Check foreground red halo bleeding onto sharp green pixels immediately outside the sharp red boundary.
            float maxRedBleedOntoGreen = 0f;
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size / 2; x++)
                {
                    int idx = (y * Size + x) * 4;
                    bool wasSharpGreen = sharpPixels[idx + 1] > 0.8f && sharpPixels[idx] < 0.05f;
                    if (wasSharpGreen)
                        maxRedBleedOntoGreen = MathF.Max(maxRedBleedOntoGreen, dofPixels[idx]);
                }
            }
            Assert.That(
                maxRedBleedOntoGreen,
                Is.GreaterThan(0.05f),
                "Foreground out-of-focus blur should bleed smoothly over the sharper object behind it."
            );
        });
    }

    [Test]
    public void PerspectiveCamera_DepthOfField_KeepsPreviewGizmoCrisp()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var scene = CreateFocusComparisonScene(dofEnabled: true);
            var camera = (PerspectiveCamera)scene.Camera.Value!;
            camera.FocusMode.Value = CameraFocusMode.Distance;
            camera.FocusDistance.Value = 50f; // heavily defocus everything at z=0
            camera.BlurRadius.Value = 16f;

            var targetObj = scene.Objects[0];
            scene.GizmoTarget.Value = targetObj.Id.Value;
            scene.GizmoMode.Value = GizmoMode.Translate;

            float[] withGizmo = RenderRgbaFloat(scene, intent: RenderIntent.Preview);

            scene.GizmoMode.Value = GizmoMode.None;
            float[] withoutGizmo = RenderRgbaFloat(scene, intent: RenderIntent.Preview);

            // Gizmo pixels should differ strongly and include crisp pure axis colors.
            float maxDiff = 0f;
            for (int i = 0; i < withGizmo.Length; i += 4)
            {
                float d = MathF.Max(
                    MathF.Abs(withGizmo[i] - withoutGizmo[i]),
                    MathF.Max(
                        MathF.Abs(withGizmo[i + 1] - withoutGizmo[i + 1]),
                        MathF.Abs(withGizmo[i + 2] - withoutGizmo[i + 2])
                    )
                );
                if (d > maxDiff)
                    maxDiff = d;
            }

            Assert.That(
                maxDiff,
                Is.GreaterThan(0.5f),
                "Gizmo overlay should remain crisp and visible even under strong camera DoF."
            );
        });
    }

    [Test]
    public void DrawableObject3D_WritesExportedDepth_SoFocusedCardStaysSharpUnderDof()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var scene = new Scene3D
            {
                RenderWidth = { Value = Size },
                RenderHeight = { Value = Size },
                BackgroundColor = { Value = Colors.Black },
                Camera =
                {
                    Value = new PerspectiveCamera
                    {
                        DepthOfField = { Value = true },
                        FocusMode = { Value = CameraFocusMode.Target },
                        BlurRadius = { Value = 12f },
                    },
                },
            };

            var card = new DrawableObject3D();
            card.Children.Add(
                new RectShape
                {
                    Width = { Value = 32 },
                    Height = { Value = 32 },
                    Fill = { Value = new SolidColorBrush(Colors.White) },
                }
            );
            scene.Objects.Add(card);

            float[] dofPixels = RenderRgbaFloat(scene);
            // Center of the focused 2D card at z = 0 should remain full bright white (not blurred as infinity!).
            int center = ((Size / 2) * Size + (Size / 2)) * 4;
            Assert.That(
                dofPixels[center],
                Is.GreaterThan(0.95f),
                "Focused DrawableObject3D card should stay sharp at z=0."
            );

            // Edge just outside the 32x32 card (x = Size/2 + 20) should remain dark black (no infinite-distance blur spill!).
            int outside = ((Size / 2) * Size + (Size / 2 + 20)) * 4;
            Assert.That(
                dofPixels[outside],
                Is.LessThan(0.05f),
                "Focused DrawableObject3D card should not bleed outside its edges."
            );
        });
    }

    [Test]
    public void BokehFilter_SceneDepthMode_BlursOutOfFocusObjectOnly()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            Scene3D baseline = CreateFocusComparisonScene(dofEnabled: false);
            Scene3D withBokeh = CreateFocusComparisonScene(dofEnabled: false);
            ((FilterEffectGroup)withBokeh.FilterEffect.Value!).Children.Add(
                new Bokeh
                {
                    Radius = { Value = 12f },
                    DepthMode = { Value = BokehDepthMode.SceneDepth },
                    FocusMode = { Value = BokehFocusMode.Camera },
                }
            );

            float[] sharp = RenderRgbaFloat(baseline);
            float[] bokeh = RenderRgbaFloat(withBokeh);

            int row = Size / 2;
            float focusDiff = MaxChannelDiff(sharp, bokeh, x: Size / 4, y: row);
            Assert.That(
                focusDiff,
                Is.LessThan(0.05f),
                "2D Bokeh in SceneDepth mode should keep the in-focus object sharp."
            );

            float farSpreadBefore = MeasureHorizontalSpread(
                sharp,
                xStart: Size / 2 + 2,
                xEnd: Size - 2,
                y: row,
                channel: 2
            );
            float farSpreadAfter = MeasureHorizontalSpread(
                bokeh,
                xStart: Size / 2 + 2,
                xEnd: Size - 2,
                y: row,
                channel: 2
            );
            Assert.That(
                farSpreadAfter,
                Is.GreaterThan(farSpreadBefore + 0.05f),
                "2D Bokeh in SceneDepth mode should blur the distant object."
            );
        });
    }

    [Test]
    public void BloomFilter_UseDepth_WeightsGlowByDistanceAndPreservesDepthForDownstreamBokeh()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            // Left bright white cube at depth ~9; right bright white cube at depth ~29.
            Scene3D nearBloomScene = CreateTwoBrightCubesScene();
            ((FilterEffectGroup)nearBloomScene.FilterEffect.Value!).Children.Add(
                new Bloom
                {
                    Radius = { Value = 10f },
                    Threshold = { Value = 0.2f },
                    Intensity = { Value = 2.0f },
                    UseDepth = { Value = true },
                    DepthNear = { Value = 0f },
                    DepthFar = { Value = 15f },
                    DepthFalloff = { Value = 2f },
                    InvertDepth = { Value = false },
                }
            );

            Scene3D farBloomScene = CreateTwoBrightCubesScene();
            ((FilterEffectGroup)farBloomScene.FilterEffect.Value!).Children.Add(
                new Bloom
                {
                    Radius = { Value = 10f },
                    Threshold = { Value = 0.2f },
                    Intensity = { Value = 2.0f },
                    UseDepth = { Value = true },
                    DepthNear = { Value = 0f },
                    DepthFar = { Value = 15f },
                    DepthFalloff = { Value = 2f },
                    InvertDepth = { Value = true },
                }
            );

            float[] nearPx = RenderRgbaFloat(nearBloomScene);
            float[] farPx = RenderRgbaFloat(farBloomScene);

            float leftGlowNear = SumRegionLuminance(nearPx, 0, Size / 2, 0, Size);
            float rightGlowNear = SumRegionLuminance(nearPx, Size / 2, Size, 0, Size);
            float leftGlowFar = SumRegionLuminance(farPx, 0, Size / 2, 0, Size);
            float rightGlowFar = SumRegionLuminance(farPx, Size / 2, Size, 0, Size);

            Assert.That(
                leftGlowNear,
                Is.GreaterThan(leftGlowFar + 5f),
                "Near-range Bloom should glow the near cube significantly more."
            );
            Assert.That(
                rightGlowFar,
                Is.GreaterThan(rightGlowNear + 5f),
                "Inverted-depth Bloom should glow the far cube significantly more."
            );

            // Verify Scene3D -> Bloom -> DepthMask preserves depth through Bloom.
            Scene3D chained = CreateTwoBrightCubesScene();
            var group = (FilterEffectGroup)chained.FilterEffect.Value!;
            group.Children.Add(
                new Bloom
                {
                    Radius = { Value = 6f },
                    Intensity = { Value = 0.5f },
                    UseDepth = { Value = false },
                }
            );
            group.Children.Add(new DepthMask { NearDistance = { Value = 0f }, FarDistance = { Value = 15f } });

            float[] chainedPx = RenderRgbaFloat(chained);
            float chainedLeft = SumRegionLuminance(chainedPx, 0, Size / 2, 0, Size);
            float chainedRight = SumRegionLuminance(chainedPx, Size / 2, Size, 0, Size);
            Assert.That(chainedLeft, Is.GreaterThan(10f));
            Assert.That(chainedRight, Is.LessThan(1f), "Depth should propagate through Bloom to downstream DepthMask.");
        });
    }

    [Test]
    public void DepthMask_MasksRangeAndOutputsNormalizedDepthMap()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            Scene3D masked = CreateTwoBrightCubesScene();
            ((FilterEffectGroup)masked.FilterEffect.Value!).Children.Add(
                new DepthMask
                {
                    NearDistance = { Value = 0f },
                    FarDistance = { Value = 15f },
                    OutputMode = { Value = DepthMaskOutputMode.Mask },
                }
            );
            float[] maskPx = RenderRgbaFloat(masked);
            Assert.That(
                SumRegionLuminance(maskPx, 0, Size / 2, 0, Size),
                Is.GreaterThan(10f),
                "Near cube should survive DepthMask."
            );
            Assert.That(
                SumRegionLuminance(maskPx, Size / 2, Size, 0, Size),
                Is.LessThan(0.1f),
                "Far cube should be masked out."
            );

            Scene3D depthMap = CreateTwoBrightCubesScene();
            ((FilterEffectGroup)depthMap.FilterEffect.Value!).Children.Add(
                new DepthMask
                {
                    NearDistance = { Value = 5f },
                    FarDistance = { Value = 35f },
                    OutputMode = { Value = DepthMaskOutputMode.DepthMap },
                }
            );
            float[] mapPx = RenderRgbaFloat(depthMap);
            float nearVal = MaxRegionLuminance(mapPx, 0, Size / 2, 0, Size);
            float farVal = MaxRegionLuminance(mapPx, Size / 2, Size, 0, Size);
            Assert.That(
                nearVal,
                Is.GreaterThan(farVal + 0.3f),
                "DepthMap should render nearer geometry brighter than farther geometry."
            );
        });
    }

    [Test]
    public void DisplacementMapEffect_SceneDepthSource_ShowsDepthMapAndDisplacesByDepth()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            Scene3D showMapScene = CreateTwoBrightCubesScene();
            ((FilterEffectGroup)showMapScene.FilterEffect.Value!).Children.Add(
                new DisplacementMapEffect
                {
                    MapSource = { Value = DisplacementMapSource.SceneDepth },
                    DepthNear = { Value = 5f },
                    DepthFar = { Value = 35f },
                    ShowDisplacementMap = { Value = true },
                }
            );
            float[] mapPx = RenderRgbaFloat(showMapScene);
            Assert.That(
                MaxRegionLuminance(mapPx, 0, Size / 2, 0, Size),
                Is.GreaterThan(MaxRegionLuminance(mapPx, Size / 2, Size, 0, Size) + 0.3f)
            );

            Scene3D baseline = CreateTwoBrightCubesScene();
            Scene3D displaced = CreateTwoBrightCubesScene();
            ((FilterEffectGroup)displaced.FilterEffect.Value!).Children.Add(
                new DisplacementMapEffect
                {
                    MapSource = { Value = DisplacementMapSource.SceneDepth },
                    DepthNear = { Value = 5f },
                    DepthFar = { Value = 35f },
                    Transform =
                    {
                        Value = new DisplacementMapTranslateTransform { X = { Value = 0f }, Y = { Value = 16f } },
                    },
                }
            );

            float[] basePx = RenderRgbaFloat(baseline);
            float[] dispPx = RenderRgbaFloat(displaced);
            float diffLeft = MeanAbsDiff(basePx, dispPx, 0, Size / 2, 0, Size);
            Assert.That(
                diffLeft,
                Is.GreaterThan(0.01f),
                "Depth-driven displacement should shift pixels based on scene depth."
            );
        });
    }

    [Test]
    public void GlslScriptEffect_CanSampleOptionalDepthTextureFromScene3D()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            Scene3D scene = CreateTwoBrightCubesScene();
            ((FilterEffectGroup)scene.FilterEffect.Value!).Children.Add(
                new GLSLScriptEffect
                {
                    FragmentShader =
                    {
                        Value = """
                        #version 450
                        layout(location = 0) in vec2 fragCoord;
                        layout(location = 0) out vec4 outColor;
                        layout(set = 0, binding = 0) uniform sampler2D srcTexture;
                        layout(set = 0, binding = 1) uniform sampler2D depthTexture;
                        layout(push_constant) uniform PushConstants {
                            float progress;
                            float duration;
                            float time;
                            float width;
                            float height;
                            float scale;
                        } pc;
                        void main() {
                            float d = texture(depthTexture, fragCoord).r;
                            float nearMask = (d > 0.0 && d < 15.0) ? 1.0 : 0.0;
                            outColor = texture(srcTexture, fragCoord) * nearMask;
                        }
                        """,
                    },
                }
            );

            float[] px = RenderRgbaFloat(scene);
            Assert.That(SumRegionLuminance(px, 0, Size / 2, 0, Size), Is.GreaterThan(10f));
            Assert.That(SumRegionLuminance(px, Size / 2, Size, 0, Size), Is.LessThan(0.1f));
        });
    }

    [Test]
    public void GlslScriptEffect_AlignsDepthAfterBloomExpandsSourceFrame()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            Scene3D scene = CreateTwoBrightCubesScene();
            var group = (FilterEffectGroup)scene.FilterEffect.Value!;
            // Bloom expands the source frame symmetrically around the scene while preserving depth.
            group.Children.Add(
                new Bloom
                {
                    Radius = { Value = 16f },
                    Threshold = { Value = 0.2f },
                    Intensity = { Value = 1.0f },
                    UseDepth = { Value = false },
                }
            );
            group.Children.Add(
                new GLSLScriptEffect
                {
                    FragmentShader =
                    {
                        Value = """
                        #version 450
                        layout(location = 0) in vec2 fragCoord;
                        layout(location = 0) out vec4 outColor;
                        layout(set = 0, binding = 0) uniform sampler2D srcTexture;
                        layout(set = 0, binding = 1) uniform sampler2D depthTexture;
                        layout(push_constant) uniform PushConstants {
                            float progress;
                            float duration;
                            float time;
                            float width;
                            float height;
                            float scale;
                        } pc;
                        void main() {
                            float d = texture(depthTexture, fragCoord).r;
                            float nearMask = (d > 0.0 && d < 15.0) ? 1.0 : 0.0;
                            outColor = texture(srcTexture, fragCoord) * nearMask;
                        }
                        """,
                    },
                }
            );

            float[] px = RenderRgbaFloat(scene);
            // Near cube on left (~x=Size/4, y=Size/2) must stay aligned and bright; far cube on right must be masked out.
            int centerLeftIdx = ((Size / 2) * Size + (Size / 4)) * 4;
            Assert.That(
                px[centerLeftIdx],
                Is.GreaterThan(0.8f),
                "Aligned depth texture after Bloom expansion should keep the near cube center unshifted."
            );
            Assert.That(
                SumRegionLuminance(px, Size / 2 + 4, Size, 0, Size),
                Is.LessThan(0.1f),
                "Far cube should stay masked out when depth is aligned to the Bloom-expanded source frame."
            );
        });
    }

    [Test]
    public void LayerDepthComposite_UsesPaintOrderAndCoverageAcrossThreeScenes()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            // Scene 1 (bottom): near green wall covering entire viewport (depth ~9.5).
            Scene3D scene1 = CreateSingleCubeScene(
                new Vector3(0, 0, 0),
                width: 12f,
                height: 12f,
                Colors.Lime,
                Colors.Transparent
            );
            // Scene 2 (middle, painted ON TOP of Scene 1): far blue wall on right half (depth ~29.5), transparent elsewhere.
            Scene3D scene2 = CreateSingleCubeScene(
                new Vector3(6.5f, 0, 20f),
                width: 14f,
                height: 24f,
                Colors.Blue,
                Colors.Transparent
            );
            // Scene 3 (top, painted ON TOP of Scene 1 & 2): small near red cube on far-left (depth ~9.5), transparent elsewhere.
            Scene3D scene3 = CreateSingleCubeScene(
                new Vector3(-3.0f, 0, 0),
                width: 1.8f,
                height: 4.0f,
                Colors.Red,
                Colors.Transparent
            );

            using Scene3D.Resource res1 = scene1.ToResource(CompositionContext.Default);
            using Scene3D.Resource res2 = scene2.ToResource(CompositionContext.Default);
            using Scene3D.Resource res3 = scene3.ToResource(CompositionContext.Default);
            using var maskRes = (DepthMask.Resource)
                new DepthMask { NearDistance = { Value = 0f }, FarDistance = { Value = 15f } }.ToResource(
                    CompositionContext.Default
                );

            using var root = new ContainerRenderNode();
            using (var graphics = new GraphicsContext2D(root, new Size(Size, Size)))
            {
                using (graphics.PushFilterEffect(maskRes))
                using (graphics.PushLayer(new Rect(0, 0, Size, Size)))
                {
                    graphics.DrawDrawable(res1);
                    graphics.DrawDrawable(res2);
                    graphics.DrawDrawable(res3);
                }
            }

            using var renderer = new RenderNodeRenderer(
                root,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = new Rect(0, 0, Size, Size),
                    OutputScale = 1f,
                    MaxWorkingScale = 1f,
                    CacheOptions = RenderCacheOptions.Disabled,
                }
            );

            float[] px = RasterizeRgbaFloat(renderer);
            // Right half was covered in paint order by Scene 2's far cube (depth ~29.5 > 15),
            // so DepthMask [0..15] must mask it out instead of letting hidden Scene 1's depth ~9.5 win.
            Assert.That(
                SumRegionLuminance(px, Size * 3 / 4, Size - 4, Size / 4, Size * 3 / 4),
                Is.LessThan(0.5f),
                "Later Scene3D painted over an earlier scene should control merged depth in paint order."
            );
            // Left side (Scene 3's near red cube at depth ~9.5) must survive DepthMask [0..15].
            Assert.That(
                SumRegionLuminance(px, 4, Size / 3, Size / 4, Size * 3 / 4),
                Is.GreaterThan(10f),
                "Top near Scene3D should survive DepthMask after 3-scene layer depth compositing."
            );
        });
    }

    [Test]
    public void RenderCache_InvalidatesDepthlessCacheEntry_WhenDownstreamDepthEffectIsAdded()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            Scene3D scene = CreateTwoBrightCubesScene();
            using Scene3D.Resource resource = scene.ToResource(CompositionContext.Default);
            using var sceneNode = new Scene3DRenderNode(resource);
            var mask = new DepthMask { NearDistance = { Value = 0f }, FarDistance = { Value = 15f } };
            mask.IsEnabled.Value = false;
            using var maskRes = (DepthMask.Resource)mask.ToResource(CompositionContext.Default);
            using var filterNode = new FilterEffectRenderNode(maskRes);
            filterNode.AddChild(sceneNode);

            using var renderer = new RenderNodeRenderer(
                filterNode,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = new Rect(0, 0, Size, Size),
                    OutputScale = 1f,
                    MaxWorkingScale = 1f,
                    CacheOptions = RenderCacheOptions.Enabled,
                }
            );

            // Frame 1: DepthMask disabled -> Scene3D cached WITHOUT depth.
            using (var first = renderer.Rasterize())
            {
                Assert.That(first, Is.Not.Null);
            }

            // Frame 2: Enable DepthMask -> must NOT reuse depth-less cache entry; must export depth and mask far cube.
            mask.IsEnabled.Value = true;
            bool changed = false;
            maskRes.Reconcile(mask, CompositionContext.Default, ref changed);
            filterNode.Update(maskRes);

            float[] px = RasterizeRgbaFloat(renderer);
            Assert.That(SumRegionLuminance(px, 0, Size / 2, 0, Size), Is.GreaterThan(10f));
            Assert.That(SumRegionLuminance(px, Size / 2, Size, 0, Size), Is.LessThan(0.1f));
        });
    }

    [Test]
    public void TransformRenderNode_WarpsDepthWithNearestNeighbor_ForDownstreamDepthMask()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            // Wrap a translated Scene3D inside a parent container with DepthMask so TransformRenderNode sits
            // between Scene3DRenderNode and FilterEffectRenderNode(DepthMask).
            Scene3D scene = CreateTwoBrightCubesScene();
            scene.Transform.Value = new TranslateTransform(0, 12);

            var mask = new DepthMask { NearDistance = { Value = 0f }, FarDistance = { Value = 15f } };
            using Scene3D.Resource sceneRes = scene.ToResource(CompositionContext.Default);
            using var maskRes = (DepthMask.Resource)mask.ToResource(CompositionContext.Default);

            using var root = new ContainerRenderNode();
            using (var graphics = new GraphicsContext2D(root, new Size(Size, Size)))
            using (graphics.PushFilterEffect(maskRes))
            {
                graphics.DrawDrawable(sceneRes);
            }

            using var renderer = new RenderNodeRenderer(
                root,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = new Rect(0, 0, Size, Size),
                    OutputScale = 1f,
                    MaxWorkingScale = 1f,
                    CacheOptions = RenderCacheOptions.Disabled,
                }
            );

            float[] px = RasterizeRgbaFloat(renderer);
            Assert.That(
                SumRegionLuminance(px, 0, Size / 2, 0, Size),
                Is.GreaterThan(10f),
                "Translated near cube should survive downstream DepthMask."
            );
            Assert.That(
                SumRegionLuminance(px, Size / 2, Size, 0, Size),
                Is.LessThan(0.1f),
                "Translated far cube should still be masked out after 2D Transform."
            );
        });
    }

    private static Scene3D CreateFocusComparisonScene(bool dofEnabled, bool includeNearForeground = false)
    {
        var scene = new Scene3D
        {
            RenderWidth = { Value = Size },
            RenderHeight = { Value = Size },
            BackgroundColor = { Value = Colors.Black },
            AntiAliasing = { Value = AntiAliasingMode.Off },
            Camera =
            {
                Value = new PerspectiveCamera
                {
                    Position = { Value = new Vector3(0, 0, -10) },
                    Target = { Value = Vector3.Zero },
                    Up = { Value = -Vector3.UnitY },
                    NearPlane = { Value = 1f },
                    FarPlane = { Value = 200f },
                    FieldOfView = { Value = 45f },
                    DepthOfField = { Value = dofEnabled },
                    FocusMode = { Value = CameraFocusMode.Distance },
                    FocusDistance = { Value = 9.5f }, // right on the front face of left cube
                    BlurRadius = { Value = 12f },
                },
            },
        };

        // Left: in-focus green box (front face at z = -0.5, linear depth = 9.5)
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 2.0f },
                Height = { Value = 4.0f },
                Depth = { Value = 1.0f },
                Position = { Value = new Vector3(-2.0f, 0, 0) },
                Material =
                {
                    Value = new UnlitMaterial
                    {
                        Color = { Value = Colors.Lime },
                        AlphaMode = { Value = AlphaMode.Opaque },
                    },
                },
            }
        );

        // Right: far blue box (front face at z = +20, linear depth = 30.0)
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 6.0f },
                Height = { Value = 12.0f },
                Depth = { Value = 1.0f },
                Position = { Value = new Vector3(6.0f, 0, 20.5f) },
                Material =
                {
                    Value = new UnlitMaterial
                    {
                        Color = { Value = Colors.Blue },
                        AlphaMode = { Value = AlphaMode.Opaque },
                    },
                },
            }
        );

        if (includeNearForeground)
        {
            // Upper-left foreground red cube at z = -5.5 (front face depth = 4.25 < FocusDistance 9.5),
            // overlapping the upper portion of the sharp in-focus green box behind it.
            scene.Objects.Add(
                new Cube3D
                {
                    Width = { Value = 0.9f },
                    Height = { Value = 0.9f },
                    Depth = { Value = 0.5f },
                    Position = { Value = new Vector3(-0.9f, -0.75f, -5.5f) },
                    Material =
                    {
                        Value = new UnlitMaterial
                        {
                            Color = { Value = Colors.Red },
                            AlphaMode = { Value = AlphaMode.Opaque },
                        },
                    },
                }
            );
        }

        return scene;
    }

    private static Scene3D CreateSingleCubeScene(
        Vector3 position,
        float width,
        float height,
        Color cubeColor,
        Color backgroundColor
    )
    {
        var scene = new Scene3D
        {
            RenderWidth = { Value = Size },
            RenderHeight = { Value = Size },
            BackgroundColor = { Value = backgroundColor },
            AntiAliasing = { Value = AntiAliasingMode.Off },
            Camera =
            {
                Value = new PerspectiveCamera
                {
                    Position = { Value = new Vector3(0, 0, -10) },
                    Target = { Value = Vector3.Zero },
                    Up = { Value = -Vector3.UnitY },
                    NearPlane = { Value = 1f },
                    FarPlane = { Value = 200f },
                    FieldOfView = { Value = 45f },
                },
            },
        };

        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = width },
                Height = { Value = height },
                Depth = { Value = 1.0f },
                Position = { Value = position },
                Material =
                {
                    Value = new UnlitMaterial
                    {
                        Color = { Value = cubeColor },
                        AlphaMode = { Value = AlphaMode.Opaque },
                    },
                },
            }
        );

        return scene;
    }

    private static Scene3D CreateTwoBrightCubesScene()
    {
        var scene = new Scene3D
        {
            RenderWidth = { Value = Size },
            RenderHeight = { Value = Size },
            BackgroundColor = { Value = Colors.Black },
            AntiAliasing = { Value = AntiAliasingMode.Off },
            Camera =
            {
                Value = new PerspectiveCamera
                {
                    Position = { Value = new Vector3(0, 0, -10) },
                    Target = { Value = Vector3.Zero },
                    Up = { Value = -Vector3.UnitY },
                    NearPlane = { Value = 1f },
                    FarPlane = { Value = 200f },
                    FieldOfView = { Value = 45f },
                },
            },
        };

        // Left: near bright white cube (front face depth = 9.5)
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 1.6f },
                Height = { Value = 1.6f },
                Depth = { Value = 1.0f },
                Position = { Value = new Vector3(-2.0f, 0, 0) },
                Material =
                {
                    Value = new UnlitMaterial
                    {
                        Color = { Value = Colors.White },
                        AlphaMode = { Value = AlphaMode.Opaque },
                    },
                },
            }
        );

        // Right: far bright white cube (front face depth = 29.5)
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 4.8f },
                Height = { Value = 4.8f },
                Depth = { Value = 1.0f },
                Position = { Value = new Vector3(6.0f, 0, 20.0f) },
                Material =
                {
                    Value = new UnlitMaterial
                    {
                        Color = { Value = Colors.White },
                        AlphaMode = { Value = AlphaMode.Opaque },
                    },
                },
            }
        );

        return scene;
    }

    private static float[] RenderRgbaFloat(Scene3D scene, RenderIntent intent = RenderIntent.Preview)
    {
        using Scene3D.Resource resource = scene.ToResource(CompositionContext.Default);
        using var root = new ContainerRenderNode();
        using (var graphics = new GraphicsContext2D(root, new Size(Size, Size)))
        {
            graphics.DrawDrawable(resource);
        }

        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest
            {
                Intent = intent,
                TargetDomain = new Rect(0, 0, Size, Size),
                OutputScale = 1f,
                MaxWorkingScale = 1f,
                CacheOptions = RenderCacheOptions.Disabled,
            }
        );

        return RasterizeRgbaFloat(renderer);
    }

    private static float[] RasterizeRgbaFloat(RenderNodeRenderer renderer)
    {
        using var target = RenderTarget.Create(Size, Size);
        Assert.That(target, Is.Not.Null);
        using (var canvas = new ImmediateCanvas(target!, RenderIntent.Preview))
        {
            canvas.Clear();
            renderer.Render(canvas);
        }

        var result = new float[Size * Size * 4];
        var info = new SKImageInfo(
            Size,
            Size,
            SKColorType.RgbaF32,
            SKAlphaType.Premul,
            SKColorSpace.CreateSrgbLinear()
        );
        GCHandle handle = GCHandle.Alloc(result, GCHandleType.Pinned);
        try
        {
            using SKImage snapshot = target!.Value.Snapshot();
            Assert.That(
                snapshot.ReadPixels(info, handle.AddrOfPinnedObject(), Size * 4 * sizeof(float), 0, 0),
                Is.True
            );
        }
        finally
        {
            handle.Free();
        }
        return result;
    }

    private static float MaxChannelDiff(float[] a, float[] b, int x, int y)
    {
        int i = (y * Size + x) * 4;
        return MathF.Max(
            MathF.Abs(a[i] - b[i]),
            MathF.Max(MathF.Abs(a[i + 1] - b[i + 1]), MathF.Abs(a[i + 2] - b[i + 2]))
        );
    }

    private static float MeasureHorizontalSpread(float[] pixels, int xStart, int xEnd, int y, int channel)
    {
        // Count fractional-intensity edge pixels (between 0.05 and 0.90) indicating blur transition width.
        float spread = 0f;
        for (int x = xStart; x < xEnd; x++)
        {
            float v = pixels[(y * Size + x) * 4 + channel];
            if (v is > 0.02f and < 0.92f)
                spread += 1f - MathF.Abs(v * 2f - 1f);
        }
        return spread;
    }

    private static float SumRegionLuminance(float[] pixels, int x0, int x1, int y0, int y1)
    {
        float sum = 0f;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = (y * Size + x) * 4;
                sum += (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3f;
            }
        }
        return sum;
    }

    private static float MaxRegionLuminance(float[] pixels, int x0, int x1, int y0, int y1)
    {
        float max = 0f;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = (y * Size + x) * 4;
                float l = (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3f;
                if (l > max)
                    max = l;
            }
        }
        return max;
    }

    private static float MeanAbsDiff(float[] a, float[] b, int x0, int x1, int y0, int y1)
    {
        float sum = 0f;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = (y * Size + x) * 4;
                sum += MathF.Abs(a[i] - b[i]) + MathF.Abs(a[i + 1] - b[i + 1]) + MathF.Abs(a[i + 2] - b[i + 2]);
                count += 3;
            }
        }
        return count > 0 ? sum / count : 0f;
    }
}
