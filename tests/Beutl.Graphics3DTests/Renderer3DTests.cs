using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

/// <summary>
/// Asserts properties of the pixels <see cref="Renderer3D"/> draws. Skips when no 3D-capable GPU is present.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Renderer3DTests
{
    private const int Width = 1200;
    private const int Height = 800;

    private IGraphicsContext _context = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _context = GpuTestEnvironment.EnsureAvailable();
    }

    [Test]
    public void TransparentChildren_UseTheirWorldTransformsAndForwardPass()
    {
        Assert.That(RenderPair(true, 2, grouped: true), Is.EqualTo(RenderPair(true, 2)));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void MaterialBindings_SurviveResizeAndSharedDraws(int kind)
    {
        byte[] shared = RenderPair(true, kind);
        byte[] independent = RenderPair(false, kind);
        Assert.That(
            shared,
            Is.EqualTo(independent),
            "Sharing a material must not move both meshes to the last draw's transform."
        );
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void MaterialBindings_AreReusedOnceTheFramesThatRecordedThemComplete(int kind)
    {
        const int meshes = 4;
        FramesRendered rendered = RenderFrames(() => CreateMaterial(kind), meshes, frames: 6);

        using (Assert.EnterMultipleScope())
        {
            // Each mesh binds its own material resource once a frame. A completed frame frees the bindings it retired,
            // so each resource settles on two: the one it binds and the one its previous frame bound.
            Assert.That(
                rendered.CreatedBindings,
                Is.LessThanOrEqualTo(2 * meshes),
                "Draws must not create bindings every frame."
            );
            Assert.That(
                rendered.LastFrame,
                Is.EqualTo(rendered.FirstFrame),
                "Reused bindings must draw what fresh ones drew."
            );
        }
    }

    [Test]
    public void MeshesSharingTheDefaultMaterial_KeepTheirOwnTransforms()
    {
        // Every mesh without a material binds the geometry pass's single default material resource, so one resource is
        // bound once per mesh a frame.
        FramesRendered shared = RenderFrames(static () => null, meshes: 4, frames: 6);
        FramesRendered own = RenderFrames(static () => new BasicMaterial(), meshes: 4, frames: 6);

        Assert.That(
            shared.LastFrame,
            Is.EqualTo(own.LastFrame),
            "A draw must not take another draw's transform from reused bindings."
        );
    }

    // A white unlit sphere in front of a red one, with the green channel telling how much white reaches the pixel.
    [TestCase(AlphaMode.Auto, 0.5f, 0.5f)]
    [TestCase(AlphaMode.Blend, 0.5f, 0.5f)]
    [TestCase(AlphaMode.Blend, 1f, 1f)]
    [TestCase(AlphaMode.Opaque, 0.5f, 1f)]
    [TestCase(AlphaMode.Opaque, 0f, 1f)]
    [TestCase(AlphaMode.Mask, 0.6f, 1f)]
    [TestCase(AlphaMode.Mask, 0.4f, 0f)]
    public void AlphaMode_DecidesHowAnUnlitSphereCoversWhatIsBehindIt(AlphaMode mode, float opacity, float green)
    {
        AssertWhatReachesTheMiddle(
            new UnlitMaterial { AlphaMode = { Value = mode }, Opacity = { Value = opacity } },
            green
        );
    }

    // An opaque material ignores the map's alpha, so what the map stores under alpha 0 shows, not black.
    [Test]
    public void AlphaMode_Opaque_ShowsTheColorsUnderATransparentMap()
    {
        WithMapFile([255, 255, 255, 0], 1, 1, map =>
            AssertWhatReachesTheMiddle(
                new UnlitMaterial { AlphaMode = { Value = AlphaMode.Opaque }, ColorMap = { Value = map } },
                1f
            )
        );
    }

    // A cut-out lets light through where it hides the surface. Compares what a caster with each map darkens.
    [TestCase("Directional")]
    [TestCase("Spot")]
    [TestCase("Point")]
    public void AlphaMode_Mask_CastsNoShadowWhereTheColorMapIsCutOut(string lightType)
    {
        void Configure(List<Light3D> lights) => lights.Add(CreateShadowLight(lightType));

        int Shadow(byte[] mapPixels, int mapWidth)
        {
            int darkened = 0;
            WithMapFile(mapPixels, mapWidth, 1, map =>
            {
                var material = new UnlitMaterial { AlphaMode = { Value = AlphaMode.Mask }, ColorMap = { Value = map } };
                byte[] shadowed = RenderCutoutCaster(Configure, material, castShadows: true);
                byte[] lit = RenderCutoutCaster(Configure, material, castShadows: false);
                darkened = CountDarkenedPixels(shadowed, lit);
            });
            return darkened;
        }

        int whole = Shadow([255, 255, 255, 255], 1);
        int half = Shadow([255, 255, 255, 0, 255, 255, 255, 255], 2);
        int none = Shadow([255, 255, 255, 0], 1);

        TestContext.Out.WriteLine($"{lightType}: whole {whole}, half {half}, none {none}");
        Assert.That(whole, Is.GreaterThan(1000), "A map with nothing cut out still casts its whole shadow.");
        Assert.That(none, Is.LessThan(whole / 100), "A map that cuts out everything casts none.");
        Assert.That(half, Is.InRange(whole / 4, whole * 9 / 10), "A map that cuts out half casts part of it.");
    }

    // The bindings of a caster with holes stay bound, and the ordinary caster drawn after it has no use for them.
    [TestCase("Directional")]
    [TestCase("Spot")]
    [TestCase("Point")]
    public void AlphaMode_Mask_AnOrdinaryCasterCanFollowOneWithHoles(string lightType)
    {
        WithMapFile([255, 255, 255, 255], 1, 1, map =>
        {
            void Configure(List<Light3D> lights) => lights.Add(CreateShadowLight(lightType));
            var material = new UnlitMaterial { AlphaMode = { Value = AlphaMode.Mask }, ColorMap = { Value = map } };

            byte[] shadowed = RenderCutoutCaster(Configure, material, castShadows: true, casterFirst: true);
            byte[] lit = RenderCutoutCaster(Configure, material, castShadows: false, casterFirst: true);

            Assert.That(CountDarkenedPixels(shadowed, lit), Is.GreaterThan(1000));
        });
    }

    private static Light3D CreateShadowLight(string lightType)
    {
        switch (lightType)
        {
            case "Directional":
                var directional = new DirectionalLight3D();
                directional.Direction.Value = Vector3.Normalize(new Vector3(-0.5f, -2, -0.5f));
                directional.Intensity.Value = 2;
                directional.CastsShadow.Value = true;
                directional.ShadowDistance.Value = 30;
                directional.ShadowMapSize.Value = 15;
                return directional;
            case "Spot":
                var spot = new SpotLight3D();
                spot.Position.Value = new Vector3(0, 8, 0);
                spot.Direction.Value = new Vector3(0, -1, 0);
                spot.Intensity.Value = 60;
                spot.Range.Value = 30;
                spot.InnerConeAngle.Value = 40;
                spot.OuterConeAngle.Value = 50;
                spot.CastsShadow.Value = true;
                return spot;
            default:
                var point = new PointLight3D();
                point.Position.Value = new Vector3(0, 8, 0);
                point.Intensity.Value = 60;
                point.Range.Value = 30;
                point.CastsShadow.Value = true;
                return point;
        }
    }

    private static void WithMapFile(byte[] rgba, int width, int height, Action<ImageTextureSource> use)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("beutl-unlit-map-");
        try
        {
            string path = Path.Combine(directory.FullName, "map.png");
            using (
                var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul))
            )
            {
                rgba.CopyTo(bitmap.GetPixelSpan());
                using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                using FileStream stream = File.Create(path);
                data.SaveTo(stream);
            }

            var image = new ImageSource();
            image.ReadFrom(new Uri(path));
            var map = new ImageTextureSource();
            map.Source.Value = image;
            use(map);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    // A flat box over a ground that receives its shadow.
    private byte[] RenderCutoutCaster(
        Action<List<Light3D>> configureLights,
        UnlitMaterial material,
        bool castShadows,
        bool casterFirst = false
    )
    {
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var renderer = new Renderer3D(_context);
            var objects = new List<Object3D.Resource>();
            var sceneResources = new List<IDisposable>();
            try
            {
                renderer.Initialize(Width, Height);
                var renderContext = new CompositionContext(MediaTime.Zero);

                var camera = new PerspectiveCamera();
                camera.Position.Value = new Vector3(8, 10, 8);
                camera.Target.Value = new Vector3(0, 0, 0);
                camera.Up.Value = Vector3.UnitY;
                camera.FieldOfView.Value = 50f;
                camera.NearPlane.Value = 0.1f;
                camera.FarPlane.Value = 100f;
                var cameraResource = (PerspectiveCamera.Resource)camera.ToResource(renderContext);
                sceneResources.Add(cameraResource);

                var ground = new Cube3D();
                ground.Width.Value = 20f;
                ground.Height.Value = 0.1f;
                ground.Depth.Value = 20f;
                ground.Position.Value = new Vector3(0, -1.05f, 0);
                ground.ReceiveShadows.Value = true;
                ground.Material.Value = new PBRMaterial
                {
                    Albedo = { Value = new Color(255, 180, 180, 180) },
                    Roughness = { Value = 0.8f },
                };
                objects.Add((Object3D.Resource)ground.ToResource(renderContext));

                var caster = new Cube3D();
                caster.Width.Value = 6f;
                caster.Height.Value = 0.1f;
                caster.Depth.Value = 6f;
                caster.Position.Value = new Vector3(0, 3, 0);
                caster.CastShadows.Value = true;
                caster.Material.Value = material;
                objects.Insert(casterFirst ? 0 : objects.Count, (Object3D.Resource)caster.ToResource(renderContext));

                var lightModels = new List<Light3D>();
                configureLights(lightModels);
                foreach (Light3D light in lightModels)
                    light.CastsShadow.Value = castShadows;

                var lights = lightModels.Select(l => (Light3D.Resource)l.ToResource(renderContext)).ToList();
                sceneResources.AddRange(lights);

                renderer.Render(
                    renderContext,
                    cameraResource,
                    objects,
                    lights,
                    new Color(255, 40, 50, 60),
                    Colors.White,
                    0.15f
                );
                return renderer.DownloadPixels();
            }
            finally
            {
                DisposeAll(objects, sceneResources, renderer);
            }
        });
    }

    private static int CountDarkenedPixels(byte[] shadowed, byte[] unshadowed)
    {
        const int bytesPerPixel = 8; // 4 × Half (RGBA16Float)
        int darkened = 0;
        for (int i = 0; i < Width * Height; i++)
        {
            if (Luma(unshadowed, i * bytesPerPixel) - Luma(shadowed, i * bytesPerPixel) > 0.05f)
                darkened++;
        }

        return darkened;
    }

    // What a cut-out is for: the alpha of the color map decides, pixel by pixel.
    [TestCase(153, 1f)]
    [TestCase(102, 0f)]
    public void AlphaMode_Mask_CutsOutWhereTheColorMapIsTransparent(int alpha, float green)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("beutl-unlit-mask-");
        try
        {
            string path = Path.Combine(directory.FullName, "map.png");
            using (var bitmap = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
            {
                bitmap.Erase(new SKColor(255, 255, 255, (byte)alpha));
                using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                using FileStream stream = File.Create(path);
                data.SaveTo(stream);
            }

            var image = new ImageSource();
            image.ReadFrom(new Uri(path));
            var map = new ImageTextureSource();
            map.Source.Value = image;

            AssertWhatReachesTheMiddle(
                new UnlitMaterial { AlphaMode = { Value = AlphaMode.Mask }, ColorMap = { Value = map } },
                green
            );
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private void AssertWhatReachesTheMiddle(UnlitMaterial material, float green)
    {
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context);
            renderer.Initialize(64, 64);
            var composition = new CompositionContext(MediaTime.Zero);
            using PerspectiveCamera.Resource camera = CreateCamera(composition);
            var near = new Sphere3D();
            near.Radius.Value = 1f;
            near.Material.Value = material;
            var far = new Sphere3D();
            far.Radius.Value = 1f;
            far.Position.Value = new Vector3(0, 0, -2);
            far.Material.Value = new UnlitMaterial { Color = { Value = Colors.Red } };
            using var nearResource = (Object3D.Resource)near.ToResource(composition);
            using var farResource = (Object3D.Resource)far.ToResource(composition);

            renderer.Render(composition, camera, [nearResource, farResource], [], Colors.Black, Colors.White, 1f);

            ReadOnlySpan<Half> values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(
                renderer.DownloadPixels()
            );
            int center = (32 * 64 + 32) * 4;
            float red = (float)values[center];
            float centerGreen = (float)values[center + 1];
            Assert.Multiple(() =>
            {
                Assert.That(red, Is.EqualTo(1f).Within(0.01f));
                Assert.That(centerGreen, Is.EqualTo(green).Within(0.01f));
            });
            return 0;
        });
    }

    private FramesRendered RenderFrames(Func<Material3D?> createMaterial, int meshes, int frames)
    {
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context);
            renderer.Initialize(64, 64);
            var composition = new CompositionContext(MediaTime.Zero);
            using PerspectiveCamera.Resource cameraResource = CreateCamera(composition);
            var objects = new List<Object3D.Resource>();
            try
            {
                for (int i = 0; i < meshes; i++)
                {
                    var sphere = new Sphere3D();
                    sphere.Position.Value = new Vector3(i - (meshes - 1) / 2f, 0, 0);
                    sphere.Radius.Value = 0.3f;
                    sphere.Material.Value = createMaterial();
                    objects.Add((Object3D.Resource)sphere.ToResource(composition));
                }

                byte[] firstFrame = [];
                byte[] lastFrame = [];
                for (int frame = 0; frame < frames; frame++)
                {
                    renderer.Render(composition, cameraResource, objects, [], Colors.Black, Colors.White, 1f);

                    // Render rewrites the lighting and flip passes' descriptor sets, which invalidates an earlier frame
                    // still recording into the same command buffer, so every frame is submitted before the next one.
                    // Downloading waits for that submission, which is also what returns the bindings it retired.
                    lastFrame = renderer.DownloadPixels();
                    if (frame == 0)
                        firstFrame = lastFrame;
                }

                Assert.That(IsLit(lastFrame), Is.True);
                int created = objects.Sum(obj => obj.Material is { } material ? CreatedDrawBindings(material) : 0);
                return new FramesRendered(firstFrame, lastFrame, created);
            }
            finally
            {
                foreach (var obj in objects)
                    obj.Dispose();
            }
        });
    }

    // Looks at the origin from z = 4.
    private static PerspectiveCamera.Resource CreateCamera(CompositionContext composition)
    {
        var camera = new PerspectiveCamera();
        camera.Position.Value = new Vector3(0, 0, 4);
        camera.Target.Value = Vector3.Zero;
        return (PerspectiveCamera.Resource)camera.ToResource(composition);
    }

    private static bool IsLit(byte[] pixels)
    {
        var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(pixels);
        for (int i = 0; i < values.Length; i += 4)
        {
            if ((float)values[i] > 0.001f || (float)values[i + 1] > 0.001f || (float)values[i + 2] > 0.001f)
                return true;
        }

        return false;
    }

    private readonly record struct FramesRendered(byte[] FirstFrame, byte[] LastFrame, int CreatedBindings);

    private static int CreatedDrawBindings(Material3D.Resource material) =>
        material switch
        {
            BasicMaterial.Resource basic => basic.DrawBindings!.CreatedCount,
            PBRMaterial.Resource pbr => pbr.DrawBindings!.CreatedCount,
            TransparentMaterial.Resource transparent => transparent.DrawBindings!.CreatedCount,
            _ => throw new ArgumentOutOfRangeException(nameof(material)),
        };

    private static Material3D CreateMaterial(int kind) =>
        kind switch
        {
            0 => new BasicMaterial(),
            1 => new PBRMaterial(),
            _ => new TransparentMaterial(),
        };

    private byte[] RenderPair(bool shared, int kind, bool grouped = false)
    {
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context);
            renderer.Initialize(64, 64);
            var composition = new CompositionContext(MediaTime.Zero);
            using PerspectiveCamera.Resource cameraResource = CreateCamera(composition);
            Material3D material = CreateMaterial(kind);
            var objects = new List<Object3D.Resource>();
            var group = new Group3D();
            group.Position.Value = new Vector3(1, 0, 0);
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    var sphere = new Sphere3D();
                    sphere.Position.Value = new Vector3((i == 0 ? -0.75f : 0.75f) - (grouped ? 1 : 0), 0, 0);
                    sphere.Radius.Value = 0.4f;
                    sphere.Material.Value = shared ? material : CreateMaterial(kind);
                    if (grouped)
                        group.Children.Add(sphere);
                    else
                        objects.Add((Object3D.Resource)sphere.ToResource(composition));
                }
                if (grouped)
                    objects.Add((Object3D.Resource)group.ToResource(composition));
                renderer.Render(composition, cameraResource, objects, [], Colors.Black, Colors.White, 1f);
                renderer.Resize(96, 96);
                renderer.Render(composition, cameraResource, objects, [], Colors.Black, Colors.White, 1f);
                byte[] pixels = renderer.DownloadPixels();
                Assert.That(IsLit(pixels), Is.True);
                return pixels;
            }
            finally
            {
                foreach (var obj in objects)
                    obj.Dispose();
            }
        });
    }

    [Test]
    public void RenderPbrMaterialGrid_ProducesLitNonUniformFramebuffer()
    {
        byte[] varied = RenderPbrGrid(varyMaterials: true);
        byte[] uniform = RenderPbrGrid(varyMaterials: false);

        AssertLitFramebuffer(varied);
        AssertMaterialVariation(varied, uniform);
    }

    /// <summary>
    /// Renders the 7×7 sphere grid. With <paramref name="varyMaterials"/> the spheres sweep Metallic
    /// across X and Roughness across Y; otherwise every sphere uses one fixed mid material, so the two
    /// renders differ only if PBRMaterial actually applies Metallic/Roughness.
    /// </summary>
    private byte[] RenderPbrGrid(bool varyMaterials)
    {
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var renderer = new Renderer3D(_context);
            var objects = new List<Object3D.Resource>();
            var sceneResources = new List<IDisposable>();
            try
            {
                renderer.Initialize(Width, Height);

                var renderContext = new CompositionContext(MediaTime.Zero);

                var camera = new PerspectiveCamera();
                camera.Position.Value = new Vector3(0, 0, 12);
                camera.Target.Value = new Vector3(0, 0, 0);
                camera.Up.Value = Vector3.UnitY;
                camera.FieldOfView.Value = 45f;
                camera.NearPlane.Value = 0.1f;
                camera.FarPlane.Value = 100f;
                var cameraResource = (PerspectiveCamera.Resource)camera.ToResource(renderContext);
                sceneResources.Add(cameraResource);

                const int gridSizeX = 7; // Metallic steps
                const int gridSizeY = 7; // Roughness steps
                const float sphereRadius = 0.4f;
                const float spacing = 1.1f;
                float offsetX = -(gridSizeX - 1) * spacing * 0.5f;
                float offsetY = -(gridSizeY - 1) * spacing * 0.5f;

                for (int y = 0; y < gridSizeY; y++)
                {
                    float roughness = varyMaterials ? (float)y / (gridSizeY - 1) : 0.5f;
                    for (int x = 0; x < gridSizeX; x++)
                    {
                        float metallic = varyMaterials ? (float)x / (gridSizeX - 1) : 0.5f;

                        var sphere = new Sphere3D();
                        sphere.Position.Value = new Vector3(offsetX + x * spacing, offsetY + y * spacing, 0);
                        sphere.Radius.Value = sphereRadius;
                        sphere.Segments.Value = 32;
                        sphere.Rings.Value = 16;

                        var material = new PBRMaterial();
                        material.Albedo.Value = new Color(255, 255, 200, 50);
                        material.Metallic.Value = metallic;
                        material.Roughness.Value = roughness;
                        material.AmbientOcclusion.Value = 1.0f;
                        sphere.Material.Value = material;

                        objects.Add((Sphere3D.Resource)sphere.ToResource(renderContext));
                    }
                }

                var lights = BuildThreePointLights(renderContext);
                sceneResources.AddRange(lights);

                renderer.Render(
                    renderContext,
                    cameraResource,
                    objects,
                    lights,
                    new Color(255, 25, 25, 30),
                    Colors.White,
                    0.08f
                );

                return renderer.DownloadPixels();
            }
            finally
            {
                DisposeAll(objects, sceneResources, renderer);
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NonCastingParent_PreservesItsChildShadows(bool point)
    {
        void Configure(List<Light3D> lights)
        {
            if (point)
            {
                var light = new PointLight3D();
                light.Position.Value = new Vector3(0, 3, 2);
                light.Intensity.Value = 15;
                light.Range.Value = 15;
                light.CastsShadow.Value = true;
                lights.Add(light);
            }
            else
            {
                var light = new DirectionalLight3D();
                light.Direction.Value = Vector3.Normalize(new Vector3(-1, -2, -1));
                light.Intensity.Value = 2;
                light.CastsShadow.Value = true;
                light.ShadowDistance.Value = 30;
                light.ShadowMapSize.Value = 15;
                lights.Add(light);
            }
        }

        byte[] reference = RenderShadowScene(Configure, parentCastShadows: true);
        byte[] nonCastingParent = RenderShadowScene(Configure, parentCastShadows: false);
        byte[] unshadowed = RenderShadowScene(Configure, castShadows: false, parentCastShadows: false);
        AssertShadowsDarkenReceiver(reference, unshadowed);
        Assert.That(
            nonCastingParent,
            Is.EqualTo(reference),
            "CastShadows belongs to the current object and must not prune its children."
        );
    }

    [Test]
    public void RenderDirectionalLightShadowScene_ProducesLitNonUniformFramebuffer()
    {
        void Configure(List<Light3D> lights)
        {
            var light = new DirectionalLight3D();
            light.Direction.Value = Vector3.Normalize(new Vector3(-1, -2, -1));
            light.Color.Value = Colors.White;
            light.Intensity.Value = 2.0f;
            light.IsEnabled.Value = true;
            light.CastsShadow.Value = true;
            light.ShadowBias.Value = 0.005f;
            light.ShadowNormalBias.Value = 0.02f;
            light.ShadowStrength.Value = 1.0f;
            light.ShadowDistance.Value = 30f;
            light.ShadowMapSize.Value = 15f;
            lights.Add(light);
        }

        byte[] shadowed = RenderShadowScene(Configure);
        byte[] unshadowed = RenderShadowScene(Configure, castShadows: false);
        byte[] nonReceiving = RenderShadowScene(Configure, receiveShadows: false);
        Assert.That(nonReceiving, Is.EqualTo(unshadowed));

        AssertLitFramebuffer(shadowed);
        AssertShadowsDarkenReceiver(shadowed, unshadowed);
    }

    [Test]
    public void RenderPointLightShadowScene_ProducesLitNonUniformFramebuffer()
    {
        void Configure(List<Light3D> lights)
        {
            var pointLight = new PointLight3D();
            pointLight.Position.Value = new Vector3(0, 3, 2);
            pointLight.Color.Value = new Color(255, 255, 240, 200);
            pointLight.Intensity.Value = 15f;
            pointLight.Range.Value = 15f;
            pointLight.IsEnabled.Value = true;
            pointLight.CastsShadow.Value = true;
            pointLight.ShadowBias.Value = 0.01f;
            pointLight.ShadowStrength.Value = 0.9f;
            lights.Add(pointLight);

            var ambientFill = new DirectionalLight3D();
            ambientFill.Direction.Value = Vector3.Normalize(new Vector3(0, -1, 0));
            ambientFill.Color.Value = new Color(255, 100, 120, 150);
            ambientFill.Intensity.Value = 0.3f;
            ambientFill.IsEnabled.Value = true;
            ambientFill.CastsShadow.Value = false;
            lights.Add(ambientFill);
        }

        byte[] shadowed = RenderShadowScene(Configure);
        byte[] unshadowed = RenderShadowScene(Configure, castShadows: false);

        AssertLitFramebuffer(shadowed);
        AssertShadowsDarkenReceiver(shadowed, unshadowed);
    }

    [Test]
    public void RenderSpotLightShadowScene_ProducesLitNonUniformFramebuffer()
    {
        void Configure(List<Light3D> lights)
        {
            var spotLight = new SpotLight3D();
            spotLight.Position.Value = new Vector3(0, 6, 0);
            spotLight.Direction.Value = new Vector3(0, -1, 0);
            spotLight.Color.Value = new Color(255, 255, 255, 220);
            spotLight.Intensity.Value = 30f;
            spotLight.Range.Value = 15f;
            spotLight.InnerConeAngle.Value = 25f;
            spotLight.OuterConeAngle.Value = 50f;
            spotLight.IsEnabled.Value = true;
            spotLight.CastsShadow.Value = true;
            spotLight.ShadowBias.Value = 0.005f;
            spotLight.ShadowStrength.Value = 0.95f;
            lights.Add(spotLight);

            var ambientFill = new DirectionalLight3D();
            ambientFill.Direction.Value = Vector3.Normalize(new Vector3(0, -1, 0));
            ambientFill.Color.Value = new Color(255, 100, 120, 150);
            ambientFill.Intensity.Value = 0.3f;
            ambientFill.IsEnabled.Value = true;
            ambientFill.CastsShadow.Value = false;
            lights.Add(ambientFill);
        }

        byte[] shadowed = RenderShadowScene(Configure);
        byte[] unshadowed = RenderShadowScene(Configure, castShadows: false);

        AssertLitFramebuffer(shadowed);
        AssertShadowsDarkenReceiver(shadowed, unshadowed);
    }

    [Test]
    public void RenderMultipleLightShadowScene_ProducesLitNonUniformFramebuffer()
    {
        void Configure(List<Light3D> lights)
        {
            var mainLight = new DirectionalLight3D();
            mainLight.Direction.Value = Vector3.Normalize(new Vector3(-1, -1.5f, -0.5f));
            mainLight.Color.Value = new Color(255, 255, 250, 230);
            mainLight.Intensity.Value = 1.8f;
            mainLight.IsEnabled.Value = true;
            mainLight.CastsShadow.Value = true;
            mainLight.ShadowStrength.Value = 0.7f;
            lights.Add(mainLight);

            var secondarySpot = new SpotLight3D();
            secondarySpot.Position.Value = new Vector3(-3, 4, 3);
            secondarySpot.Direction.Value = Vector3.Normalize(new Vector3(0.3f, -1, -0.3f));
            secondarySpot.Color.Value = new Color(255, 200, 230, 255);
            secondarySpot.Intensity.Value = 12f;
            secondarySpot.Range.Value = 15f;
            secondarySpot.InnerConeAngle.Value = 20f;
            secondarySpot.OuterConeAngle.Value = 40f;
            secondarySpot.IsEnabled.Value = true;
            secondarySpot.CastsShadow.Value = true;
            secondarySpot.ShadowStrength.Value = 0.6f;
            lights.Add(secondarySpot);
        }

        byte[] shadowed = RenderShadowScene(Configure);
        byte[] unshadowed = RenderShadowScene(Configure, castShadows: false);

        AssertLitFramebuffer(shadowed);
        AssertShadowsDarkenReceiver(shadowed, unshadowed);
    }

    // A zero direction is drawn as +Y everywhere; shading used to normalize it into NaN while shadows used +Y.
    [TestCase(false)]
    [TestCase(true)]
    public void AZeroLightDirection_RendersLikeOnePointingUp(bool spot)
    {
        Action<List<Light3D>> Pointing(Vector3 direction) =>
            lights =>
            {
                if (spot)
                {
                    var light = new SpotLight3D();
                    light.Position.Value = new Vector3(0, -0.75f, 1.5f);
                    light.Direction.Value = direction;
                    light.Intensity.Value = 30f;
                    light.Range.Value = 15f;
                    light.OuterConeAngle.Value = 50f;
                    light.CastsShadow.Value = true;
                    lights.Add(light);
                }
                else
                {
                    var light = new DirectionalLight3D();
                    light.Direction.Value = direction;
                    light.Intensity.Value = 2f;
                    light.CastsShadow.Value = true;
                    light.ShadowDistance.Value = 30f;
                    light.ShadowMapSize.Value = 15f;
                    lights.Add(light);
                }
            };

        byte[] pointingUp = RenderShadowScene(Pointing(Vector3.UnitY));
        Assert.That(
            pointingUp.SequenceEqual(RenderShadowScene(static _ => { })),
            Is.False,
            "The reference light must illuminate visible pixels."
        );
        Assert.That(RenderShadowScene(Pointing(Vector3.Zero)).SequenceEqual(pointingUp), Is.True);
    }

    private static List<Light3D.Resource> BuildThreePointLights(CompositionContext renderContext)
    {
        var keyLight = new DirectionalLight3D();
        keyLight.Direction.Value = Vector3.Normalize(new Vector3(-1, -1, -1));
        keyLight.Color.Value = Colors.White;
        keyLight.Intensity.Value = 2.5f;
        keyLight.IsEnabled.Value = true;

        var fillLight = new DirectionalLight3D();
        fillLight.Direction.Value = Vector3.Normalize(new Vector3(0.8f, -0.3f, -0.5f));
        fillLight.Color.Value = new Color(255, 220, 200, 255);
        fillLight.Intensity.Value = 1.0f;
        fillLight.IsEnabled.Value = true;

        var rimLight = new DirectionalLight3D();
        rimLight.Direction.Value = Vector3.Normalize(new Vector3(0, 0, 1));
        rimLight.Color.Value = new Color(255, 180, 200, 255);
        rimLight.Intensity.Value = 0.6f;
        rimLight.IsEnabled.Value = true;

        return new List<Light3D.Resource>
        {
            (DirectionalLight3D.Resource)keyLight.ToResource(renderContext),
            (DirectionalLight3D.Resource)fillLight.ToResource(renderContext),
            (DirectionalLight3D.Resource)rimLight.ToResource(renderContext),
        };
    }

    /// <summary>
    /// Renders the shared shadow scene (ground plane + three shadow-casting spheres) with a
    /// caller-supplied light rig, and returns the downloaded RGBA16Float framebuffer.
    /// </summary>
    private byte[] RenderShadowScene(
        Action<List<Light3D>> configureLights,
        bool castShadows = true,
        bool receiveShadows = true,
        bool? parentCastShadows = null
    )
    {
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var renderer = new Renderer3D(_context);
            var objects = new List<Object3D.Resource>();
            var sceneResources = new List<IDisposable>();
            try
            {
                renderer.Initialize(Width, Height);

                var renderContext = new CompositionContext(MediaTime.Zero);

                var camera = new PerspectiveCamera();
                camera.Position.Value = new Vector3(8, 6, 8);
                camera.Target.Value = new Vector3(0, 0, 0);
                camera.Up.Value = Vector3.UnitY;
                camera.FieldOfView.Value = 50f;
                camera.NearPlane.Value = 0.1f;
                camera.FarPlane.Value = 100f;
                var cameraResource = (PerspectiveCamera.Resource)camera.ToResource(renderContext);
                sceneResources.Add(cameraResource);

                var ground = new Cube3D();
                ground.Width.Value = 20f;
                ground.Height.Value = 0.1f;
                ground.Depth.Value = 20f;
                ground.Position.Value = new Vector3(0, -1.05f, 0);
                ground.ReceiveShadows.Value = true;
                var groundMaterial = new PBRMaterial();
                groundMaterial.Albedo.Value = new Color(255, 180, 180, 180);
                groundMaterial.Roughness.Value = 0.8f;
                groundMaterial.Metallic.Value = 0.0f;
                ground.Material.Value = groundMaterial;
                objects.Add((Cube3D.Resource)ground.ToResource(renderContext));

                objects.Add(
                    CreateShadowSphere(
                        renderContext,
                        new Vector3(0, 0.5f, 0),
                        1.0f,
                        new Color(255, 220, 80, 80),
                        0.3f,
                        0.1f
                    )
                );
                objects.Add(
                    CreateShadowSphere(
                        renderContext,
                        new Vector3(-3, 0.3f, 1),
                        0.7f,
                        new Color(255, 80, 200, 80),
                        0.5f,
                        0.8f
                    )
                );
                objects.Add(
                    CreateShadowSphere(
                        renderContext,
                        new Vector3(2.5f, 0.4f, -1),
                        0.8f,
                        new Color(255, 80, 120, 220),
                        0.2f,
                        0.9f
                    )
                );

                if (!receiveShadows)
                {
                    foreach (Object3D.Resource obj in objects)
                    {
                        Object3D original = obj.RequireOriginal();
                        original.ReceiveShadows.Value = false;
                        bool versionBumped = false;
                        obj.Reconcile(original, renderContext, ref versionBumped);
                    }
                }
                if (parentCastShadows is { } parentCasts)
                {
                    var group = new Group3D();
                    group.CastShadows.Value = parentCasts;
                    foreach (Object3D.Resource obj in objects)
                    {
                        group.Children.Add(obj.RequireOriginal());
                        obj.Dispose();
                    }
                    objects.Clear();
                    objects.Add((Group3D.Resource)group.ToResource(renderContext));
                }
                var lightModels = new List<Light3D>();
                configureLights(lightModels);
                if (!castShadows)
                {
                    // Re-render the identical rig with shadow casting forced off so the caller can diff the
                    // two frames; that diff is what gates that shadows actually darken the receiver.
                    foreach (Light3D light in lightModels)
                    {
                        light.CastsShadow.Value = false;
                    }
                }
                var lights = lightModels.Select(l => (Light3D.Resource)l.ToResource(renderContext)).ToList();
                sceneResources.AddRange(lights);

                renderer.Render(
                    renderContext,
                    cameraResource,
                    objects,
                    lights,
                    new Color(255, 40, 50, 60),
                    Colors.White,
                    0.15f
                );

                return renderer.DownloadPixels();
            }
            finally
            {
                DisposeAll(objects, sceneResources, renderer);
            }
        });
    }

    private static Sphere3D.Resource CreateShadowSphere(
        CompositionContext renderContext,
        Vector3 position,
        float radius,
        Color albedo,
        float roughness,
        float metallic
    )
    {
        var sphere = new Sphere3D();
        sphere.Position.Value = position;
        sphere.Radius.Value = radius;
        sphere.Segments.Value = 32;
        sphere.Rings.Value = 16;
        sphere.CastShadows.Value = true;

        var material = new PBRMaterial();
        material.Albedo.Value = albedo;
        material.Roughness.Value = roughness;
        material.Metallic.Value = metallic;
        sphere.Material.Value = material;

        return (Sphere3D.Resource)sphere.ToResource(renderContext);
    }

    /// <summary>
    /// Releases every per-render resource the test owns. The camera/light/object resources created via
    /// <c>ToResource</c> are not owned by <see cref="Renderer3D"/>, so a failed render must not leak them
    /// into later tests that share the same graphics context.
    /// </summary>
    private static void DisposeAll(
        List<Object3D.Resource> objects,
        List<IDisposable> sceneResources,
        Renderer3D renderer
    )
    {
        foreach (var obj in objects)
        {
            obj.Dispose();
        }

        foreach (IDisposable res in sceneResources)
        {
            res.Dispose();
        }

        renderer.Dispose();
    }

    /// <summary>
    /// Asserts that the downloaded RGBA16Float framebuffer is non-empty, correctly sized, and
    /// contains lit, non-uniform content (i.e. the scene actually rendered, not a blank buffer).
    /// </summary>
    private static void AssertLitFramebuffer(byte[] pixels)
    {
        const int bytesPerPixel = 8; // 4 × Half (RGBA16Float)
        int pixelCount = Width * Height;

        Assert.That(
            pixels.Length,
            Is.EqualTo(pixelCount * bytesPerPixel),
            "Framebuffer must be the full RGBA16Float surface."
        );

        float maxLuma = 0f;
        long litPixels = 0;
        bool sawVariation = false;
        float firstLuma = float.NaN;

        for (int i = 0; i < pixelCount; i++)
        {
            int off = i * bytesPerPixel;
            float luma = Luma(pixels, off);
            if (luma > maxLuma)
                maxLuma = luma;

            // Above the dark clear color: counts as a "lit" (foreground/shaded) pixel.
            if (luma > 0.05f)
                litPixels++;

            if (float.IsNaN(firstLuma))
            {
                firstLuma = luma;
            }
            else if (!sawVariation && MathF.Abs(luma - firstLuma) > 0.01f)
            {
                sawVariation = true;
            }
        }

        // A real PBR-grid / multi-light render brightly lights well over 10% of the surface and peaks
        // far above the dark clear color. Discriminate it from a corrupt frame (mostly-black with a few
        // stray lit/noise pixels) by requiring a meaningful lit FRACTION and a high peak luma, not just
        // a single lit pixel or any two pixels differing.
        Assert.That(
            maxLuma,
            Is.GreaterThan(0.5f),
            $"Framebuffer peak luma {maxLuma:F3} is too dark: nothing appears to have been brightly lit/rendered."
        );
        Assert.That(
            litPixels,
            Is.GreaterThan(pixelCount / 10),
            $"Only {litPixels} of {pixelCount} pixels are above background (< 10%): the rendered geometry "
                + "does not cover enough of the surface to be a real scene."
        );
        Assert.That(
            sawVariation,
            Is.True,
            "Framebuffer is uniform: the scene did not render distinct geometry against the background."
        );
    }

    /// <summary>
    /// Asserts that casting shadows visibly darkens the receiver against the same scene with
    /// <see cref="Light3D.CastsShadow"/> off, which a lit, non-uniform frame alone would not show.
    /// </summary>
    private static void AssertShadowsDarkenReceiver(byte[] shadowed, byte[] unshadowed)
    {
        const int bytesPerPixel = 8; // 4 × Half (RGBA16Float)
        int pixelCount = Width * Height;

        Assert.That(
            shadowed.Length,
            Is.EqualTo(unshadowed.Length),
            "Shadowed and shadow-disabled frames must be the same surface size to diff."
        );

        long darkenedPixels = 0;
        double totalLumaDelta = 0;

        for (int i = 0; i < pixelCount; i++)
        {
            int off = i * bytesPerPixel;
            float delta = Luma(unshadowed, off) - Luma(shadowed, off); // positive => shadow darkened it
            totalLumaDelta += delta;
            if (delta > 0.05f)
                darkenedPixels++;
        }

        // A working shadow map darkens a contiguous receiver region (the ground under the spheres) —
        // thousands of pixels here — whereas a scene that ignores shadows differs only by GPU noise.
        // Require both a darker aggregate and a sizeable darkened area to separate the two.
        Assert.That(
            totalLumaDelta,
            Is.GreaterThan(0.0),
            "The shadow-enabled frame is not darker overall than the shadow-disabled frame: "
                + "shadow casting appears to have no effect."
        );
        Assert.That(
            darkenedPixels,
            Is.GreaterThan(pixelCount / 500),
            $"Only {darkenedPixels} of {pixelCount} pixels were darkened by enabling shadows: the shadow map "
                + "appears to be ignored or never sampled."
        );
    }

    /// <summary>
    /// Asserts the metallic/roughness sweep actually drives appearance: the varying-material grid must
    /// differ meaningfully from the same grid drawn with one fixed material. If PBRMaterial stopped
    /// applying Metallic/Roughness, both renders would be identical and this would fail.
    /// </summary>
    private static void AssertMaterialVariation(byte[] varied, byte[] uniform)
    {
        const int bytesPerPixel = 8; // 4 × Half (RGBA16Float)
        int pixelCount = Width * Height;

        Assert.That(
            varied.Length,
            Is.EqualTo(uniform.Length),
            "Varying- and uniform-material frames must be the same surface size to diff."
        );

        long differingPixels = 0;
        for (int i = 0; i < pixelCount; i++)
        {
            int off = i * bytesPerPixel;
            if (MathF.Abs(Luma(varied, off) - Luma(uniform, off)) > 0.05f)
            {
                differingPixels++;
            }
        }

        Assert.That(
            differingPixels,
            Is.GreaterThan(pixelCount / 500),
            $"Only {differingPixels} of {pixelCount} pixels differ between the varying- and uniform-material "
                + "grids: Metallic/Roughness appear not to affect the render."
        );
    }

    private static float Luma(byte[] pixels, int byteOffset)
    {
        float r = (float)BitConverter.ToHalf(pixels, byteOffset);
        float g = (float)BitConverter.ToHalf(pixels, byteOffset + 2);
        float b = (float)BitConverter.ToHalf(pixels, byteOffset + 4);
        return 0.2126f * r + 0.7152f * g + 0.0722f * b;
    }
}
