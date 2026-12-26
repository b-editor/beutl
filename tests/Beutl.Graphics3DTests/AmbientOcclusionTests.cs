using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Media;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class AmbientOcclusionTests
{
    private const int ContactWidth = 256;
    private const int ContactHeight = 144;
    private const float ContactAspect = (float)ContactWidth / ContactHeight;

    private static readonly Vector3 ContactBoxCenter = new(-150f, -95f, 0f);
    private static readonly Vector3 ContactBoxSize = new(160f, 190f, 160f);
    private static readonly Vector3 ContactBoxBase = new(-150f, 0f, -80f);
    private static readonly Vector3 ContactBoxBeside = new(-150f, 0f, -90f);
    private static readonly Vector3 ContactOpenFloor = new(280f, 0f, 150f);

    [Test]
    public void OffByDefault_MatchesNeverSetAndAllocatesNoPass()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var neverSet = CreateContactScene(context, 128, 72);
            Frame expected = neverSet.RenderDefault();
            Assert.That(neverSet.Renderer.HasAmbientOcclusionTarget, Is.False);

            using var explicitOff = CreateContactScene(context, 128, 72);
            Frame off = explicitOff.Render(0f, 50f);
            Assert.That(explicitOff.Renderer.HasAmbientOcclusionTarget, Is.False);
            Assert.That(off.Color, Is.EqualTo(expected.Color));

            foreach (float radius in (float[])[0f, -10f, float.NaN, float.PositiveInfinity])
            {
                using var invalid = CreateContactScene(context, 128, 72);
                Frame frame = invalid.Render(1f, radius);
                Assert.That(invalid.Renderer.HasAmbientOcclusionTarget, Is.False, $"radius {radius} must count as off");
                Assert.That(frame.Color, Is.EqualTo(expected.Color), $"radius {radius} must not change pixels");
            }
        });
    }

    [Test]
    public void Contact_DarkensFloorBesideBoxButNotOpenFloor()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var scene = CreateContactScene(context);
            Frame off = scene.Render(0f);
            Frame on = scene.Render(1f);
            (float sideX, float sideY) = Project(
                scene.Camera,
                ContactAspect,
                ContactBoxBeside,
                ContactWidth,
                ContactHeight
            );
            (float openX, float openY) = Project(
                scene.Camera,
                ContactAspect,
                ContactOpenFloor,
                ContactWidth,
                ContactHeight
            );

            (float sideOff, float sideOn) = PatchLuminance(off, on, sideX, sideY, radius: 1);
            (float openOff, float openOn) = PatchLuminance(off, on, openX, openY, radius: 3);
            float sideRatio = sideOn / sideOff;
            float openRatio = openOn / openOff;
            TestContext.Out.WriteLine(
                $"contact beside: off={sideOff:F4} on={sideOn:F4} ratio={sideRatio:F4}; "
                    + $"open: off={openOff:F4} on={openOn:F4} ratio={openRatio:F4} difference={openOff - openOn:F4}"
            );

            Assert.That(sideOff, Is.GreaterThan(0.5f), "The beside probe must lie on the lit floor.");
            Assert.That(openOff, Is.GreaterThan(0.5f), "The open probe must lie on the lit floor.");
            Assert.That(sideRatio, Is.LessThan(0.9f), "The floor beside the box must be visibly darker.");
            Assert.That(
                openOff - openOn,
                Is.LessThan(0.02f),
                "Open floor must stay within 0.02 of the unoccluded picture."
            );
        });
    }

    [Test]
    public void Asymmetric_DarkensVisibleSideOfBoxNotMirroredPlace()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var scene = CreateContactScene(context);
            Frame off = scene.Render(0f);
            Frame on = scene.Render(1f);
            (float centerX, float centerY) = Project(
                scene.Camera,
                ContactAspect,
                ContactBoxCenter,
                ContactWidth,
                ContactHeight
            );
            (float sideX, float sideY) = Project(
                scene.Camera,
                ContactAspect,
                ContactBoxBeside,
                ContactWidth,
                ContactHeight
            );
            (float baseX, float baseY) = Project(
                scene.Camera,
                ContactAspect,
                ContactBoxBase,
                ContactWidth,
                ContactHeight
            );
            float mirroredY = ContactHeight - 1f - sideY;

            (float sideOff, float sideOn) = PatchLuminance(off, on, sideX, sideY, radius: 1);
            (float mirrorOff, float mirrorOn) = PatchLuminance(off, on, sideX, mirroredY, radius: 1);
            float sideRatio = sideOn / sideOff;
            float mirrorRatio = mirrorOn / mirrorOff;
            TestContext.Out.WriteLine(
                $"asymmetric: box center=({centerX:F1},{centerY:F1}), base=({baseX:F1},{baseY:F1}), "
                    + $"side=({sideX:F1},{sideY:F1}) ratio={sideRatio:F4}, mirrored y={mirroredY:F1} ratio={mirrorRatio:F4}"
            );

            Assert.That(centerX, Is.LessThan(ContactWidth / 2f), "The box must stand left of the picture center.");
            Assert.That(centerY, Is.LessThan(ContactHeight / 2f), "The box must stand above the picture center.");
            Assert.That(sideOff, Is.GreaterThan(0.5f));
            Assert.That(mirrorOff, Is.GreaterThan(0.5f));
            Assert.That(sideY - baseY, Is.LessThan(6f), "The beside probe must touch the visible base of the box.");
            Assert.That(sideRatio, Is.LessThan(0.9f), "The visible side of the box must darken the floor.");
            Assert.That(mirrorRatio, Is.GreaterThan(0.93f), "The mirrored place must not darken.");
        });
    }

    [Test]
    public void FlatFloor_StaysCleanAtOriginAndFarFromIt()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            foreach (Vector3 offset in (Vector3[])[Vector3.Zero, new Vector3(3000f, 0f, 3000f)])
            {
                using var scene = CreateFlatFloorScene(context, offset);
                Frame off = scene.Render(0f);
                Frame on = scene.Render(1f);

                float minRatio = float.MaxValue;
                int violations = 0;
                int floorPixels = 0;
                for (int y = 0; y < on.Height; y++)
                {
                    for (int x = 0; x < on.Width; x++)
                    {
                        float offLuma = Luma(off.At(x, y));
                        if (offLuma < 0.2f)
                            continue;
                        floorPixels++;
                        float ratio = Luma(on.At(x, y)) / offLuma;
                        minRatio = MathF.Min(minRatio, ratio);
                        if (ratio < 0.97f)
                            violations++;
                    }
                }

                TestContext.Out.WriteLine(
                    $"flat at {offset}: floor pixels={floorPixels}, min ratio={minRatio:F4}, violations={violations}"
                );
                Assert.That(
                    floorPixels,
                    Is.GreaterThan(on.Width * on.Height / 2),
                    "The floor should fill the picture."
                );
                Assert.That(
                    minRatio,
                    Is.GreaterThanOrEqualTo(0.97f),
                    $"Flat floor has {violations} pixels darker than 0.97 of the unoccluded value (min {minRatio:F4})."
                );
            }
        });
    }

    // A preview renders small, and then one pixel spans more of a floor seen at a grazing angle than the radius.
    [TestCase(128, 72, 1)]
    [TestCase(128, 72, 4)]
    [TestCase(640, 360, 1)]
    public void GrazingFloor_StaysCleanAtAnyResolution(int width, int height, int sampleCount)
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            PerspectiveCamera camera = CreatePerspectiveCamera(new Vector3(0f, -130f, -950f), Vector3.Zero, 45f);
            using var scene = CreateFlatFloorScene(context, Vector3.Zero, camera, width, height, sampleCount);
            Frame off = scene.Render(0f);
            Frame on = scene.Render(1f);

            float minRatio = float.MaxValue;
            int floorPixels = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float offLuma = Luma(off.At(x, y));
                    if (offLuma < 0.9f)
                        continue;
                    floorPixels++;
                    minRatio = MathF.Min(minRatio, Luma(on.At(x, y)) / offLuma);
                }
            }

            TestContext.Out.WriteLine(
                $"grazing {width}x{height} at {sampleCount}x: {floorPixels} px, min ratio={minRatio:F4}"
            );
            Assert.That(floorPixels, Is.GreaterThan(width * height / 4));
            Assert.That(minRatio, Is.GreaterThanOrEqualTo(0.97f), "A flat floor must not occlude itself.");
        });
    }

    [Test]
    public void RangeCheck_ObjectFarInFrontDoesNotDarkenWall()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var scene = CreateRangeScene(context);
            Frame off = scene.Render(0f);
            Frame on = scene.Render(1f);
            Vector2[] corners = ProjectBox(
                scene.Camera,
                ContactAspect,
                new Vector3(0f, 0f, -600f),
                new Vector3(40f, 40f, 40f),
                ContactWidth,
                ContactHeight
            );
            float objectLeft = corners.Min(static p => p.X) - 1f;
            float objectRight = corners.Max(static p => p.X) + 1f;
            float objectTop = corners.Min(static p => p.Y) - 1f;
            float objectBottom = corners.Max(static p => p.Y) + 1f;

            float maxDarkening = 0f;
            int wallPixels = 0;
            for (int y = 0; y < ContactHeight; y++)
            {
                for (int x = 0; x < ContactWidth; x++)
                {
                    if (x >= objectLeft && x <= objectRight && y >= objectTop && y <= objectBottom)
                        continue;
                    float offLuma = Luma(off.At(x, y));
                    if (offLuma < 0.5f)
                        continue;
                    wallPixels++;
                    maxDarkening = MathF.Max(maxDarkening, (offLuma - Luma(on.At(x, y))) / offLuma);
                }
            }

            TestContext.Out.WriteLine(
                $"range: object rect x {objectLeft:F1}..{objectRight:F1}, y {objectTop:F1}..{objectBottom:F1}, "
                    + $"wall pixels={wallPixels}, max darkening={maxDarkening:F4}"
            );
            Assert.That(wallPixels, Is.GreaterThan(1000));
            Assert.That(
                maxDarkening,
                Is.LessThan(0.03f),
                "An object more than 10 radii in front of the wall must not darken it."
            );
        });
    }

    [TestCase("perspective")]
    [TestCase("orthographic")]
    public void Contact_WorksWithBothCameras(string cameraKind)
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            Camera3D camera =
                cameraKind == "perspective"
                    ? CreatePerspectiveCamera(new Vector3(0f, -420f, -520f), new Vector3(0f, -10f, 20f), 50f)
                    : CreateOrthographicCamera(new Vector3(0f, -420f, -520f), new Vector3(0f, -10f, 20f), 1100f);
            using var scene = CreateContactScene(context, camera: camera);
            Frame off = scene.Render(0f);
            Frame on = scene.Render(1f);
            (float sideX, float sideY) = Project(
                scene.Camera,
                ContactAspect,
                ContactBoxBeside,
                ContactWidth,
                ContactHeight
            );
            (float openX, float openY) = Project(
                scene.Camera,
                ContactAspect,
                ContactOpenFloor,
                ContactWidth,
                ContactHeight
            );
            (float sideOff, float sideOn) = PatchLuminance(off, on, sideX, sideY, radius: 1);
            (float openOff, float openOn) = PatchLuminance(off, on, openX, openY, radius: 3);
            TestContext.Out.WriteLine(
                $"{cameraKind}: beside off={sideOff:F4} on={sideOn:F4} ratio={sideOn / sideOff:F4}; "
                    + $"open difference={openOff - openOn:F4}"
            );
            Assert.That(sideOff, Is.GreaterThan(0.5f));
            Assert.That(openOff, Is.GreaterThan(0.5f));
            Assert.That(sideOn / sideOff, Is.LessThan(0.9f), $"{cameraKind}: floor beside box must darken.");
            Assert.That(openOff - openOn, Is.LessThan(0.02f), $"{cameraKind}: open floor must stay clean.");
        });
    }

    [Test]
    public void Msaa4x_MatchesSingleSampleAndLeavesNoDarkSilhouette()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var camera = CreatePerspectiveCamera(new Vector3(-150f, -420f, -520f), new Vector3(-150f, -10f, 20f), 50f);
            using var single = CreateContactScene(
                context,
                sampleCount: 1,
                camera: camera,
                backgroundColor: Colors.White
            );
            using var multi = CreateContactScene(
                context,
                sampleCount: 4,
                camera: camera,
                backgroundColor: Colors.White
            );
            Frame singleOff = single.Render(0f);
            Frame singleOn = single.Render(1f);
            Frame multiOff = multi.Render(0f);
            Frame multiOn = multi.Render(1f);
            Assert.That(single.Renderer.SampleCount, Is.EqualTo(1));
            Assert.That(multi.Renderer.SampleCount, Is.EqualTo(4));

            (float sideX, float sideY) = Project(
                single.Camera,
                ContactAspect,
                ContactBoxBeside,
                ContactWidth,
                ContactHeight
            );
            (float sOff, float sOn) = PatchLuminance(singleOff, singleOn, sideX, sideY, radius: 4);
            (float mOff, float mOn) = PatchLuminance(multiOff, multiOn, sideX, sideY, radius: 4);
            float singleDarkening = 1f - sOn / sOff;
            float multiDarkening = 1f - mOn / mOff;
            TestContext.Out.WriteLine(
                $"msaa: single darkening={singleDarkening:F4}, 4x darkening={multiDarkening:F4}, "
                    + $"difference={MathF.Abs(singleDarkening - multiDarkening):F4}"
            );
            Assert.That(
                MathF.Abs(singleDarkening - multiDarkening),
                Is.LessThan(0.03f),
                "MSAA must not change the mean darkening beside the box."
            );

            Vector2[] hull = ProjectBoxHull(
                single.Camera,
                ContactAspect,
                ContactBoxCenter,
                ContactBoxSize,
                ContactWidth,
                ContactHeight
            );
            int silhouettePixels = 0;
            int darkValleys = 0;
            for (int y = 1; y < ContactHeight - 1; y++)
            {
                for (int x = 1; x < ContactWidth - 1; x++)
                {
                    bool inside = InsideConvexPolygon(hull, x + 0.5f, y + 0.5f);
                    bool leftInside = InsideConvexPolygon(hull, x - 0.5f, y + 0.5f);
                    bool rightInside = InsideConvexPolygon(hull, x + 1.5f, y + 0.5f);
                    bool topInside = InsideConvexPolygon(hull, x + 0.5f, y - 0.5f);
                    bool bottomInside = InsideConvexPolygon(hull, x + 0.5f, y + 1.5f);
                    if (inside == leftInside && inside == rightInside && inside == topInside && inside == bottomInside)
                        continue;
                    silhouettePixels++;
                    float value = Luma(multiOn.At(x, y));
                    float horizontalMin = MathF.Min(Luma(multiOn.At(x - 1, y)), Luma(multiOn.At(x + 1, y)));
                    float verticalMin = MathF.Min(Luma(multiOn.At(x, y - 1)), Luma(multiOn.At(x, y + 1)));
                    if (value < horizontalMin - 0.1f || value < verticalMin - 0.1f)
                        darkValleys++;
                }
            }

            TestContext.Out.WriteLine($"msaa: silhouette pixels={silhouettePixels}, dark valley pixels={darkValleys}");
            Assert.That(silhouettePixels, Is.GreaterThan(50));
            Assert.That(darkValleys, Is.Zero, "No silhouette pixel may be a dark spike between brighter neighbors.");
        });
    }

    [Test]
    public void OnlyAmbientLight_IsAffected()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var light = new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(0.4f, 0.8f, 0.65f)) },
                Color = { Value = Colors.White },
                Intensity = { Value = 1f },
            };
            using (var directScene = CreateContactScene(context, ambientIntensity: 0f, lights: [light]))
            {
                Frame directOff = directScene.Render(0f);
                Frame directOn = directScene.Render(1f);
                Assert.That(
                    directOn.Color,
                    Is.EqualTo(directOff.Color),
                    "With no ambient light, ambient occlusion must not change direct light."
                );
            }

            using (
                var emissiveScene = CreateContactScene(
                    context,
                    floorMaterial: new PBRMaterial
                    {
                        Albedo = { Value = Colors.Black },
                        Roughness = { Value = 1f },
                        Metallic = { Value = 0f },
                        Emissive = { Value = Color.FromRgb(180, 120, 90) },
                    }
                )
            )
            {
                Frame emissiveOff = emissiveScene.Render(0f);
                Frame emissiveOn = emissiveScene.Render(1f);
                (float x, float y) = Project(
                    emissiveScene.Camera,
                    ContactAspect,
                    ContactBoxBeside,
                    ContactWidth,
                    ContactHeight
                );
                (float offValue, float onValue) = PatchLuminance(emissiveOff, emissiveOn, x, y, radius: 1);
                TestContext.Out.WriteLine($"emissive beside: off={offValue:F4} on={onValue:F4}");
                Assert.That(offValue, Is.GreaterThan(0.05f), "The emissive floor should be visible.");
                Assert.That(
                    MathF.Abs(onValue - offValue),
                    Is.LessThan(0.005f),
                    "An emissive surface in a corner must keep its value."
                );
            }

            using (var skyboxScene = CreateContactScene(context, ambientIntensity: 0f, skybox: SolidSky(Colors.White)))
            {
                Frame skyOff = skyboxScene.Render(0f);
                Frame skyOn = skyboxScene.Render(1f);
                (float x, float y) = Project(
                    skyboxScene.Camera,
                    ContactAspect,
                    ContactBoxBeside,
                    ContactWidth,
                    ContactHeight
                );
                (float offValue, float onValue) = PatchLuminance(skyOff, skyOn, x, y, radius: 1);
                float ratio = onValue / offValue;
                TestContext.Out.WriteLine($"skybox beside: off={offValue:F4} on={onValue:F4} ratio={ratio:F4}");
                Assert.That(offValue, Is.GreaterThan(0.5f), "The skybox must light the floor.");
                Assert.That(ratio, Is.LessThan(0.9f), "A corner lit by the skybox must get darker.");
            }
        });
    }

    [Test]
    public void Resolution_KeepsDarkeningOverTheSameWorldRegion()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var low = CreateContactScene(context, 320, 180, surfaceDensity: 1f);
            using var high = CreateContactScene(context, 1280, 720, surfaceDensity: 4f);
            Frame lowOff = low.Render(0f);
            Frame lowOn = low.Render(1f);
            Frame highOff = high.Render(0f);
            Frame highOn = high.Render(1f);
            Vector3[] region = [new(-210f, 0f, -83f), new(-90f, 0f, -83f), new(-90f, 0f, -100f), new(-210f, 0f, -100f)];
            (float lowMean, int lowCount) = MeanDarkeningInQuad(lowOff, lowOn, low.Camera, region);
            (float highMean, int highCount) = MeanDarkeningInQuad(highOff, highOn, high.Camera, region);
            TestContext.Out.WriteLine(
                $"resolution: 320x180 mean={lowMean:F4} ({lowCount} px), "
                    + $"1280x720 mean={highMean:F4} ({highCount} px), difference={MathF.Abs(lowMean - highMean):F4}"
            );
            Assert.That(lowCount, Is.GreaterThan(10));
            Assert.That(highCount, Is.GreaterThan(10));
            Assert.That(
                MathF.Abs(lowMean - highMean),
                Is.LessThan(0.03f),
                "The same world region must stay equally dark at both resolutions."
            );
        });
    }

    [Test]
    public void StillAndSwitching_RenderTheSamePictureAsAFreshRenderer()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var switching = CreateContactScene(context, 128, 72);
            Frame firstOn = switching.Render(1f);
            Frame off = switching.Render(0f);
            Frame secondOn = switching.Render(1f);
            Frame still = switching.Render(1f);

            using var freshOnScene = CreateContactScene(context, 128, 72);
            using var freshOffScene = CreateContactScene(context, 128, 72);
            Frame freshOn = freshOnScene.Render(1f);
            Frame freshOff = freshOffScene.Render(0f);
            Assert.That(still.Color, Is.EqualTo(firstOn.Color), "Two still frames must be byte-identical.");
            Assert.That(firstOn.Color, Is.EqualTo(freshOn.Color), "First frame must match a fresh renderer.");
            Assert.That(off.Color, Is.EqualTo(freshOff.Color), "Turning it off must match a fresh renderer.");
            Assert.That(secondOn.Color, Is.EqualTo(freshOn.Color), "Turning it on again must match a fresh renderer.");

            using var resizing = CreateContactScene(context, 128, 72);
            _ = resizing.Render(1f);
            resizing.Resize(160, 90);
            Frame resizedOff = resizing.Render(0f);
            resizing.Resize(128, 72);
            Frame afterResizeOn = resizing.Render(1f);
            using var freshWideOffScene = CreateContactScene(context, 160, 90);
            Frame freshWideOff = freshWideOffScene.Render(0f);
            Assert.That(
                resizedOff.Color,
                Is.EqualTo(freshWideOff.Color),
                "After a resize, off must match a fresh renderer at the resized extent."
            );
            Assert.That(
                afterResizeOn.Color,
                Is.EqualTo(freshOn.Color),
                "After resizing back, on must match a fresh renderer at the original extent."
            );
        });
    }

    [Test]
    public void ThroughScene3D_EditAndAnimationRedrawTheScene()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var editable = new DrawableHarness(128, 72);
            Frame zero = editable.Render(MediaTime.Zero);
            Assert.That(editable.Renderer!.HasAmbientOcclusionTarget, Is.False);

            editable.Scene.AmbientOcclusion.Value = 1f;
            Frame one = editable.Render(MediaTime.Zero);
            Assert.That(editable.LastNodeUpdated, Is.True, "Editing ambient occlusion must update the scene node.");
            Assert.That(one.Color, Is.Not.EqualTo(zero.Color), "AmbientOcclusion = 1 must differ from 0.");
            Assert.That(editable.Renderer!.HasAmbientOcclusionTarget, Is.True);

            editable.Scene.AmbientOcclusionRadius.Value = 1f;
            Frame smallRadius = editable.Render(MediaTime.Zero);
            Assert.That(editable.LastNodeUpdated, Is.True, "Editing the radius must update the scene node.");
            Assert.That(smallRadius.Color, Is.Not.EqualTo(one.Color), "Changing the radius must change the picture.");

            using var animated = new DrawableHarness(128, 72);
            animated.Scene.AmbientOcclusion.SetKeyFrameAnimation(LinearAnimation(0f, 1f, MediaTime.FromSeconds(1)));
            Frame animatedStart = animated.Render(MediaTime.Zero);
            Frame animatedEnd = animated.Render(MediaTime.FromSeconds(1));
            Assert.That(animated.LastNodeUpdated, Is.True, "Animating ambient occlusion must update the scene node.");
            Assert.That(animatedStart.Color, Is.EqualTo(zero.Color), "Animation at t=0 must equal strength 0.");
            Assert.That(animatedEnd.Color, Is.EqualTo(one.Color), "Animation at t=1 must equal strength 1.");

            using var radiusAnimated = new DrawableHarness(128, 72);
            radiusAnimated.Scene.AmbientOcclusion.Value = 1f;
            _ = radiusAnimated.Render(MediaTime.Zero);
            radiusAnimated.Scene.AmbientOcclusionRadius.SetKeyFrameAnimation(
                LinearAnimation(50f, 1f, MediaTime.FromSeconds(1))
            );
            Frame radiusStart = radiusAnimated.Render(MediaTime.Zero);
            Frame radiusEnd = radiusAnimated.Render(MediaTime.FromSeconds(1));
            Assert.That(radiusAnimated.LastNodeUpdated, Is.True, "Animating the radius must update the scene node.");
            Assert.That(
                radiusEnd.Color,
                Is.Not.EqualTo(radiusStart.Color),
                "Animating the radius must redraw the picture."
            );
        });
    }

    private static KeyFrameAnimation<float> LinearAnimation(float from, float to, MediaTime duration)
    {
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = from },
                Easing = { Value = new LinearEasing() },
            }
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = duration },
                Value = { Value = to },
                Easing = { Value = new LinearEasing() },
            }
        );
        return animation;
    }

    private static ProceduralSkybox SolidSky(Color color) =>
        new()
        {
            SkyColor = { Value = color },
            HorizonColor = { Value = color },
            GroundColor = { Value = color },
            SunIntensity = { Value = 0f },
            ShowBackground = { Value = false },
            LightsScene = { Value = true },
        };

    private static PBRMaterial WhiteMaterial() =>
        new()
        {
            Albedo = { Value = Colors.White },
            Roughness = { Value = 0.9f },
            Metallic = { Value = 0f },
        };

    private static PerspectiveCamera CreatePerspectiveCamera(Vector3 position, Vector3 target, float fieldOfView) =>
        new()
        {
            Position = { Value = position },
            Target = { Value = target },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = fieldOfView },
            NearPlane = { Value = 1f },
            FarPlane = { Value = 5000f },
        };

    private static OrthographicCamera CreateOrthographicCamera(Vector3 position, Vector3 target, float width) =>
        new()
        {
            Position = { Value = position },
            Target = { Value = target },
            Up = { Value = -Vector3.UnitY },
            Width = { Value = width },
            NearPlane = { Value = 1f },
            FarPlane = { Value = 5000f },
        };

    private static GpuScene CreateContactScene(
        IGraphicsContext context,
        int width = ContactWidth,
        int height = ContactHeight,
        int sampleCount = 1,
        Camera3D? camera = null,
        PBRMaterial? floorMaterial = null,
        IEnumerable<Light3D>? lights = null,
        float ambientIntensity = 1f,
        float surfaceDensity = 1f,
        Skybox3D? skybox = null,
        Color? backgroundColor = null
    )
    {
        var floor = new Cube3D
        {
            Width = { Value = 1100f },
            Height = { Value = 20f },
            Depth = { Value = 1100f },
            Position = { Value = new Vector3(0f, 10f, 100f) },
            ReceiveShadows = { Value = true },
            Material = { Value = floorMaterial ?? WhiteMaterial() },
        };
        var box = new Cube3D
        {
            Width = { Value = ContactBoxSize.X },
            Height = { Value = ContactBoxSize.Y },
            Depth = { Value = ContactBoxSize.Z },
            Position = { Value = ContactBoxCenter },
            Material = { Value = WhiteMaterial() },
        };
        Camera3D cameraModel = camera
            ?? CreatePerspectiveCamera(new Vector3(0f, -420f, -520f), new Vector3(0f, -10f, 20f), 50f);
        return new GpuScene(
            context,
            width,
            height,
            sampleCount,
            cameraModel,
            [floor, box],
            lights,
            backgroundColor: backgroundColor,
            ambientIntensity: ambientIntensity,
            surfaceDensity: surfaceDensity,
            skybox: skybox
        );
    }

    private static GpuScene CreateFlatFloorScene(
        IGraphicsContext context,
        Vector3 offset,
        PerspectiveCamera? camera = null,
        int width = ContactWidth,
        int height = ContactHeight,
        int sampleCount = 1
    )
    {
        var floor = new Cube3D
        {
            Width = { Value = 2000f },
            Height = { Value = 20f },
            Depth = { Value = 2000f },
            Position = { Value = new Vector3(0f, 10f, 0f) + offset },
            Material = { Value = WhiteMaterial() },
        };
        camera ??= CreatePerspectiveCamera(
            new Vector3(0f, -450f, -700f) + offset,
            new Vector3(0f, 0f, 0f) + offset,
            45f
        );
        return new GpuScene(context, width, height, sampleCount, camera, [floor]);
    }

    private static GpuScene CreateRangeScene(IGraphicsContext context)
    {
        var wall = new Cube3D
        {
            Width = { Value = 1200f },
            Height = { Value = 1200f },
            Depth = { Value = 20f },
            Position = { Value = new Vector3(0f, 0f, 10f) },
            Material = { Value = WhiteMaterial() },
        };
        var objectCube = new Cube3D
        {
            Width = { Value = 40f },
            Height = { Value = 40f },
            Depth = { Value = 40f },
            Position = { Value = new Vector3(0f, 0f, -600f) },
            Material = { Value = WhiteMaterial() },
        };
        PerspectiveCamera camera = CreatePerspectiveCamera(new Vector3(0f, 0f, -1200f), Vector3.Zero, 45f);
        return new GpuScene(context, ContactWidth, ContactHeight, 1, camera, [wall, objectCube]);
    }

    private static (float X, float Y) Project(
        Camera3D.Resource camera,
        float aspectRatio,
        Vector3 world,
        int width,
        int height
    )
    {
        Matrix4x4 viewProjection = camera.GetViewMatrix() * camera.GetProjectionMatrix(aspectRatio);
        Vector4 clip = Vector4.Transform(new Vector4(world, 1f), viewProjection);
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        return ((ndcX * 0.5f + 0.5f) * width, (1f - (ndcY * 0.5f + 0.5f)) * height);
    }

    private static Vector2[] ProjectBox(
        Camera3D.Resource camera,
        float aspectRatio,
        Vector3 center,
        Vector3 size,
        int width,
        int height
    )
    {
        var points = new List<Vector2>(8);
        for (int corner = 0; corner < 8; corner++)
        {
            var world = new Vector3(
                center.X + ((corner & 1) == 0 ? -0.5f : 0.5f) * size.X,
                center.Y + ((corner & 2) == 0 ? -0.5f : 0.5f) * size.Y,
                center.Z + ((corner & 4) == 0 ? -0.5f : 0.5f) * size.Z
            );
            (float x, float y) = Project(camera, aspectRatio, world, width, height);
            points.Add(new Vector2(x, y));
        }

        return [.. points];
    }

    private static Vector2[] ProjectBoxHull(
        Camera3D.Resource camera,
        float aspectRatio,
        Vector3 center,
        Vector3 size,
        int width,
        int height
    ) => ConvexHull([.. ProjectBox(camera, aspectRatio, center, size, width, height)]);

    private static Vector2[] ConvexHull(List<Vector2> points)
    {
        points.Sort(static (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        var hull = new List<Vector2>();
        foreach (Vector2 point in points)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], point) <= 0f)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }

        int lowerCount = hull.Count;
        for (int i = points.Count - 2; i >= 0; i--)
        {
            Vector2 point = points[i];
            while (hull.Count > lowerCount && Cross(hull[^2], hull[^1], point) <= 0f)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }

        hull.RemoveAt(hull.Count - 1);
        return [.. hull];

        static float Cross(Vector2 a, Vector2 b, Vector2 c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
    }

    private static bool InsideConvexPolygon(IReadOnlyList<Vector2> hull, float x, float y)
    {
        bool hasPositive = false;
        bool hasNegative = false;
        for (int i = 0; i < hull.Count; i++)
        {
            Vector2 a = hull[i];
            Vector2 b = hull[(i + 1) % hull.Count];
            float cross = (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);
            if (cross > 1e-4f)
                hasPositive = true;
            else if (cross < -1e-4f)
                hasNegative = true;
            if (hasPositive && hasNegative)
                return false;
        }

        return true;
    }

    private static (float Off, float On) PatchLuminance(Frame off, Frame on, float centerX, float centerY, int radius)
    {
        int left = Math.Max(0, (int)MathF.Round(centerX) - radius);
        int right = Math.Min(off.Width - 1, (int)MathF.Round(centerX) + radius);
        int top = Math.Max(0, (int)MathF.Round(centerY) - radius);
        int bottom = Math.Min(off.Height - 1, (int)MathF.Round(centerY) + radius);
        float offSum = 0f;
        float onSum = 0f;
        int count = 0;
        for (int y = top; y <= bottom; y++)
        {
            for (int x = left; x <= right; x++)
            {
                offSum += Luma(off.At(x, y));
                onSum += Luma(on.At(x, y));
                count++;
            }
        }

        return (offSum / count, onSum / count);
    }

    private static (float MeanDarkening, int Count) MeanDarkeningInQuad(
        Frame off,
        Frame on,
        Camera3D.Resource camera,
        Vector3[] worldCorners
    )
    {
        float aspect = (float)off.Width / off.Height;
        Vector2[] quad =
        [
            .. worldCorners.Select(corner =>
            {
                (float x, float y) = Project(camera, aspect, corner, off.Width, off.Height);
                return new Vector2(x, y);
            }),
        ];
        int left = Math.Max(0, (int)MathF.Floor(quad.Min(static p => p.X)));
        int right = Math.Min(off.Width - 1, (int)MathF.Ceiling(quad.Max(static p => p.X)));
        int top = Math.Max(0, (int)MathF.Floor(quad.Min(static p => p.Y)));
        int bottom = Math.Min(off.Height - 1, (int)MathF.Ceiling(quad.Max(static p => p.Y)));
        float sum = 0f;
        int count = 0;
        for (int y = top; y <= bottom; y++)
        {
            for (int x = left; x <= right; x++)
            {
                if (!InsideConvexPolygon(quad, x + 0.5f, y + 0.5f))
                    continue;
                float offLuma = Luma(off.At(x, y));
                if (offLuma < 0.5f)
                    continue;
                sum += 1f - Luma(on.At(x, y)) / offLuma;
                count++;
            }
        }

        return (count == 0 ? 0f : sum / count, count);
    }

    private static float Luma(Vector4 color) => 0.2126f * color.X + 0.7152f * color.Y + 0.0722f * color.Z;

    private sealed class GpuScene : IDisposable
    {
        private readonly CompositionContext _composition = new(MediaTime.Zero);
        private readonly Renderer3D _renderer;
        private readonly Camera3D.Resource _camera;
        private readonly Object3D.Resource[] _objects;
        private readonly Light3D.Resource[] _lights;
        private readonly Skybox3D.Resource? _skybox;
        private readonly Color _backgroundColor;
        private readonly Color _ambientColor;
        private readonly float _ambientIntensity;

        public GpuScene(
            IGraphicsContext context,
            int width,
            int height,
            int sampleCount,
            Camera3D camera,
            IEnumerable<Object3D> objects,
            IEnumerable<Light3D>? lights = null,
            Color? backgroundColor = null,
            Color? ambientColor = null,
            float ambientIntensity = 1f,
            float surfaceDensity = 1f,
            Skybox3D? skybox = null
        )
        {
            Width = width;
            Height = height;
            _camera = (Camera3D.Resource)camera.ToResource(_composition);
            _objects = [.. objects.Select(item => (Object3D.Resource)item.ToResource(_composition))];
            _lights = lights is null ? [] : [.. lights.Select(item => (Light3D.Resource)item.ToResource(_composition))];
            _skybox = skybox is null ? null : (Skybox3D.Resource)skybox.ToResource(_composition);
            _backgroundColor = backgroundColor ?? Colors.Black;
            _ambientColor = ambientColor ?? Colors.White;
            _ambientIntensity = ambientIntensity;
            _renderer = new Renderer3D(context, sampleCount);
            _renderer.Initialize(width, height);
            _renderer.SurfaceDensity = surfaceDensity;
            if (_skybox is not null)
            {
                _renderer.EnsureSkyboxTarget();
                _renderer.EnsureEnvironmentTarget();
            }
        }

        public int Width { get; private set; }

        public int Height { get; private set; }

        public Renderer3D Renderer => _renderer;

        public Camera3D.Resource Camera => _camera;

        public Frame RenderDefault()
        {
            _renderer.Render(
                _composition,
                _camera,
                _objects,
                _lights,
                _backgroundColor,
                _ambientColor,
                _ambientIntensity,
                null,
                GizmoMode.None,
                _skybox
            );
            return new Frame(_renderer.DownloadPixels(), Width, Height);
        }

        public Frame Render(float strength, float radius = 50f)
        {
            _renderer.AmbientOcclusion = strength;
            _renderer.AmbientOcclusionRadius = radius;
            _renderer.Render(
                _composition,
                _camera,
                _objects,
                _lights,
                _backgroundColor,
                _ambientColor,
                _ambientIntensity,
                null,
                GizmoMode.None,
                _skybox
            );
            return new Frame(_renderer.DownloadPixels(), Width, Height);
        }

        public void Resize(int width, int height)
        {
            Width = width;
            Height = height;
            _renderer.Resize(width, height);
        }

        public void Dispose()
        {
            _renderer.Dispose();
            foreach (Object3D.Resource item in _objects)
                item.Dispose();
            foreach (Light3D.Resource item in _lights)
                item.Dispose();
            _skybox?.Dispose();
            _camera.Dispose();
        }
    }

    private sealed class DrawableHarness : IDisposable
    {
        private readonly CompositionContext _firstContext = CompositionContext.Default;
        private readonly Scene3D.Resource _resource;
        private readonly Scene3DRenderNode _node;
        private readonly int _width;
        private readonly int _height;

        public DrawableHarness(int width, int height)
        {
            _width = width;
            _height = height;
            Scene = new Scene3D
            {
                RenderWidth = { Value = width },
                RenderHeight = { Value = height },
                AmbientIntensity = { Value = 1f },
                AmbientColor = { Value = Colors.White },
                BackgroundColor = { Value = Colors.Black },
                AntiAliasing = { Value = AntiAliasingMode.Off },
                Camera =
                {
                    Value = CreatePerspectiveCamera(new Vector3(0f, -420f, -520f), new Vector3(0f, -10f, 20f), 50f),
                },
            };
            Scene.Objects.Add(
                new Cube3D
                {
                    Width = { Value = 1100f },
                    Height = { Value = 20f },
                    Depth = { Value = 1100f },
                    Position = { Value = new Vector3(0f, 10f, 100f) },
                    Material = { Value = WhiteMaterial() },
                }
            );
            Scene.Objects.Add(
                new Cube3D
                {
                    Width = { Value = ContactBoxSize.X },
                    Height = { Value = ContactBoxSize.Y },
                    Depth = { Value = ContactBoxSize.Z },
                    Position = { Value = ContactBoxCenter },
                    Material = { Value = WhiteMaterial() },
                }
            );
            _resource = Scene.ToResource(_firstContext);
            _node = new Scene3DRenderNode(_resource);
        }

        public Scene3D Scene { get; }

        public Renderer3D? Renderer => _resource.Renderer;

        public bool LastNodeUpdated { get; private set; }

        public Frame Render(MediaTime time)
        {
            var context = new CompositionContext(time);
            bool changed = false;
            _resource.Reconcile(Scene, context, ref changed);
            LastNodeUpdated = _node.Update(_resource);
            using var renderer = new RenderNodeRenderer(
                _node,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = new Rect(0, 0, _width, _height),
                    OutputScale = 1,
                    MaxWorkingScale = 1,
                    CacheOptions = RenderCacheOptions.Disabled,
                }
            );
            using var raster = renderer.Rasterize();
            Renderer3D gpu = _resource.Renderer!;
            return new Frame(gpu.DownloadPixels(), _width, _height);
        }

        public void Dispose()
        {
            _node.Dispose();
            _resource.Dispose();
        }
    }

    private sealed class Frame(byte[] color, int width, int height)
    {
        public byte[] Color { get; } = color;
        public int Width { get; } = width;
        public int Height { get; } = height;

        public Vector4 At(int x, int y)
        {
            int offset = (y * Width + x) * 8;
            return new Vector4(
                (float)BitConverter.ToHalf(Color, offset),
                (float)BitConverter.ToHalf(Color, offset + 2),
                (float)BitConverter.ToHalf(Color, offset + 4),
                (float)BitConverter.ToHalf(Color, offset + 6)
            );
        }
    }
}
