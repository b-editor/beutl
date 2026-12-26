using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Serialization;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class TransparentRefractionTests
{
    private const int Size = 129;
    private const int Center = Size / 2;
    private const float CameraDistance = 4.8284271f;
    private static readonly Color s_background = Color.FromRgb(40, 120, 200);

    private IGraphicsContext _context = null!;
    private DirectoryInfo _directory = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _context = GpuTestEnvironment.EnsureAvailable();
        _directory = Directory.CreateTempSubdirectory("beutl-transparent-refraction-");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _directory.Delete(true);
    }

    [TestCase(false, 1)]
    [TestCase(true, 4)]
    public void Thickness_zero_and_ior_one_match_default_without_capture(bool skybox, int samples)
    {
        Color background = s_background;
        var camera = CreateCamera();
        var card = CreateCard(CreateRampMap("identity-ramp.png"), width: 8f, height: 8f, z: 3f);
        var lights = new List<Light3D>();
        ProceduralSkybox? sky = null;
        if (skybox)
        {
            sky = new ProceduralSkybox
            {
                SkyColor = { Value = Color.FromRgb(60, 120, 200) },
                HorizonColor = { Value = Color.FromRgb(180, 200, 230) },
                GroundColor = { Value = Color.FromRgb(90, 90, 100) },
                SunIntensity = { Value = 0.5f },
            };
        }

        var defaultPane = CreatePane(
            new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0.5f },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = 0.1f },
            },
            rotation: new Vector3(60, 0, 0)
        );
        var zeroThicknessPane = CreatePane(
            new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0.5f },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = 0.1f },
                Thickness = { Value = 0f },
            },
            rotation: new Vector3(60, 0, 0)
        );
        var iorOnePane = CreatePane(
            new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0.5f },
                IndexOfRefraction = { Value = 1f },
                Roughness = { Value = 0.1f },
                Thickness = { Value = 5f },
            },
            rotation: new Vector3(60, 0, 0)
        );
        var iorOneBaselinePane = CreatePane(
            new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0.5f },
                IndexOfRefraction = { Value = 1f },
                Roughness = { Value = 0.1f },
            },
            rotation: new Vector3(60, 0, 0)
        );

        Rendered expected = Render(camera, [card, defaultPane], lights, background, sampleCount: samples, skybox: sky);
        Rendered zero = Render(
            camera,
            [card, zeroThicknessPane],
            lights,
            background,
            sampleCount: samples,
            skybox: sky
        );
        Rendered iorOneBaseline = Render(
            camera,
            [card, iorOneBaselinePane],
            lights,
            background,
            sampleCount: samples,
            skybox: sky
        );
        Rendered iorOne = Render(camera, [card, iorOnePane], lights, background, sampleCount: samples, skybox: sky);

        TestContext.Out.WriteLine(
            $"skybox={skybox}, samples={samples}: expected samples {expected.SampleCount}, captures "
                + $"{expected.CaptureCount}/{zero.CaptureCount}/{iorOne.CaptureCount}"
        );
        Assert.Multiple(() =>
        {
            if (samples == 4)
                Assert.That(expected.SampleCount, Is.EqualTo(4));
            Assert.That(expected.CaptureCount, Is.EqualTo(0));
            Assert.That(zero.CaptureCount, Is.EqualTo(0));
            Assert.That(iorOne.CaptureCount, Is.EqualTo(0));
            Assert.That(zero.Pixels, Is.EqualTo(expected.Pixels));
            Assert.That(iorOne.Pixels, Is.EqualTo(iorOneBaseline.Pixels));
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Refraction_offsets_match_the_projected_exit(bool orthographic, bool aroundY)
    {
        Camera3D camera = orthographic ? CreateOrthographicCamera() : CreateCamera();
        ImageTextureSource ramp = CreateRampMap("offset-ramp.png");
        var card = CreateCard(ramp, width: 8f, height: 8f, z: 3f);
        Vector3 rotation = aroundY ? new Vector3(90, 30, 0) : new Vector3(60, 0, 0);
        const float thickness = 1.2f;
        const float ior = 1.5f;
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = ior },
            Roughness = { Value = 0f },
            Thickness = { Value = thickness },
        };
        Plane3D pane = CreatePane(material, rotation: rotation);
        Matrix4x4 world = PlaneWorld(pane);

        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);

        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Vector3 cameraPosition = camera.Position.Value;
        Refraction refraction = ComputeRefraction(
            Vector3.Zero,
            normal,
            cameraPosition,
            view,
            projection,
            thickness,
            ior,
            1f,
            uv0
        );
        Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
        Vector4 expected = CompositeSurfaceOnly(
            material,
            normal,
            Vector3.Zero,
            cameraPosition,
            behind,
            material.Opacity.Value
        );
        Vector4 pixel = actual.ReadFramePixel(Center, Center);

        Vector2 flipped =
            uv0
            + new Vector2(
                aroundY ? -(refraction.Uv1.X - uv0.X) : refraction.Uv1.X - uv0.X,
                aroundY ? refraction.Uv1.Y - uv0.Y : -(refraction.Uv1.Y - uv0.Y)
            );
        Vector4 wrong = SampleBilinear(reference.Pixels, reference.Width, reference.Height, flipped);
        Vector4 unrefracted = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        TestContext.Out.WriteLine(
            $"ortho={orthographic}, aroundY={aroundY}: uv0 {uv0}, uv1 {refraction.Uv1}, "
                + $"pixel {pixel}, expected {expected}, wrong-sign {wrong}, unrefracted {unrefracted}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(actual.CaptureCount, Is.EqualTo(1));
            Assert.That(
                Vector4.Distance(pixel, expected),
                Is.LessThan(0.01f),
                "The refracted sample matches the ramp at the projected exit position."
            );
            Assert.That(
                Vector4.Distance(pixel, unrefracted),
                Is.GreaterThan(0.02f),
                "The pane must move the sample away from the unrefracted pixel."
            );
            Assert.That(
                Vector4.Distance(expected, wrong),
                Is.GreaterThan(0.03f),
                "Flipping one axis of the offset must land on a different part of the ramp."
            );
        });
    }

    [Test]
    public void Pane_facing_camera_shows_the_center_without_offset()
    {
        var camera = CreateCamera();
        ImageTextureSource ramp = CreateRampMap("facing-ramp.png");
        var card = CreateCard(ramp, width: 8f, height: 8f, z: 3f);
        const float thickness = 2f;
        const float ior = 1.5f;
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = ior },
            Roughness = { Value = 0f },
            Thickness = { Value = thickness },
        };
        Plane3D pane = CreatePane(material);
        Matrix4x4 world = PlaneWorld(pane);

        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);

        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Vector3 cameraPosition = camera.Position.Value;
        Refraction refraction = ComputeRefraction(
            Vector3.Zero,
            normal,
            cameraPosition,
            view,
            projection,
            thickness,
            ior,
            1f,
            uv0
        );
        Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        Vector4 expected = CompositeSurfaceOnly(
            material,
            normal,
            Vector3.Zero,
            cameraPosition,
            behind,
            material.Opacity.Value
        );
        Vector4 pixel = actual.ReadFramePixel(Center, Center);

        TestContext.Out.WriteLine($"Facing pane: uv0 {uv0}, uv1 {refraction.Uv1}, pixel {pixel}, expected {expected}");
        Assert.Multiple(() =>
        {
            Assert.That(
                Vector2.Distance(refraction.Uv1, uv0),
                Is.LessThan(1e-5f),
                "Exit on the view axis projects to the same pixel."
            );
            Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.015f));
        });
    }

    [TestCase(24, 0)]
    [TestCase(-20, 26)]
    public void Pane_facing_an_orthographic_camera_shifts_nothing_away_from_the_center(int right, int up)
    {
        OrthographicCamera camera = CreateOrthographicCamera();
        var card = CreateCard(CreateRampMap("orthographic-ramp.png"), width: 8f, height: 8f, z: 3f);
        var material = new TransparentMaterial
        {
            Opacity = { Value = 0f },
            Roughness = { Value = 0f },
            Thickness = { Value = 2f },
        };
        Plane3D pane = CreatePane(material);

        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);

        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        int x = Center + right;
        int y = Center + up;
        Vector3 position = WorldPointOnRayAtZ(view, projection, FramePixelUv(x, y), 0f);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), PlaneWorld(pane)));
        Vector4 expected = CompositeSurfaceOnly(
            material,
            normal,
            position,
            camera.Position.Value,
            reference.ReadFramePixel(x, y),
            0f
        );
        Vector4 pixel = actual.ReadFramePixel(x, y);
        TestContext.Out.WriteLine($"({right}, {up}): pixel {pixel}, expected {expected}");
        Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.005f));
    }

    [Test]
    public void Higher_ior_and_thickness_move_the_sample_farther_and_scale_doubles_thickness()
    {
        var camera = CreateCamera();
        ImageTextureSource ramp = CreateRampMap("size-ramp.png");
        var card = CreateCard(ramp, width: 8f, height: 8f, z: 3f);
        Vector3 rotation = new(60, 0, 0);
        Rendered reference = Render(camera, [card], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 cameraPosition = camera.Position.Value;

        (Vector2 Uv1, Vector4 Pixel, Vector4 Expected) Measure(
            float thickness,
            float ior,
            float scale,
            int? sampleOverride = null
        )
        {
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0f },
                IndexOfRefraction = { Value = ior },
                Roughness = { Value = 0f },
                Thickness = { Value = thickness },
            };
            Plane3D pane = CreatePane(material, rotation: rotation, scale: new Vector3(scale));
            Matrix4x4 world = PlaneWorld(pane);
            Rendered rendered = Render(camera, [card, pane], [], s_background);
            Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
            Refraction refraction = ComputeRefraction(
                Vector3.Zero,
                normal,
                cameraPosition,
                view,
                projection,
                thickness,
                ior,
                scale,
                uv0
            );
            Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
            Vector4 expected = CompositeSurfaceOnly(
                material,
                normal,
                Vector3.Zero,
                cameraPosition,
                behind,
                material.Opacity.Value
            );
            return (refraction.Uv1, rendered.ReadFramePixel(Center, Center), expected);
        }

        var thin = Measure(0.4f, 1.5f, 1f);
        var thick = Measure(0.8f, 1.5f, 1f);
        var lowIor = Measure(0.8f, 1.2f, 1f);
        var scaled = Measure(0.4f, 1.5f, 2f);
        float thinOffset = Vector2.Distance(thin.Uv1, uv0);
        float thickOffset = Vector2.Distance(thick.Uv1, uv0);
        float lowIorOffset = Vector2.Distance(lowIor.Uv1, uv0);
        float scaledOffset = Vector2.Distance(scaled.Uv1, uv0);
        TestContext.Out.WriteLine(
            $"Offsets: thin {thinOffset}, thick {thickOffset}, low ior {lowIorOffset}, scaled {scaledOffset}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(thickOffset, Is.GreaterThan(thinOffset * 1.5f), "Larger thickness moves farther.");
            Assert.That(thickOffset, Is.GreaterThan(lowIorOffset * 1.2f), "Higher IOR moves farther.");
            Assert.That(
                scaledOffset,
                Is.EqualTo(thickOffset).Within(1e-4f),
                "Scaling a model by 2 doubles the thickness."
            );
            Assert.That(Vector4.Distance(thin.Pixel, thin.Expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(thick.Pixel, thick.Expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(lowIor.Pixel, lowIor.Expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(scaled.Pixel, scaled.Expected), Is.LessThan(0.02f));
        });
    }

    [Test]
    public void Glass_sphere_swaps_the_left_and_right_of_a_picture_near_its_rim()
    {
        var camera = CreateCamera();
        ImageTextureSource picture = CreateMap("red-blue-picture.png", 128, 1, (x, _) =>
            x < 64 ? ((byte)255, (byte)0, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)255, (byte)255)
        );
        var card = CreateCard(picture, width: 8f, height: 8f, z: 3f);
        const float radius = 1f;
        const float thickness = 4f;
        const float ior = 1.5f;
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = ior },
            Roughness = { Value = 0f },
            Thickness = { Value = thickness },
        };
        var sphere = new Sphere3D
        {
            Radius = { Value = radius },
            Segments = { Value = 48 },
            Rings = { Value = 24 },
            Material = { Value = material },
        };
        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, sphere], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        const int offset = 26;
        TestContext.Out.WriteLine("Sphere refraction near the rim");
        Assert.Multiple(() =>
        {
            foreach (int direction in new[] { -1, 1 })
            {
                int frameX = Center + (direction * offset);
                int frameY = Center;
                Vector2 uv0 = new((frameX + 0.5f) / Size, (frameY + 0.5f) / Size);
                (Vector3 position, Vector3 normal) = IntersectSphereFront(
                    camera,
                    view,
                    projection,
                    Vector3.Zero,
                    radius,
                    uv0
                );
                Refraction refraction = ComputeRefraction(
                    position,
                    normal,
                    camera.Position.Value,
                    view,
                    projection,
                    thickness,
                    ior,
                    1f,
                    uv0
                );
                Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
                Vector4 expected = CompositeSurfaceOnly(
                    material,
                    normal,
                    position,
                    camera.Position.Value,
                    behind,
                    material.Opacity.Value
                );
                Vector4 pixel = actual.ReadFramePixel(frameX, frameY);
                Vector4 direct = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
                bool directRed = direct.X > direct.Z;
                bool expectedRed = expected.X > expected.Z;
                TestContext.Out.WriteLine(
                    $"  direction {direction}: uv0 {uv0}, uv1 {refraction.Uv1}, direct {direct}, expected {expected}, "
                        + $"pixel {pixel}"
                );
                Assert.That(
                    Vector4.Distance(pixel, expected),
                    Is.LessThan(0.02f),
                    "The glass sphere shows the picture at the refracted position."
                );
                Assert.That(
                    directRed,
                    Is.Not.EqualTo(expectedRed),
                    "Near the rim the picture's sides must appear swapped."
                );
            }

            int outsideX = Center + 42;
            Vector4 outside = actual.ReadFramePixel(outsideX, Center);
            Vector4 plainOutside = reference.ReadFramePixel(outsideX, Center);
            Assert.That(
                Vector4.Distance(outside, plainOutside),
                Is.LessThan(0.01f),
                "Outside the sphere the picture is unrefracted."
            );
        });
    }

    [Test]
    public void Opacity_color_alpha_and_hole_in_the_color_map_match_the_formula()
    {
        var camera = CreateCamera();
        Color background = Color.FromArgb(128, 40, 120, 200);
        Color ambientColor = Colors.White;
        const float ambientIntensity = 0.2f;
        foreach (
            (float opacity, byte colorAlpha) in new[]
            {
                (0f, (byte)255),
                (0.5f, (byte)255),
                (1f, (byte)255),
                (0.6f, (byte)128),
            }
        )
        {
            var material = new TransparentMaterial
            {
                Color = { Value = Color.FromArgb(colorAlpha, 255, 255, 255) },
                Opacity = { Value = opacity },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = 0f },
                Thickness = { Value = 2f },
            };
            Plane3D pane = CreatePane(material);
            Rendered actual = Render(camera, [pane], [], background, ambientColor, ambientIntensity);
            Vector4 pixel = actual.ReadFramePixel(Center, Center);
            Vector4 expected = TransparentMaterialTests.ExpectedOverBackground(
                material,
                background,
                opacity,
                ambientColor,
                ambientIntensity
            );
            TestContext.Out.WriteLine(
                $"opacity {opacity}, color alpha {colorAlpha}: pixel {pixel}, expected {expected}"
            );
            Assert.Multiple(() =>
            {
                Assert.That(actual.CaptureCount, Is.EqualTo(1));
                Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.015f));
            });
        }

        var holeMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 1.2f },
            ColorMap = { Value = CreateMap("hole.png", 1, 1, (_, _) => ((byte)255, (byte)255, (byte)255, (byte)0)) },
        };
        Plane3D holePane = CreatePane(holeMaterial, rotation: new Vector3(60, 0, 0));
        var rampCard = CreateCard(CreateRampMap("hole-ramp.png"), width: 8f, height: 8f, z: 3f);
        Rendered plain = Render(camera, [rampCard], [], s_background);
        Rendered hole = Render(camera, [rampCard, holePane], [], s_background);
        TestContext.Out.WriteLine("Hole in the color map");
        Assert.Multiple(() =>
        {
            Assert.That(hole.CaptureCount, Is.EqualTo(1));
            Assert.That(hole.Pixels, Is.EqualTo(plain.Pixels));
        });
    }

    [Test]
    public void Half_transparent_color_mixes_unrefracted_and_refracted_background()
    {
        var camera = CreateCamera();
        var card = CreateCard(CreateRampMap("half-color-ramp.png"), width: 8f, height: 8f, z: 3f);
        var material = new TransparentMaterial
        {
            Color = { Value = Color.FromArgb(128, 255, 255, 255) },
            Opacity = { Value = 0.3f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 1.2f },
        };
        Plane3D pane = CreatePane(material, rotation: new Vector3(60, 0, 0));
        Matrix4x4 world = PlaneWorld(pane);
        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Refraction refraction = ComputeRefraction(
            Vector3.Zero,
            normal,
            camera.Position.Value,
            view,
            projection,
            1.2f,
            1.5f,
            1f,
            uv0
        );
        Vector4 unrefracted = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        Vector4 refracted = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
        Vector4 baseColor = material.Color.Value.ToLinearPremultiplied();
        Vector4 behind = Vector4.Lerp(unrefracted, refracted, baseColor.W);
        Vector4 expected = CompositeSurfaceOnly(
            material,
            normal,
            Vector3.Zero,
            camera.Position.Value,
            behind,
            material.Opacity.Value
        );
        Vector4 pixel = actual.ReadFramePixel(Center, Center);
        TestContext.Out.WriteLine($"Half color: pixel {pixel}, expected {expected}");
        Assert.Multiple(() =>
        {
            Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(unrefracted, refracted), Is.GreaterThan(0.01f));
        });
    }

    [Test]
    public void Far_refracting_glass_seen_through_near_glass_is_captured_again()
    {
        var camera = CreateCamera();
        var card = CreateCard(CreateRampMap("far-near-ramp.png"), width: 8f, height: 8f, z: 3.5f);
        var farMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.Red },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 2f },
        };
        var farPane = CreatePane(farMaterial);
        farPane.Position.Value = new Vector3(0, 0, 1.5f);
        var nearMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 1.2f },
        };
        Plane3D nearPane = CreatePane(nearMaterial, rotation: new Vector3(60, 0, 0));
        Matrix4x4 nearWorld = PlaneWorld(nearPane);
        Rendered farReference = Render(camera, [card, farPane], [], s_background);
        Rendered withoutFar = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, farPane, nearPane], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 nearNormal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), nearWorld));
        Refraction refraction = ComputeRefraction(
            Vector3.Zero,
            nearNormal,
            camera.Position.Value,
            view,
            projection,
            1.2f,
            1.5f,
            1f,
            uv0
        );
        Vector4 behindWithFar = SampleBilinear(
            farReference.Pixels,
            farReference.Width,
            farReference.Height,
            refraction.Uv1
        );
        Vector4 behindWithoutFar = SampleBilinear(
            withoutFar.Pixels,
            withoutFar.Width,
            withoutFar.Height,
            refraction.Uv1
        );
        Vector4 expected = CompositeSurfaceOnly(
            nearMaterial,
            nearNormal,
            Vector3.Zero,
            camera.Position.Value,
            behindWithFar,
            nearMaterial.Opacity.Value
        );
        Vector4 pixel = actual.ReadFramePixel(Center, Center);
        TestContext.Out.WriteLine(
            $"Far/near glass: capture count {actual.CaptureCount}, pixel {pixel}, expected {expected}, "
                + $"without far {behindWithoutFar}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(actual.CaptureCount, Is.EqualTo(2));
            Assert.That(
                Vector4.Distance(pixel, expected),
                Is.LessThan(0.02f),
                "Near glass refracts the captured far glass."
            );
            Assert.That(
                Vector4.Distance(behindWithFar, behindWithoutFar),
                Is.GreaterThan(0.03f),
                "The far glass must change what is seen through the near glass."
            );
        });
    }

    [Test]
    public void Capture_counts_follow_refracting_objects_and_multi_part_models()
    {
        var camera = CreateCamera();
        TransparentMaterial Glass() =>
            new()
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0.5f },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = 0f },
                Thickness = { Value = 1f },
            };

        var three = new List<Object3D>
        {
            CreatePane(Glass(), position: new Vector3(-0.9f, 0, 0)),
            CreatePane(Glass(), position: new Vector3(0, 0, 1f)),
            CreatePane(Glass(), position: new Vector3(0.9f, 0, 0)),
        };
        Rendered threeRendered = Render(camera, three, [], s_background);
        Assert.Multiple(() =>
        {
            Assert.That(threeRendered.EntryCount, Is.EqualTo(3));
            Assert.That(threeRendered.CaptureCount, Is.EqualTo(3), "Three refracting objects capture three times.");
        });

        var extrusion = new Extrusion3D { Depth = { Value = 10f }, Material = { Value = Glass() } };
        extrusion.Children.Add(
            new RectShape
            {
                Width = { Value = 70f },
                Height = { Value = 70f },
                Fill = { Value = Brushes.Red },
                Transform = { Value = new TranslateTransform(29.5f, 29.5f) },
            }
        );
        Rendered extrusionRendered = Render(camera, [extrusion], [], s_background);
        Assert.Multiple(() =>
        {
            Assert.That(extrusionRendered.EntryCount, Is.EqualTo(2), "The model draws two glass parts.");
            Assert.That(extrusionRendered.CaptureCount, Is.EqualTo(1), "All parts of one model share one capture.");
        });

        TransparentMaterial roughSides = Glass();
        roughSides.Roughness.Value = 0.8f;
        extrusion.SideMaterial.Value = roughSides;
        Rendered roughSidesRendered = Render(camera, [extrusion], [], s_background);
        Assert.Multiple(() =>
        {
            Assert.That(roughSidesRendered.EntryCount, Is.EqualTo(2));
            Assert.That(
                roughSidesRendered.CaptureCount,
                Is.EqualTo(1),
                "A rough part after a smooth one blurs the same capture, which does not show the smooth part."
            );
        });

        var nonRefractingMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0.1f },
            Thickness = { Value = 0f },
        };
        Rendered nonRefracting = Render(camera, [CreatePane(nonRefractingMaterial)], [], s_background);
        Assert.That(nonRefracting.CaptureCount, Is.EqualTo(0), "A material without thickness does not capture.");
    }

    [Test]
    public void Unlit_card_behind_glass_is_refracted()
    {
        var camera = CreateCamera();
        var card = CreateCard(CreateRampMap("card-refract-ramp.png"), width: 8f, height: 8f, z: 3f);
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 1.2f },
        };
        Plane3D pane = CreatePane(material, rotation: new Vector3(90, 30, 0));
        Matrix4x4 world = PlaneWorld(pane);
        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Refraction refraction = ComputeRefraction(
            Vector3.Zero,
            normal,
            camera.Position.Value,
            view,
            projection,
            1.2f,
            1.5f,
            1f,
            uv0
        );
        Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
        Vector4 expected = CompositeSurfaceOnly(
            material,
            normal,
            Vector3.Zero,
            camera.Position.Value,
            behind,
            material.Opacity.Value
        );
        Vector4 pixel = actual.ReadFramePixel(Center, Center);
        Vector4 unrefracted = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        TestContext.Out.WriteLine($"Card through glass: pixel {pixel}, expected {expected}, plain {unrefracted}");
        Assert.Multiple(() =>
        {
            Assert.That(actual.CaptureCount, Is.EqualTo(1));
            Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(pixel, unrefracted), Is.GreaterThan(0.02f));
        });
    }

    [Test]
    public void Opaque_object_in_front_of_the_glass_does_not_bleed_into_it()
    {
        var camera = CreateCamera();
        Color background = Color.FromRgb(30, 160, 70);
        Color ambientColor = Colors.White;
        const float ambientIntensity = 1f;
        const float thickness = 2f;
        var glassMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = thickness },
        };
        Plane3D pane = CreatePane(glassMaterial, rotation: new Vector3(60, 0, 0));
        Matrix4x4 world = PlaneWorld(pane);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Refraction refraction = ComputeRefraction(
            Vector3.Zero,
            normal,
            camera.Position.Value,
            view,
            projection,
            thickness,
            1.5f,
            1f,
            uv0
        );
        Vector3 spherePosition = WorldPointOnRayAtZ(view, projection, refraction.Uv1, -1f);
        var occluder = new Sphere3D
        {
            Radius = { Value = 0.08f },
            Position = { Value = spherePosition },
            Material =
            {
                Value = new PBRMaterial { Albedo = { Value = Colors.Red }, Roughness = { Value = 0.8f } },
            },
        };
        Rendered reference = Render(camera, [occluder], [], background, ambientColor, ambientIntensity);
        Rendered actual = Render(camera, [occluder, pane], [], background, ambientColor, ambientIntensity);
        Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        Vector4 expected = CompositeSurfaceOnly(
            glassMaterial,
            normal,
            Vector3.Zero,
            camera.Position.Value,
            behind,
            glassMaterial.Opacity.Value,
            ambientColor,
            ambientIntensity
        );
        Vector4 pixel = actual.ReadFramePixel(Center, Center);
        Vector4 occluderColor = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
        TestContext.Out.WriteLine(
            $"Occluder at {spherePosition}: pixel {pixel}, expected {expected}, occluder color {occluderColor}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(actual.CaptureCount, Is.EqualTo(1));
            Assert.That(
                Vector4.Distance(pixel, expected),
                Is.LessThan(0.02f),
                "Near opaque objects fall back to the unrefracted background."
            );
            Assert.That(
                Vector4.Distance(behind, occluderColor),
                Is.GreaterThan(0.1f),
                "The refracted position must look at the opaque object."
            );
        });
    }

    [TestCase(129)]
    [TestCase(258)]
    public void Roughness_blurs_an_edge_through_the_glass_and_scales_with_the_image(int size)
    {
        var camera = CreateCamera();
        ImageTextureSource edgeMap = CreateMap($"edge-{size}.png", 128, 1, (x, _) =>
            x < 64 ? ((byte)255, (byte)0, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)255, (byte)255)
        );
        var card = CreateCard(edgeMap, width: 8f, height: 8f, z: 3f);
        float MeasureWidth(float roughness)
        {
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0f },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = roughness },
                Thickness = { Value = 10f },
            };
            Rendered rendered = Render(
                camera,
                [card, CreatePane(material)],
                [],
                s_background,
                width: size,
                height: size
            );
            int xStart = (int)(size * 0.28f);
            int xEnd = (int)(size * 0.72f);
            int yStart = (int)(size * 0.35f);
            int yEnd = (int)(size * 0.65f);
            int mixedTotal = 0;
            int rows = 0;
            for (int y = yStart; y < yEnd; y++)
            {
                int mixed = 0;
                for (int x = xStart; x < xEnd; x++)
                {
                    Vector4 pixel = rendered.ReadFramePixel(x, y);
                    if (pixel.X > 0.02f && pixel.Z > 0.02f)
                        mixed++;
                }
                mixedTotal += mixed;
                rows++;
            }
            return mixedTotal / (float)rows / size;
        }

        float sharp = MeasureWidth(0.05f);
        float blurred = MeasureWidth(0.5f);
        TestContext.Out.WriteLine($"Size {size}: sharp relative {sharp}, blurred relative {blurred}");
        Assert.Multiple(() =>
        {
            Assert.That(blurred, Is.GreaterThan(sharp * 3f), "Higher roughness blurs the edge more.");
            Assert.That(blurred, Is.GreaterThan(0.08f), "The rough edge is visibly blurred.");
            Assert.That(blurred, Is.LessThan(0.35f));
        });
        TestContext.Out.WriteLine($"BLUR_RATIO_{size}={blurred}");
    }

    [Test]
    public void Rough_glass_blurs_a_fine_pattern_without_grain()
    {
        const int size = 256;
        var camera = CreateCamera();
        ImageTextureSource checker = CreateMap("fine-checker.png", 128, 128, (x, y) =>
            ((x / 4) + (y / 4)) % 2 == 0
                ? ((byte)255, (byte)255, (byte)255, (byte)255)
                : ((byte)0, (byte)0, (byte)0, (byte)255)
        );
        var card = CreateCard(checker, width: 8f, height: 8f, z: 3f);
        Plane3D pane = CreatePane(
            new TransparentMaterial
            {
                Opacity = { Value = 0f },
                Roughness = { Value = 1f },
                Thickness = { Value = 4f },
            }
        );

        Rendered rendered = Render(camera, [card, pane], [], s_background, width: size, height: size);
        float sum = 0f;
        int count = 0;
        for (int y = (size / 2) - 24; y < (size / 2) + 24; y++)
        for (int x = (size / 2) - 24; x < (size / 2) + 24; x++)
        {
            sum += MathF.Abs(
                ReadFinalPixel(rendered.Pixels, size, x, y).X - ReadFinalPixel(rendered.Pixels, size, x + 1, y).X
            );
            count++;
        }

        float grain = sum / count;
        TestContext.Out.WriteLine($"Mean step between neighbors: {grain}");
        Assert.That(grain, Is.LessThan(0.004f));
    }

    [TestCase(0f, 1)]
    [TestCase(0f, 4)]
    [TestCase(0.2f, 4)]
    [TestCase(1f, 1)]
    [TestCase(1f, 4)]
    public void Opaque_object_in_front_of_glass_leaves_no_red_around_it(float roughness, int samples)
    {
        const int size = 512;
        var camera = CreateCamera();
        Plane3D card = CreateCard(
            CreateMap("plain.png", 4, 4, (_, _) => (40, 120, 200, 255)),
            width: 12f,
            height: 12f,
            z: 3f
        );
        Plane3D pane = CreatePane(
            new TransparentMaterial
            {
                Opacity = { Value = 0f },
                Roughness = { Value = roughness },
                Thickness = { Value = 4f },
            },
            rotation: new Vector3(70, 0, 0)
        );
        var cube = new Cube3D
        {
            Width = { Value = 0.4f },
            Height = { Value = 0.4f },
            Depth = { Value = 0.1f },
            Position = { Value = new Vector3(0, 0, -1.5f) },
            Material = { Value = new PBRMaterial { Albedo = { Value = Colors.Red } } },
        };

        Rendered empty = RenderScene([card]);
        Rendered cubeOnly = RenderScene([card, cube]);
        Rendered paneOnly = RenderScene([card, pane]);
        Rendered both = RenderScene([card, cube, pane]);

        float largest = 0f;
        int covered = 0;
        for (int y = 1; y < size - 1; y++)
        for (int x = 1; x < size - 1; x++)
        {
            if (IsCube(x - 1, y) || IsCube(x + 1, y) || IsCube(x, y - 1) || IsCube(x, y + 1) || IsCube(x, y))
                covered++;
            else
                largest = MathF.Max(largest, Red(both, x, y) - Red(paneOnly, x, y));
        }

        TestContext.Out.WriteLine(
            $"Roughness {roughness}, {samples} samples: {covered} pixels of the cube, red {largest}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(covered, Is.InRange(1000, size * size / 10));
            // Filtering lets single samples of a blur read half a pixel into the cube.
            Assert.That(largest, Is.LessThan(roughness > 0f ? 0.04f : 0.02f));
        });

        Rendered RenderScene(IReadOnlyList<Object3D> objects) =>
            Render(
                camera,
                objects,
                [],
                s_background,
                Colors.White,
                1f,
                sampleCount: samples,
                width: size,
                height: size
            );

        static float Red(Rendered rendered, int x, int y) => ReadFinalPixel(rendered.Pixels, size, x, y).X;

        bool IsCube(int x, int y) => MathF.Abs(Red(cubeOnly, x, y) - Red(empty, x, y)) > 0.001f;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Rough_glass_looks_the_same_next_to_smooth_glass(bool smoothFirst)
    {
        var camera = CreateCamera();
        ImageTextureSource checker = CreateMap("shared-checker.png", 128, 128, (x, y) =>
            ((x / 8) + (y / 8)) % 2 == 0
                ? ((byte)255, (byte)255, (byte)255, (byte)255)
                : ((byte)0, (byte)0, (byte)0, (byte)255)
        );
        var card = CreateCard(checker, width: 8f, height: 8f, z: 3f);
        TransparentMaterial Glass(float roughness) =>
            new()
            {
                Opacity = { Value = 0f },
                Roughness = { Value = roughness },
                Thickness = { Value = 1f },
            };
        Plane3D Rough() => CreatePane(Glass(0.9f), scale: new Vector3(0.4f), position: new Vector3(-0.5f, 0, 0));
        Plane3D smooth = CreatePane(
            Glass(0.05f),
            scale: new Vector3(0.4f),
            position: new Vector3(0.5f, 0, smoothFirst ? 0.3f : -0.3f)
        );

        Rendered alone = Render(camera, [card, Rough()], [], s_background);
        Rendered together = Render(camera, [card, Rough(), smooth], [], s_background);
        Assert.Multiple(() =>
        {
            Assert.That(together.CaptureCount, Is.EqualTo(2));
            Assert.That(
                Vector4.Distance(
                    alone.ReadFramePixel(RoughX(alone), Center),
                    together.ReadFramePixel(RoughX(together), Center)
                ),
                Is.LessThan(0.001f)
            );
        });

        static int RoughX(Rendered rendered)
        {
            Vector2 uv = ScreenUv(new Vector3(-0.5f, 0, 0), rendered.View, rendered.Projection);
            return (int)(uv.X * rendered.Width);
        }
    }

    [Test]
    public void Blurred_edge_width_is_the_same_relative_to_the_image_at_two_render_sizes()
    {
        float Measure(int size)
        {
            var camera = CreateCamera();
            ImageTextureSource edgeMap = CreateMap($"same-edge-{size}.png", 128, 1, (x, _) =>
                x < 64 ? ((byte)255, (byte)0, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)255, (byte)255)
            );
            var card = CreateCard(edgeMap, width: 8f, height: 8f, z: 3f);
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0f },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = 0.5f },
                Thickness = { Value = 10f },
            };
            Rendered rendered = Render(
                camera,
                [card, CreatePane(material)],
                [],
                s_background,
                width: size,
                height: size
            );
            int xStart = (int)(size * 0.28f);
            int xEnd = (int)(size * 0.72f);
            int yStart = (int)(size * 0.35f);
            int yEnd = (int)(size * 0.65f);
            int mixedTotal = 0;
            int rows = 0;
            for (int y = yStart; y < yEnd; y++)
            {
                for (int x = xStart; x < xEnd; x++)
                {
                    Vector4 pixel = rendered.ReadFramePixel(x, y);
                    if (pixel.X > 0.02f && pixel.Z > 0.02f)
                        mixedTotal++;
                }
                rows++;
            }
            return mixedTotal / (float)rows / size;
        }

        float small = Measure(129);
        float large = Measure(258);
        TestContext.Out.WriteLine($"Relative blur width: 129 -> {small}, 258 -> {large}");
        Assert.That(
            MathF.Abs(small - large),
            Is.LessThan(0.04f),
            "The blur width relative to the image is the same at both render sizes."
        );
    }

    [TestCase(false, 1)]
    [TestCase(false, 4)]
    [TestCase(true, 1)]
    [TestCase(true, 4)]
    public void Double_sided_refracts_from_the_front_and_back_with_one_and_four_samples(bool doubleSided, int samples)
    {
        foreach (bool back in new[] { false, true })
        {
            var camera = CreateCamera(back);
            var card = CreateCard(
                CreateRampMap($"double-{doubleSided}-{samples}-{back}.png"),
                width: 8f,
                height: 8f,
                z: 3f
            );
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0f },
                DoubleSided = { Value = doubleSided },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = 0f },
                Thickness = { Value = 1.2f },
            };
            Plane3D pane = CreatePane(material, rotation: new Vector3(60, 0, 0));
            Matrix4x4 world = PlaneWorld(pane);
            Rendered reference = Render(camera, [card], [], s_background, sampleCount: samples);
            Rendered actual = Render(camera, [card, pane], [], s_background, sampleCount: samples);
            Vector4 pixel = actual.ReadFramePixel(Center, Center);
            if (back && !doubleSided)
            {
                TestContext.Out.WriteLine(
                    $"Back, one-sided, samples {samples}: capture {actual.CaptureCount}, pixel {pixel}"
                );
                Assert.That(
                    actual.Pixels,
                    Is.EqualTo(reference.Pixels),
                    "A one-sided pane viewed from behind is culled."
                );
                continue;
            }

            (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
            Vector2 uv0 = FramePixelUv(Center, Center);
            Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
            if (back)
                normal = -normal;
            Refraction refraction = ComputeRefraction(
                Vector3.Zero,
                normal,
                camera.Position.Value,
                view,
                projection,
                1.2f,
                1.5f,
                1f,
                uv0
            );
            Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
            Vector4 expected = CompositeSurfaceOnly(
                material,
                normal,
                Vector3.Zero,
                camera.Position.Value,
                behind,
                material.Opacity.Value
            );
            TestContext.Out.WriteLine(
                $"DoubleSided {doubleSided}, samples {samples}, back {back}: pixel {pixel}, expected {expected}, "
                    + $"captures {actual.CaptureCount}"
            );
            Assert.Multiple(() =>
            {
                if (samples == 4)
                    Assert.That(actual.SampleCount, Is.EqualTo(4));
                Assert.That(actual.CaptureCount, Is.EqualTo(1));
                Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(samples == 4 ? 0.03f : 0.02f));
            });
        }
    }

    [TestCase(1)]
    [TestCase(4)]
    public void Double_sided_sphere_shows_its_front_like_a_one_sided_one(int samples)
    {
        var camera = CreateCamera();
        ImageTextureSource picture = CreateMap("double-sided-picture.png", 128, 1, (x, _) =>
            x / 8 % 2 == 0 ? ((byte)255, (byte)0, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)255, (byte)255)
        );
        var card = CreateCard(picture, width: 8f, height: 8f, z: 3f);

        byte[] oneSided = RenderSphere(false).Pixels;
        byte[] doubleSided = RenderSphere(true).Pixels;
        int different = 0;
        for (int y = 0; y < Size; y++)
        for (int x = 0; x < Size; x++)
        {
            if (Vector4.Distance(ReadFinalPixel(oneSided, Size, x, y), ReadFinalPixel(doubleSided, Size, x, y)) > 0.02f)
                different++;
        }

        TestContext.Out.WriteLine($"Different pixels: {different} of {Size * Size}");
        // Where the front ends, samples on the silhouette can belong to either side.
        Assert.That(different, Is.LessThan(Size * Size / 100));

        Rendered RenderSphere(bool isDoubleSided)
        {
            var sphere = new Sphere3D
            {
                Radius = { Value = 1f },
                Segments = { Value = 48 },
                Rings = { Value = 24 },
                Material =
                {
                    Value = new TransparentMaterial
                    {
                        Opacity = { Value = 0.2f },
                        Roughness = { Value = 0.1f },
                        Thickness = { Value = 4f },
                        DoubleSided = { Value = isDoubleSided },
                    },
                },
            };
            return Render(camera, [card, sphere], [], s_background, ambientIntensity: 0.5f, sampleCount: samples);
        }
    }

    [Test]
    public void Switching_one_material_between_thickness_zero_and_above_matches_fresh_materials()
    {
        (float Thickness, bool DoubleSided)[] frames =
        [
            (0f, false),
            (4f, false),
            (4f, true),
            (0f, true),
            (4f, false),
            (0f, false),
            (4f, true),
        ];
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);
            using var cameraResource = (Camera3D.Resource)CreateCamera().ToResource(composition);
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0.5f },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = 0.1f },
                Thickness = { Value = 0f },
            };
            using var sharedMaterialResource = (TransparentMaterial.Resource)material.ToResource(composition);
            using var sharedPane = CreatePaneResource(composition, sharedMaterialResource);
            foreach ((float thickness, bool doubleSided) in frames)
            {
                material.Thickness.Value = thickness;
                material.DoubleSided.Value = doubleSided;
                bool changed = false;
                sharedMaterialResource.Reconcile(material, composition, ref changed);
                renderer.Render(composition, cameraResource, [sharedPane], [], s_background, Colors.White, 1f);
                byte[] actual = renderer.DownloadPixels();
                int captures = renderer.BackgroundCaptureCount;

                var freshMaterial = new TransparentMaterial
                {
                    Color = { Value = Colors.White },
                    Opacity = { Value = 0.5f },
                    IndexOfRefraction = { Value = 1.5f },
                    Roughness = { Value = 0.1f },
                    Thickness = { Value = thickness },
                    DoubleSided = { Value = doubleSided },
                };
                using var freshMaterialResource = (TransparentMaterial.Resource)freshMaterial.ToResource(composition);
                using var freshPane = CreatePaneResource(composition, freshMaterialResource);
                renderer.Render(composition, cameraResource, [freshPane], [], s_background, Colors.White, 1f);
                byte[] expected = renderer.DownloadPixels();

                Assert.Multiple(() =>
                {
                    Assert.That(
                        actual,
                        Is.EqualTo(expected),
                        $"Frame thickness={thickness}, doubleSided={doubleSided} matches a fresh material."
                    );
                    Assert.That(captures, Is.EqualTo(thickness > 0f ? 1 : 0));
                });
            }
        });
    }

    [Test]
    public void Thickness_survives_scene_save_and_load()
    {
        var material = new TransparentMaterial { Thickness = { Value = 12.5f }, IndexOfRefraction = { Value = 1.7f } };
        var scene = new Scene3D { Objects = { new Cube3D { Material = { Value = material } } } };
        JsonObject saved = CoreSerializer.SerializeToJsonObject(scene);
        var restored = (Scene3D)CoreSerializer.DeserializeFromJsonObject(saved, typeof(Scene3D));
        var restoredCube = (Cube3D)restored.Objects[0];
        var restoredMaterial = (TransparentMaterial)restoredCube.Material.Value!;
        TestContext.Out.WriteLine($"Restored thickness {restoredMaterial.Thickness.Value}");
        Assert.Multiple(() =>
        {
            Assert.That(restoredMaterial.Thickness.Value, Is.EqualTo(12.5f));
            Assert.That(restoredMaterial.IndexOfRefraction.Value, Is.EqualTo(1.7f));
        });
    }

    private static Vector4 CompositeSurfaceOnly(
        TransparentMaterial material,
        Vector3 normal,
        Vector3 fragWorldPos,
        Vector3 cameraPosition,
        Vector4 behind,
        float opacity,
        Color? ambientColor = null,
        float ambientIntensity = 0f
    )
    {
        Vector4 baseColor = material.Color.Value.ToLinearPremultiplied();
        float f0 = TransparentMaterialTests.FresnelF0(material.IndexOfRefraction.Value);
        Vector3 view = Vector3.Normalize(cameraPosition - fragWorldPos);
        float nDotV = MathF.Max(Vector3.Dot(normal, view), 0f);
        float fresnel = f0 + (1f - f0) * MathF.Pow(1f - nDotV, 5f);
        float coverage = opacity + (1f - opacity) * (fresnel * 0.5f);
        float alpha = coverage * baseColor.W;
        Vector3 ambient =
            baseColor.AsVector3()
            * ((ambientColor ?? Colors.White).ToLinearPremultiplied().AsVector3() * ambientIntensity);
        Vector3 surface = ambient * coverage;
        return new Vector4(
            surface.X + (behind.X * (1f - alpha)),
            surface.Y + (behind.Y * (1f - alpha)),
            surface.Z + (behind.Z * (1f - alpha)),
            alpha + behind.W * (1f - alpha)
        );
    }

    private static (Vector3 Origin, Vector3 Direction) PixelRay(
        Matrix4x4 view,
        Matrix4x4 projection,
        Vector2 framebufferUv
    )
    {
        if (!Matrix4x4.Invert(view * projection, out Matrix4x4 inverse))
            throw new InvalidOperationException("The camera matrix is not invertible.");

        static Vector3 Unproject(Vector2 uv, float ndcZ, Matrix4x4 inverseViewProjection)
        {
            Vector4 homogeneous = Vector4.Transform(
                new Vector4((uv.X * 2f) - 1f, (uv.Y * 2f) - 1f, ndcZ, 1f),
                inverseViewProjection
            );
            return new Vector3(homogeneous.X, homogeneous.Y, homogeneous.Z) / homogeneous.W;
        }

        Vector3 near = Unproject(framebufferUv, 0f, inverse);
        Vector3 far = Unproject(framebufferUv, 1f, inverse);
        return (near, Vector3.Normalize(far - near));
    }

    private static (Vector3 Position, Vector3 Normal) IntersectSphereFront(
        Camera3D camera,
        Matrix4x4 view,
        Matrix4x4 projection,
        Vector3 center,
        float radius,
        Vector2 uv
    )
    {
        _ = camera;
        (Vector3 origin, Vector3 direction) = PixelRay(view, projection, uv);
        Vector3 toOrigin = origin - center;
        float b = Vector3.Dot(toOrigin, direction);
        float c = Vector3.Dot(toOrigin, toOrigin) - (radius * radius);
        float discriminant = (b * b) - c;
        if (discriminant < 0f)
            throw new InvalidOperationException("The pixel does not hit the sphere.");
        float t = -b - MathF.Sqrt(discriminant);
        if (t < 0f)
            t = -b + MathF.Sqrt(discriminant);
        Vector3 position = origin + (direction * t);
        return (position, Vector3.Normalize(position - center));
    }

    private static Vector3 WorldPointOnRayAtZ(Matrix4x4 view, Matrix4x4 projection, Vector2 uv, float worldZ)
    {
        (Vector3 origin, Vector3 direction) = PixelRay(view, projection, uv);
        float t = (worldZ - origin.Z) / direction.Z;
        return origin + (direction * t);
    }

    private static Object3D.Resource CreatePaneResource(CompositionContext composition, Material3D.Resource material)
    {
        var pane = new Plane3D
        {
            Width = { Value = 2f },
            Height = { Value = 2f },
            Rotation = { Value = new Vector3(60, 0, 0) },
        };
        var resource = (Object3D.Resource)pane.ToResource(composition);
        resource.Material = material;
        return resource;
    }

    private static Refraction ComputeRefraction(
        Vector3 fragWorldPos,
        Vector3 normal,
        Vector3 cameraPosition,
        Matrix4x4 view,
        Matrix4x4 projection,
        float thickness,
        float ior,
        float scale,
        Vector2 uv0
    )
    {
        Vector3 N = Vector3.Normalize(normal);
        Vector3 V =
            projection.M44 == 1f
                ? Vector3.Normalize(new Vector3(view.M13, view.M23, view.M33))
                : Vector3.Normalize(cameraPosition - fragWorldPos);
        float eta = 1f / ior;
        float nDotI = Vector3.Dot(N, -V);
        float k = 1f - (eta * eta * (1f - (nDotI * nDotI)));
        Vector3 T = k < 0f ? Vector3.Zero : (eta * -V) - ((eta * nDotI) + MathF.Sqrt(k)) * N;
        float d = thickness * scale;
        Vector3 exit = fragWorldPos + (T * d);

        Vector4 viewFrom = Vector4.Transform(new Vector4(fragWorldPos, 1f), view);
        Vector4 viewTo = Vector4.Transform(new Vector4(exit, 1f), view);
        Vector2 uv1 = uv0;
        if (viewTo.Z < 0f)
        {
            Vector2 screenFrom = ScreenUv(fragWorldPos, view, projection);
            Vector2 screenTo = ScreenUv(exit, view, projection);
            uv1 = Vector2.Clamp(uv0 + (screenTo - screenFrom), Vector2.Zero, Vector2.One);
        }

        return new Refraction(T, exit, uv1);
    }

    private static Vector2 ScreenUv(Vector3 world, Matrix4x4 view, Matrix4x4 projection)
    {
        Vector4 clip = Vector4.Transform(new Vector4(world, 1f), view * projection);
        return new Vector2(((clip.X / clip.W) * 0.5f) + 0.5f, ((clip.Y / clip.W) * 0.5f) + 0.5f);
    }

    private readonly record struct Refraction(Vector3 Direction, Vector3 Exit, Vector2 Uv1);

    private sealed record Rendered(
        byte[] Pixels,
        Matrix4x4 View,
        Matrix4x4 Projection,
        int SampleCount,
        int CaptureCount,
        int EntryCount,
        int Width,
        int Height
    )
    {
        public Vector4 ReadFramePixel(int frameX, int frameY) =>
            ReadFinalPixel(Pixels, Width, frameX, Height - 1 - frameY);
    }

    private static Vector4 ReadFinalPixel(byte[] pixels, int width, int x, int y)
    {
        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int i = ((y * width) + x) * 4;
        return new Vector4((float)values[i], (float)values[i + 1], (float)values[i + 2], (float)values[i + 3]);
    }

    private static Vector4 SampleBilinear(byte[] finalPixels, int width, int height, Vector2 framebufferUv)
    {
        float x = (framebufferUv.X * width) - 0.5f;
        float y = ((1f - framebufferUv.Y) * height) - 0.5f;
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        float tx = x - x0;
        float ty = y - y0;
        Vector4 s00 = ReadFinalPixel(finalPixels, width, Math.Clamp(x0, 0, width - 1), Math.Clamp(y0, 0, height - 1));
        Vector4 s10 = ReadFinalPixel(
            finalPixels,
            width,
            Math.Clamp(x0 + 1, 0, width - 1),
            Math.Clamp(y0, 0, height - 1)
        );
        Vector4 s01 = ReadFinalPixel(
            finalPixels,
            width,
            Math.Clamp(x0, 0, width - 1),
            Math.Clamp(y0 + 1, 0, height - 1)
        );
        Vector4 s11 = ReadFinalPixel(
            finalPixels,
            width,
            Math.Clamp(x0 + 1, 0, width - 1),
            Math.Clamp(y0 + 1, 0, height - 1)
        );
        Vector4 top = Vector4.Lerp(s00, s10, tx);
        Vector4 bottom = Vector4.Lerp(s01, s11, tx);
        return Vector4.Lerp(top, bottom, ty);
    }

    private Rendered Render(
        Camera3D cameraModel,
        IReadOnlyList<Object3D> objects,
        IReadOnlyList<Light3D> lights,
        Color background,
        Color? ambientColor = null,
        float ambientIntensity = 0f,
        Skybox3D? skybox = null,
        int sampleCount = 1,
        int width = Size,
        int height = Size
    )
    {
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context, sampleCount);
            renderer.Initialize(width, height);
            var composition = new CompositionContext(MediaTime.Zero);
            using var cameraResource = (Camera3D.Resource)cameraModel.ToResource(composition);
            var objectResources = new List<Object3D.Resource>();
            var lightResources = new List<Light3D.Resource>();
            Skybox3D.Resource? skyboxResource = null;
            try
            {
                foreach (Object3D obj in objects)
                {
                    var resource = (Object3D.Resource)obj.ToResource(composition);
                    resource.UpdateLayout(new Size(width, height), 1f);
                    objectResources.Add(resource);
                }
                foreach (Light3D light in lights)
                    lightResources.Add((Light3D.Resource)light.ToResource(composition));
                if (skybox is not null)
                    skyboxResource = (Skybox3D.Resource)skybox.ToResource(composition);

                if (skyboxResource is null)
                {
                    renderer.Render(
                        composition,
                        cameraResource,
                        objectResources,
                        lightResources,
                        background,
                        ambientColor ?? Colors.White,
                        ambientIntensity
                    );
                }
                else
                {
                    renderer.Render(
                        composition,
                        cameraResource,
                        objectResources,
                        lightResources,
                        background,
                        ambientColor ?? Colors.White,
                        ambientIntensity,
                        gizmoTarget: null,
                        gizmoMode: GizmoMode.None,
                        skybox: skyboxResource
                    );
                }

                byte[] pixels = renderer.DownloadPixels();
                return new Rendered(
                    pixels,
                    cameraResource.GetViewMatrix(),
                    cameraResource.GetProjectionMatrix((float)width / height),
                    renderer.SampleCount,
                    renderer.BackgroundCaptureCount,
                    renderer.TransparentEntryCount,
                    width,
                    height
                );
            }
            finally
            {
                foreach (Object3D.Resource resource in objectResources)
                    resource.Dispose();
                foreach (Light3D.Resource resource in lightResources)
                    resource.Dispose();
                skyboxResource?.Dispose();
            }
        });
    }

    private static Vector2 FramePixelUv(int frameX, int frameY) => new((frameX + 0.5f) / Size, (frameY + 0.5f) / Size);

    private static (Matrix4x4 View, Matrix4x4 Projection) CameraMatrices(Camera3D camera)
    {
        var composition = new CompositionContext(MediaTime.Zero);
        using var resource = (Camera3D.Resource)camera.ToResource(composition);
        return (resource.GetViewMatrix(), resource.GetProjectionMatrix(1f));
    }

    private static PerspectiveCamera CreateCamera(bool back = false) =>
        new()
        {
            Position = { Value = new Vector3(0, 0, back ? CameraDistance : -CameraDistance) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 45f },
            NearPlane = { Value = 0.1f },
            FarPlane = { Value = 100f },
        };

    private static OrthographicCamera CreateOrthographicCamera() =>
        new()
        {
            Position = { Value = new Vector3(0, 0, -CameraDistance) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            Width = { Value = 4f },
            NearPlane = { Value = 0.1f },
            FarPlane = { Value = 100f },
        };

    private static Plane3D CreatePane(
        TransparentMaterial material,
        Vector3? rotation = null,
        Vector3? scale = null,
        Vector3? position = null
    ) =>
        new()
        {
            Width = { Value = 2f },
            Height = { Value = 2f },
            Position = { Value = position ?? Vector3.Zero },
            Rotation = { Value = rotation ?? new Vector3(90, 0, 0) },
            Scale = { Value = scale ?? Vector3.One },
            Material = { Value = material },
        };

    private static Plane3D CreateCard(ImageTextureSource map, float width, float height, float z) =>
        new()
        {
            Width = { Value = width },
            Height = { Value = height },
            Position = { Value = new Vector3(0, 0, z) },
            Rotation = { Value = new Vector3(90, 0, 0) },
            Material =
            {
                Value = new UnlitMaterial
                {
                    Color = { Value = Colors.White },
                    ColorMap = { Value = map },
                    AlphaMode = { Value = AlphaMode.Opaque },
                },
            },
        };

    private static Matrix4x4 PlaneWorld(Plane3D pane)
    {
        const float toRadians = MathF.PI / 180f;
        Matrix4x4 scale = Matrix4x4.CreateScale(pane.Scale.Value);
        Matrix4x4 rotation = Matrix4x4.CreateFromYawPitchRoll(
            pane.Rotation.Value.Y * toRadians,
            pane.Rotation.Value.X * toRadians,
            pane.Rotation.Value.Z * toRadians
        );
        Matrix4x4 translation = Matrix4x4.CreateTranslation(pane.Position.Value);
        return scale * rotation * translation;
    }

    private ImageTextureSource CreateMap(
        string name,
        int width,
        int height,
        Func<int, int, (byte R, byte G, byte B, byte A)> pixelAt
    )
    {
        string path = Path.Combine(_directory.FullName, name);
        using (var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
        {
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    var p = pixelAt(x, y);
                    bitmap.SetPixel(x, y, new SKColor(p.R, p.G, p.B, p.A));
                }
            }
            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        var image = new ImageSource();
        image.ReadFrom(new Uri(path));
        return new ImageTextureSource { Source = { Value = image } };
    }

    private ImageTextureSource CreateRampMap(string name) =>
        CreateMap(name, 128, 128, (x, y) => ((byte)(x * 255 / 127), (byte)(y * 255 / 127), (byte)128, (byte)255));
}
