using System.Globalization;
using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Media;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class Scene3DGoldenTests
{
    private const int RenderWidth = 256;
    private const int RenderHeight = 144;
    private const string UpdateVariable = "BEUTL_UPDATE_3D_GOLDENS";
    private const string UpdateCommand =
        "BEUTL_UPDATE_3D_GOLDENS=1 dotnet test tests/Beutl.Graphics3DTests/Beutl.Graphics3DTests.csproj -f net11.0 "
        + "--filter \"FullyQualifiedName~Scene3DGoldenTests\"";

    [TestCase("pbr-materials")]
    [TestCase("directional-shadow")]
    [TestCase("point-shadow")]
    [TestCase("spot-shadow")]
    [TestCase("skybox")]
    [TestCase("environment-lighting")]
    [TestCase("transparency")]
    [TestCase("primitives")]
    [TestCase("extrusion")]
    [TestCase("primitives-no-msaa")]
    [TestCase("depth-of-field")]
    public void SceneMatchesGoldenImage(string sceneName)
    {
        GpuTestEnvironment.EnsureAvailable();
        Scene3D scene = CreateScene(sceneName);
        (LinearImage actual, string deviceName) = RenderScene(scene);

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            GoldenImage.EnsureNotClipped(sceneName, actual);
            string sourcePath = Path.Combine(
                FindRepositoryRoot(),
                "tests",
                "Beutl.Graphics3DTests",
                "Golden",
                "Images",
                sceneName + ".png"
            );
            GoldenImage.SavePng(sourcePath, actual);
            Assert.Pass($"Wrote {sourcePath}. Review the generated picture and commit it with the change.");
        }

        string expectedPath = Path.Combine(AppContext.BaseDirectory, "Golden", "Images", sceneName + ".png");
        if (!File.Exists(expectedPath))
        {
            string actualPath = WriteActualAttachment(sceneName, actual);
            Assert.Fail(
                $"Golden image '{sceneName}' is missing at '{expectedPath}' on device '{deviceName}'. "
                    + $"The rendered picture was written to {actualPath}.\n"
                    + $"If this scene is new or intended, regenerate and commit it with:\n  {UpdateCommand}"
            );
        }

        LinearImage expected = GoldenImage.LoadPng(expectedPath);
        if (expected.Width != actual.Width || expected.Height != actual.Height)
        {
            string actualPath = WriteActualAttachment(sceneName, actual);
            Assert.Fail(
                $"Golden image '{sceneName}' has size {expected.Width}x{expected.Height}, but the scene rendered "
                    + $"{actual.Width}x{actual.Height} on device '{deviceName}'. The rendered picture was written to {actualPath}.\n"
                    + $"If the size change is intended, regenerate and commit it with:\n  {UpdateCommand}"
            );
        }

        GoldenComparison comparison = GoldenImage.Compare(expected, actual);
        TestContext.WriteLine(
            FormattableString.Invariant(
                $"{sceneName}: MeanError={comparison.MeanError:F6} (limit {GoldenImage.MaxMeanError:F4}), OutlierRatio={comparison.OutlierRatio:F6} (limit {GoldenImage.MaxOutlierRatio:F4}), MaxDifference={comparison.MaxDifference:F6} at ({comparison.MaxX},{comparison.MaxY}), Device={deviceName}"
            )
        );
        if (comparison.Passes)
            return;

        string failuresDirectory = Path.Combine(TestContext.CurrentContext.WorkDirectory, "golden-failures");
        Directory.CreateDirectory(failuresDirectory);
        string actualImagePath = Path.Combine(failuresDirectory, sceneName + ".actual.png");
        string differenceImagePath = Path.Combine(failuresDirectory, sceneName + ".diff.png");
        GoldenImage.SavePng(actualImagePath, actual);
        GoldenImage.SavePng(differenceImagePath, GoldenImage.CreateDifferenceImage(expected, actual));
        TestContext.AddTestAttachment(actualImagePath, $"{sceneName} actual");
        TestContext.AddTestAttachment(differenceImagePath, $"{sceneName} difference x8");
        Assert.Fail(
            FormattableString.Invariant(
                $"""
                Golden image mismatch for scene '{sceneName}' on device '{deviceName}'.
                MeanError = {comparison.MeanError:F6} (limit {GoldenImage.MaxMeanError:F4})
                OutlierRatio = {comparison.OutlierRatio:F6} ({comparison.OutlierCount} of {comparison.PixelCount} pixels above {GoldenImage.OutlierThreshold:F3}; limit {GoldenImage.MaxOutlierRatio:F4})
                Largest difference = {comparison.MaxDifference:F6} at pixel ({comparison.MaxX}, {comparison.MaxY}), channel {ChannelName(
                    comparison.MaxChannel
                )}
                Outlier bounding box = {comparison.OutlierBounds}
                Failed limits: {comparison.FailureReasons()}
                Actual image: {actualImagePath}
                Difference image (absolute difference x8): {differenceImagePath}
                If the change is intended, regenerate and commit the new picture with:
                  {UpdateCommand}
                """
            )
        );
    }

    private static Scene3D CreateScene(string sceneName) =>
        sceneName switch
        {
            "pbr-materials" => CreatePbrMaterialsScene(),
            "directional-shadow" => CreateShadowScene(CreateDirectionalShadowLight()),
            "point-shadow" => CreateShadowScene(CreatePointShadowLight()),
            "spot-shadow" => CreateShadowScene(CreateSpotShadowLight()),
            "skybox" => CreateSkyboxScene(),
            "environment-lighting" => CreateEnvironmentLightingScene(),
            "transparency" => CreateTransparencyScene(),
            "primitives" => CreatePrimitivesScene(AntiAliasingMode.Msaa4x),
            "extrusion" => CreateExtrusionScene(),
            "primitives-no-msaa" => CreatePrimitivesScene(AntiAliasingMode.Off),
            "depth-of-field" => CreateDepthOfFieldScene(),
            _ => throw new ArgumentOutOfRangeException(nameof(sceneName), sceneName, "Unknown golden scene."),
        };

    private static (LinearImage Image, string DeviceName) RenderScene(Scene3D scene)
    {
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CompositionContext.Default;
            using Scene3D.Resource resource = scene.ToResource(context);
            using var node = new Scene3DRenderNode(resource);
            bool changed = false;
            resource.Reconcile(scene, context, ref changed);
            node.Update(resource);
            var size = new PixelSize((int)resource.RenderWidth, (int)resource.RenderHeight);
            using var renderer = new RenderNodeRenderer(
                node,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = new Rect(0, 0, size.Width, size.Height),
                    OutputScale = 1,
                    MaxWorkingScale = 1,
                    CacheOptions = RenderCacheOptions.Disabled,
                }
            );
            using RenderNodeRasterization raster = renderer.Rasterize();
            Bitmap? bitmap = raster.Bitmap;
            Assert.That(bitmap, Is.Not.Null, "Rasterization produced no bitmap.");
            LinearImage image = ReadLinearImage(bitmap!);
            string deviceName = GraphicsContextFactory.GetSelectedDevice()?.Name ?? "unknown";
            return (image, deviceName);
        });
    }

    private static LinearImage ReadLinearImage(Bitmap bitmap)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        var pixels = new float[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<ushort> row = bitmap.GetRow<ushort>(y);
            for (int x = 0; x < width; x++)
            {
                int source = x * 4;
                int destination = ((y * width) + x) * 4;
                pixels[destination] = (float)BitConverter.UInt16BitsToHalf(row[source]);
                pixels[destination + 1] = (float)BitConverter.UInt16BitsToHalf(row[source + 1]);
                pixels[destination + 2] = (float)BitConverter.UInt16BitsToHalf(row[source + 2]);
                pixels[destination + 3] = (float)BitConverter.UInt16BitsToHalf(row[source + 3]);
            }
        }

        return new LinearImage(width, height, pixels);
    }

    private static Scene3D CreateSceneBase(
        Color background,
        float ambientIntensity,
        Color? ambientColor = null,
        AntiAliasingMode antiAliasing = AntiAliasingMode.Msaa4x
    )
    {
        return new Scene3D
        {
            RenderWidth = { Value = RenderWidth },
            RenderHeight = { Value = RenderHeight },
            BackgroundColor = { Value = background },
            AmbientColor = { Value = ambientColor ?? Colors.White },
            AmbientIntensity = { Value = ambientIntensity },
            AntiAliasing = { Value = antiAliasing },
        };
    }

    private static PerspectiveCamera CreateCamera(Vector3 position, Vector3 target, float fieldOfView)
    {
        return new PerspectiveCamera
        {
            Position = { Value = position },
            Target = { Value = target },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = fieldOfView },
            NearPlane = { Value = 1f },
            FarPlane = { Value = 5000f },
        };
    }

    private static PBRMaterial Pbr(byte red, byte green, byte blue, float roughness = 0.5f, float metallic = 0f)
    {
        return new PBRMaterial
        {
            Albedo = { Value = Color.FromRgb(red, green, blue) },
            Roughness = { Value = roughness },
            Metallic = { Value = metallic },
        };
    }

    private static Scene3D CreatePbrMaterialsScene()
    {
        Scene3D scene = CreateSceneBase(Color.FromRgb(40, 52, 70), ambientIntensity: 0.10f);
        scene.Camera.Value = CreateCamera(new Vector3(0, 0, -560), Vector3.Zero, 60f);
        float[] roughnesses = [0.1f, 0.5f, 0.9f];
        for (int row = 0; row < 2; row++)
        {
            float metallic = row;
            for (int column = 0; column < 3; column++)
            {
                var sphere = new Sphere3D
                {
                    Radius = { Value = 90f },
                    Segments = { Value = 32 },
                    Rings = { Value = 16 },
                    Position = { Value = new Vector3((column - 1) * 210f, row == 0 ? -105f : 105f, 0f) },
                    Material = { Value = Pbr(205, 120, 90, roughnesses[column], metallic) },
                };
                scene.Objects.Add(sphere);
            }
        }

        scene.Lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(0.4f, 0.8f, 0.65f)) },
                Color = { Value = Color.FromRgb(255, 250, 242) },
                Intensity = { Value = 0.75f },
            }
        );
        scene.Lights.Add(
            new PointLight3D
            {
                Position = { Value = new Vector3(-230f, -170f, -260f) },
                Color = { Value = Color.FromRgb(255, 225, 190) },
                Intensity = { Value = 0.75f },
                Range = { Value = 3000f },
            }
        );
        return scene;
    }

    private static Scene3D CreateShadowScene(Light3D light)
    {
        Scene3D scene = CreateSceneBase(
            Color.FromRgb(56, 74, 98),
            ambientIntensity: 0.10f,
            ambientColor: Color.FromRgb(225, 235, 255)
        );
        scene.Camera.Value = CreateCamera(new Vector3(0, -420, -520), new Vector3(0, -10, 20), 50f);

        var floor = new Cube3D
        {
            Width = { Value = 1100f },
            Height = { Value = 20f },
            Depth = { Value = 1100f },
            Position = { Value = new Vector3(0, 10, 100) },
            ReceiveShadows = { Value = true },
            Material = { Value = Pbr(190, 185, 175, 0.85f) },
        };
        var cube = new Cube3D
        {
            Width = { Value = 160f },
            Height = { Value = 190f },
            Depth = { Value = 160f },
            Position = { Value = new Vector3(-150, -95, 0) },
            Rotation = { Value = new Vector3(0, 25, 0) },
            Material = { Value = Pbr(200, 95, 70, 0.55f) },
        };
        var sphere = new Sphere3D
        {
            Radius = { Value = 110f },
            Segments = { Value = 32 },
            Rings = { Value = 16 },
            Position = { Value = new Vector3(150, -110, 10) },
            Material = { Value = Pbr(70, 140, 210, 0.4f) },
        };
        scene.Objects.Add(floor);
        scene.Objects.Add(cube);
        scene.Objects.Add(sphere);
        scene.Lights.Add(light);
        return scene;
    }

    private static DirectionalLight3D CreateDirectionalShadowLight()
    {
        return new DirectionalLight3D
        {
            Direction = { Value = Vector3.Normalize(new Vector3(1.35f, 0.8f, 0.4f)) },
            Color = { Value = Color.FromRgb(255, 248, 235) },
            Intensity = { Value = 1.2f },
            CastsShadow = { Value = true },
            ShadowBias = { Value = 0.0005f },
            ShadowNormalBias = { Value = 2f },
            ShadowStrength = { Value = 1f },
            ShadowDistance = { Value = 2000f },
            ShadowMapSize = { Value = 1000f },
        };
    }

    private static PointLight3D CreatePointShadowLight()
    {
        return new PointLight3D
        {
            Position = { Value = new Vector3(0, -330, -10) },
            Color = { Value = Color.FromRgb(255, 244, 220) },
            Intensity = { Value = 0.95f },
            Range = { Value = 1500f },
            ConstantAttenuation = { Value = 1f },
            LinearAttenuation = { Value = 0f },
            QuadraticAttenuation = { Value = 0f },
            CastsShadow = { Value = true },
            ShadowBias = { Value = 0.05f },
            ShadowNormalBias = { Value = 2f },
            ShadowStrength = { Value = 1f },
        };
    }

    private static SpotLight3D CreateSpotShadowLight()
    {
        return new SpotLight3D
        {
            Position = { Value = new Vector3(0, -520, 160) },
            Direction = { Value = Vector3.Normalize(new Vector3(0f, 520f, -160f)) },
            Color = { Value = Color.FromRgb(255, 248, 235) },
            Intensity = { Value = 1.05f },
            Range = { Value = 1500f },
            InnerConeAngle = { Value = 26f },
            OuterConeAngle = { Value = 36f },
            ConstantAttenuation = { Value = 1f },
            LinearAttenuation = { Value = 0f },
            QuadraticAttenuation = { Value = 0f },
            CastsShadow = { Value = true },
            ShadowBias = { Value = 0.000003f },
            ShadowNormalBias = { Value = 2f },
            ShadowStrength = { Value = 1f },
        };
    }

    private static Scene3D CreateSkyboxScene()
    {
        Scene3D scene = CreateSceneBase(Color.FromRgb(32, 44, 64), ambientIntensity: 0.15f);
        scene.Camera.Value = CreateCamera(new Vector3(0, 0, -600), Vector3.Zero, 60f);
        scene.Skybox.Value = new ProceduralSkybox
        {
            SkyColor = { Value = Color.FromRgb(70, 130, 210) },
            HorizonColor = { Value = Color.FromRgb(200, 220, 245) },
            GroundColor = { Value = Color.FromRgb(90, 85, 80) },
            HorizonExponent = { Value = 0.7f },
            SunDirection = { Value = new Vector3(-0.35f, 0.22f, -1f) },
            SunColor = { Value = Color.FromRgb(255, 235, 190) },
            SunSize = { Value = 4f },
            SunIntensity = { Value = 0.55f },
        };
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 160f },
                Height = { Value = 160f },
                Depth = { Value = 160f },
                Position = { Value = new Vector3(-110, -80, 60) },
                Rotation = { Value = new Vector3(15, 30, 10) },
                Material = { Value = Pbr(220, 110, 70, 0.5f, 0.05f) },
            }
        );
        scene.Lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(0.4f, 0.7f, 0.6f)) },
                Color = { Value = Color.FromRgb(255, 248, 235) },
                Intensity = { Value = 0.75f },
            }
        );
        return scene;
    }

    private static Scene3D CreateEnvironmentLightingScene()
    {
        Scene3D scene = CreateSceneBase(Color.FromRgb(32, 44, 64), ambientIntensity: 0.15f);
        scene.Camera.Value = CreateCamera(new Vector3(0, 0, -560), Vector3.Zero, 60f);
        scene.Skybox.Value = new ProceduralSkybox
        {
            SunIntensity = { Value = 0.5f },
            ShowBackground = { Value = false },
            LightsScene = { Value = true },
        };
        float[] roughnesses = [0.05f, 0.45f, 0.9f];
        for (int row = 0; row < 2; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                scene.Objects.Add(
                    new Sphere3D
                    {
                        Radius = { Value = 100f },
                        Segments = { Value = 32 },
                        Rings = { Value = 16 },
                        Position = { Value = new Vector3((column - 1) * 230f, row == 0 ? -115f : 115f, 0f) },
                        Material = { Value = Pbr(230, 190, 120, roughnesses[column], metallic: row) },
                    }
                );
            }
        }

        return scene;
    }

    private static Scene3D CreateTransparencyScene()
    {
        Scene3D scene = CreateSceneBase(Color.FromRgb(38, 48, 66), ambientIntensity: 0.15f);
        scene.Camera.Value = CreateCamera(new Vector3(0, 0, -450), Vector3.Zero, 45f);
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 190f },
                Height = { Value = 190f },
                Depth = { Value = 150f },
                Position = { Value = new Vector3(0, -20, 170) },
                Rotation = { Value = new Vector3(0, -20, 0) },
                Material = { Value = Pbr(225, 145, 65, 0.55f, 0.1f) },
            }
        );
        scene.Objects.Add(
            new Sphere3D
            {
                Radius = { Value = 110f },
                Segments = { Value = 32 },
                Rings = { Value = 16 },
                Position = { Value = new Vector3(-95, 15, -30) },
                Material =
                {
                    Value = new TransparentMaterial
                    {
                        Color = { Value = Color.FromRgb(70, 190, 235) },
                        Opacity = { Value = 0.45f },
                        IndexOfRefraction = { Value = 1.5f },
                        Roughness = { Value = 0.15f },
                    },
                },
            }
        );
        scene.Objects.Add(
            new Plane3D
            {
                Width = { Value = 185f },
                Height = { Value = 145f },
                Position = { Value = new Vector3(105, 5, -90) },
                Rotation = { Value = new Vector3(90, 0, 0) },
                Material =
                {
                    Value = new UnlitMaterial
                    {
                        Color = { Value = Color.FromRgb(255, 120, 170) },
                        Opacity = { Value = 0.55f },
                        AlphaMode = { Value = AlphaMode.Blend },
                    },
                },
            }
        );
        scene.Lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(0.35f, 0.7f, 0.55f)) },
                Color = { Value = Color.FromRgb(255, 250, 242) },
                Intensity = { Value = 0.9f },
            }
        );
        return scene;
    }

    private static Scene3D CreatePrimitivesScene(AntiAliasingMode antiAliasing)
    {
        Scene3D scene = CreateSceneBase(Color.FromRgb(42, 50, 68), ambientIntensity: 0.16f, antiAliasing: antiAliasing);
        scene.Camera.Value = CreateCamera(new Vector3(0, -80, -540), new Vector3(0, 0, 10), 50f);
        scene.Objects.Add(
            new Cylinder3D
            {
                Radius = { Value = 65f },
                Height = { Value = 190f },
                Segments = { Value = 32 },
                Position = { Value = new Vector3(-210, 0, 0) },
                Rotation = { Value = new Vector3(15, 25, 15) },
                Material = { Value = Pbr(70, 140, 220, 0.4f, 0.1f) },
            }
        );
        scene.Objects.Add(
            new Cone3D
            {
                Radius = { Value = 75f },
                Height = { Value = 190f },
                Segments = { Value = 32 },
                Position = { Value = new Vector3(-70, 0, 20) },
                Rotation = { Value = new Vector3(10, 20, -20) },
                Material = { Value = Pbr(235, 145, 65, 0.55f) },
            }
        );
        scene.Objects.Add(
            new Torus3D
            {
                Radius = { Value = 75f },
                TubeRadius = { Value = 28f },
                Segments = { Value = 48 },
                TubeSegments = { Value = 24 },
                Position = { Value = new Vector3(70, 0, 0) },
                Rotation = { Value = new Vector3(28, 35, 0) },
                Material = { Value = Pbr(180, 95, 210, 0.35f, 0.15f) },
            }
        );
        scene.Objects.Add(
            new Capsule3D
            {
                Radius = { Value = 58f },
                Height = { Value = 200f },
                Segments = { Value = 32 },
                Rings = { Value = 8 },
                Position = { Value = new Vector3(210, 0, 10) },
                Rotation = { Value = new Vector3(15, 20, -25) },
                Material = { Value = Pbr(90, 190, 120, 0.45f) },
            }
        );
        scene.Lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(0.45f, 0.8f, 0.6f)) },
                Color = { Value = Color.FromRgb(255, 250, 242) },
                Intensity = { Value = 0.85f },
            }
        );
        return scene;
    }

    private static Scene3D CreateExtrusionScene()
    {
        Scene3D scene = CreateSceneBase(Color.FromRgb(40, 48, 66), ambientIntensity: 0.14f);
        scene.Camera.Value = CreateCamera(new Vector3(0, 0, -170), new Vector3(0, 0, 15), 45f);
        var extrusion = new Extrusion3D
        {
            Depth = { Value = 60f },
            BevelSize = { Value = 14f },
            BevelDepth = { Value = 12f },
            BevelProfile = { Value = ExtrusionBevelProfile.Chamfer },
            Rotation = { Value = new Vector3(18, 40, 0) },
            Material = { Value = Pbr(215, 120, 65, 0.5f) },
            SideMaterial = { Value = Pbr(65, 120, 190, 0.5f) },
        };
        extrusion.Children.Add(
            new RectShape
            {
                Width = { Value = 120f },
                Height = { Value = 80f },
                Fill = { Value = new SolidColorBrush(Color.FromRgb(255, 255, 255)) },
            }
        );
        scene.Objects.Add(extrusion);
        scene.Lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(0.4f, 0.7f, 0.6f)) },
                Color = { Value = Color.FromRgb(255, 250, 242) },
                Intensity = { Value = 0.8f },
            }
        );
        return scene;
    }

    private static Scene3D CreateDepthOfFieldScene()
    {
        Scene3D scene = CreateSceneBase(Color.FromRgb(36, 46, 62), ambientIntensity: 0.14f);
        scene.Camera.Value = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, -90, -650) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 45f },
            NearPlane = { Value = 1f },
            FarPlane = { Value = 5000f },
            DepthOfField = { Value = true },
            FocusMode = { Value = CameraFocusMode.Distance },
            FocusDistance = { Value = 621.5f },
            FocusRange = { Value = 20f },
            BlurRadius = { Value = 18f },
        };
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 150f },
                Height = { Value = 150f },
                Depth = { Value = 150f },
                Position = { Value = new Vector3(-175, 10, -160) },
                Material = { Value = Pbr(210, 80, 60, 0.45f, 0.05f) },
            }
        );
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 150f },
                Height = { Value = 150f },
                Depth = { Value = 150f },
                Position = { Value = new Vector3(0, 0, 40) },
                Material = { Value = Pbr(100, 195, 115, 0.4f, 0.05f) },
            }
        );
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 150f },
                Height = { Value = 150f },
                Depth = { Value = 150f },
                Position = { Value = new Vector3(165, -10, 300) },
                Material = { Value = Pbr(85, 110, 220, 0.45f, 0.05f) },
            }
        );
        scene.Lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(0.4f, 0.7f, 0.55f)) },
                Color = { Value = Color.FromRgb(255, 250, 242) },
                Intensity = { Value = 0.85f },
            }
        );
        return scene;
    }

    private static string WriteActualAttachment(string sceneName, LinearImage actual)
    {
        string failuresDirectory = Path.Combine(TestContext.CurrentContext.WorkDirectory, "golden-failures");
        Directory.CreateDirectory(failuresDirectory);
        string actualPath = Path.Combine(failuresDirectory, sceneName + ".actual.png");
        GoldenImage.SavePng(actualPath, actual);
        TestContext.AddTestAttachment(actualPath, $"{sceneName} actual");
        return actualPath;
    }

    private static string ChannelName(int channel) =>
        channel switch
        {
            0 => "R",
            1 => "G",
            2 => "B",
            _ => channel.ToString(CultureInfo.InvariantCulture),
        };

    private static string FindRepositoryRoot()
    {
        for (
            DirectoryInfo? directory = new(TestContext.CurrentContext.TestDirectory);
            directory is not null;
            directory = directory.Parent
        )
        {
            if (File.Exists(Path.Combine(directory.FullName, "Beutl.slnx")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate the Beutl repository root.");
    }
}
