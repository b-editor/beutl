using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class PBRAlphaCutoutTests
{
    private const int Size = 128;
    private const float CameraDistance = 4.8284271f;

    private IGraphicsContext _context = null!;
    private DirectoryInfo _directory = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _context = GpuTestEnvironment.EnsureAvailable();
        _directory = Directory.CreateTempSubdirectory("beutl-pbr-cutout-");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _directory.Delete(true);
    }

    [TestCase(1)]
    [TestCase(4)]
    public void Holes_show_the_object_behind_and_kept_texels_show_the_lit_color(int sampleCount)
    {
        ImageTextureSource map = CreateMap("half.png", 2, 1, [(255, 255, 255, 0), (255, 255, 255, 255)]);
        (byte[] pixels, int samples) = RenderHolesScene(map, cutoff: 0.5f, sampleCount);
        Assert.That(samples, Is.EqualTo(sampleCount));

        Vector4 left = ReadPixel(pixels, Size, 48, 64);
        Vector4 right = ReadPixel(pixels, Size, 80, 64);
        TestContext.Out.WriteLine($"Samples {sampleCount}: left {left}, right {right}");
        Assert.Multiple(() =>
        {
            Assert.That(left.X, Is.GreaterThan(0.9f), "The transparent half shows the red object behind it.");
            Assert.That(left.Y, Is.LessThan(0.1f));
            Assert.That(right.X, Is.GreaterThan(0.9f), "The kept half shows the lit white surface.");
            Assert.That(right.Y, Is.GreaterThan(0.9f));
            Assert.That(right.Z, Is.GreaterThan(0.9f));
        });
    }

    [Test]
    public void Msaa_diagonal_alpha_edge_has_partial_pixels_and_no_dark_fringe()
    {
        ImageTextureSource map = CreateMap("edge.png", 256, 256, (x, y) =>
        {
            byte alpha = (byte)MathF.Round(Math.Clamp((x - y) / 8f + 0.5f, 0f, 1f) * 255);
            return ((byte)255, (byte)255, (byte)255, alpha);
        });
        (byte[] pixels, int samples) = RenderDiagonalEdge(map, sampleCount: 4);
        Assert.That(samples, Is.EqualTo(4));

        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        var partialValues = new SortedSet<float>();
        int edgeRows = 0;
        int rowsWithPartial = 0;
        for (int y = 35; y <= 92; y++)
        {
            edgeRows++;
            bool rowHasPartial = false;
            for (int x = y - 2; x <= y + 2; x++)
            {
                float red = ReadColor(values, Size, x, y).X;
                if (red > 0.1f && red < 0.9f)
                {
                    rowHasPartial = true;
                    partialValues.Add(MathF.Round(red, 3));
                }
            }
            if (rowHasPartial)
                rowsWithPartial++;
        }

        int dark = 0;
        Vector4 darkest = Vector4.One;
        for (int y = 34; y <= 93; y++)
        {
            for (int x = 34; x <= 93; x++)
            {
                Vector4 color = ReadColor(values, Size, x, y);
                // Both the lit surface and the white background have full green.
                if (color.Y < 0.98f)
                {
                    dark++;
                    if (color.Y < darkest.Y)
                        darkest = color;
                }
            }
        }

        TestContext.Out.WriteLine(
            $"Edge: partial rows {rowsWithPartial}/{edgeRows}, values {string.Join(", ", partialValues.Take(8))}, dark {dark}, darkest {darkest}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(partialValues, Has.Count.GreaterThan(0), "Expected partial edge pixels.");
            Assert.That(rowsWithPartial, Is.GreaterThanOrEqualTo(edgeRows / 2));
            Assert.That(dark, Is.Zero, "No pixel is darker than both the surface and the background beside it.");
        });
    }

    // Without a map the color's own alpha decides for the whole surface. A kept surface shows its full color.
    [TestCase(100, 0f)]
    [TestCase(200, 1f)]
    public void Without_a_map_the_alpha_of_the_color_keeps_or_drops_the_surface(int alpha, float green)
    {
        var material = new PBRMaterial
        {
            Albedo = { Value = new Color((byte)alpha, 255, 255, 255) },
            AlphaCutoff = { Value = 0.5f },
        };
        (byte[] pixels, _) = RenderInFrontOfRed(material, sampleCount: 4);

        Vector4 center = ReadPixel(pixels, Size, 64, 64);
        Assert.Multiple(() =>
        {
            Assert.That(center.X, Is.EqualTo(1f).Within(0.02f));
            Assert.That(center.Y, Is.EqualTo(green).Within(0.02f));
        });
    }

    [Test]
    public void Repeating_map_cuts_every_repetition()
    {
        // Texel (0, 0) is transparent; the other three texels of each 2x2 tile are opaque.
        ImageTextureSource map = CreateMap(
            "tile.png",
            2,
            2,
            [(255, 255, 255, 0), (255, 255, 255, 255), (255, 255, 255, 255), (255, 255, 255, 255)]
        );
        var material = new PBRMaterial { AlbedoMap = { Value = map }, AlphaCutoff = { Value = 0.5f } };
        ModelMesh mesh = CreateFacingCameraQuad(3f, 3f, uvMax: 3f);
        var quad = new MeshObject3D { Mesh = { Value = mesh }, Material = { Value = material } };
        byte[] pixels = RenderObjects(
            [quad],
            [],
            new Vector3(0, 0, -CameraDistance),
            Vector3.Zero,
            -Vector3.UnitY,
            Colors.Red,
            Colors.White,
            1f,
            sampleCount: 1
        );

        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int holes = 0;
        int kept = 0;
        for (int tileY = 0; tileY < 3; tileY++)
        {
            for (int tileX = 0; tileX < 3; tileX++)
            {
                int tileHoles = 0;
                int tileKept = 0;
                for (int qy = 0; qy < 2; qy++)
                {
                    for (int qx = 0; qx < 2; qx++)
                    {
                        int sampleX = 16 + (int)MathF.Round((tileX + 0.25f + qx * 0.5f) * 32f);
                        int sampleY = 16 + (int)MathF.Round((tileY + 0.25f + qy * 0.5f) * 32f);
                        Vector4 color = ReadColor(values, Size, sampleX, sampleY);
                        if (color.X > 0.9f && color.Y < 0.1f && color.Z < 0.1f)
                        {
                            tileHoles++;
                            holes++;
                        }
                        else if (color.X > 0.9f && color.Y > 0.9f && color.Z > 0.9f)
                        {
                            tileKept++;
                            kept++;
                        }
                    }
                }

                Assert.That(tileHoles, Is.EqualTo(1), $"Tile ({tileX}, {tileY}) has one transparent texel.");
                Assert.That(tileKept, Is.EqualTo(3), $"Tile ({tileX}, {tileY}) has three opaque texels.");
            }
        }

        TestContext.Out.WriteLine($"Repeating map: holes {holes}, kept {kept}");
        Assert.Multiple(() =>
        {
            Assert.That(holes, Is.EqualTo(9));
            Assert.That(kept, Is.EqualTo(27));
        });
    }

    [Test]
    public void Cutoff_zero_with_a_transparent_map_renders_like_the_same_colors_with_opaque_alpha()
    {
        ImageTextureSource transparent = CreateMap("transparent-colors.png", 2, 1, [(255, 0, 0, 0), (0, 255, 0, 0)]);
        ImageTextureSource opaque = CreateMap("opaque-colors.png", 2, 1, [(255, 0, 0, 255), (0, 255, 0, 255)]);
        byte[] before = RenderMapPlane(transparent);
        byte[] after = RenderMapPlane(opaque);

        Assert.That(after, Is.EqualTo(before));
    }

    [Test]
    public void Double_sided_draws_a_plane_from_behind_lit_by_a_light_on_the_viewer_side()
    {
        byte[] front = RenderLitPlane(doubleSided: false, front: true);
        byte[] backOff = RenderLitPlane(doubleSided: false, front: false);
        byte[] backOn = RenderLitPlane(doubleSided: true, front: false);

        Vector4 frontCenter = ReadPixel(front, Size, 64, 64);
        Vector4 offCenter = ReadPixel(backOff, Size, 64, 64);
        Vector4 onCenter = ReadPixel(backOn, Size, 64, 64);
        TestContext.Out.WriteLine($"Front {frontCenter}, back off {offCenter}, back on {onCenter}");
        Assert.Multiple(() =>
        {
            Assert.That(onCenter.X, Is.GreaterThan(0.9f), "A double-sided plane seen from behind is drawn and lit.");
            Assert.That(onCenter.Y, Is.GreaterThan(0.9f));
            Assert.That(onCenter.Z, Is.GreaterThan(0.9f));
            Assert.That(
                frontCenter.Y,
                Is.EqualTo(onCenter.Y).Within(0.02f),
                "Front and back have the same brightness."
            );
            Assert.That(offCenter.Z, Is.GreaterThan(0.9f), "A one-sided plane is culled from behind.");
            Assert.That(offCenter.X, Is.LessThan(0.1f));
            Assert.That(offCenter.Y, Is.LessThan(0.1f));
        });
    }

    // A mirroring scale reverses the winding, so what the rasterizer calls a front face is the back of the surface.
    [TestCase(true)]
    [TestCase(false)]
    public void Double_sided_lights_a_mirrored_plane_as_the_plain_one(bool front)
    {
        Vector4 plain = ReadPixel(RenderLitPlane(doubleSided: true, front), Size, 64, 64);
        Vector4 mirrored = ReadPixel(RenderLitPlane(doubleSided: true, front, mirrored: true), Size, 64, 64);

        Assert.Multiple(() =>
        {
            Assert.That(plain.Y, Is.GreaterThan(0.9f));
            Assert.That(mirrored.Y, Is.EqualTo(plain.Y).Within(0.02f));
        });
    }

    [TestCase("Directional")]
    [TestCase("Spot")]
    [TestCase("Point")]
    public void Cutout_caster_with_a_repeating_map_casts_a_smaller_shadow(string lightType)
    {
        ImageTextureSource opaque = CreateMap("white.png", 2, 1, [(255, 255, 255, 255), (255, 255, 255, 255)]);
        ImageTextureSource half = CreateMap("repeating.png", 2, 1, [(255, 255, 255, 0), (255, 255, 255, 255)]);
        int whole = RenderShadowCount(lightType, opaque);
        int cutout = RenderShadowCount(lightType, half);
        TestContext.Out.WriteLine($"{lightType}: whole {whole}, cutout {cutout}");
        Assert.Multiple(() =>
        {
            Assert.That(whole, Is.GreaterThan(500), "An opaque caster casts its whole shadow.");
            Assert.That(cutout, Is.GreaterThan(whole / 5), "The cut-out caster still casts part of its shadow.");
            Assert.That(cutout, Is.LessThan(whole * 7 / 10), "The repeating transparent texels cut the shadow.");
        });
    }

    [Test]
    public void Switching_one_material_resource_between_variants_renders_like_fresh_materials()
    {
        ImageTextureSource map = CreateMap("switch.png", 2, 1, [(255, 255, 255, 0), (255, 255, 255, 255)]);
        (float Cutoff, bool DoubleSided)[] frames =
        [
            (0f, false),
            (0.5f, false),
            (0.5f, true),
            (0f, true),
            (0f, false),
            (0.5f, false),
            (0.5f, true),
            (0.5f, false),
        ];

        byte[][] rendered = GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);
            using var cameraResource = CreateCamera(composition, front: true);
            var far = new Plane3D
            {
                Width = { Value = 2f },
                Height = { Value = 2f },
                Rotation = { Value = new Vector3(90, 0, 0) },
                Position = { Value = new Vector3(0, 0, 1) },
                Material = { Value = new PBRMaterial { Albedo = { Value = Colors.Red } } },
            };
            using var farResource = (Object3D.Resource)far.ToResource(composition);

            var material = new PBRMaterial { AlbedoMap = { Value = map } };
            using var materialResource = (PBRMaterial.Resource)material.ToResource(composition);
            using var nearResource = (Object3D.Resource)
                new Plane3D
                {
                    Width = { Value = 2f },
                    Height = { Value = 2f },
                    Rotation = { Value = new Vector3(90, 0, 0) },
                }.ToResource(composition);
            nearResource.Material = materialResource;

            var results = new List<byte[]>();
            foreach ((float cutoff, bool doubleSided) in frames)
            {
                material.AlphaCutoff.Value = cutoff;
                material.DoubleSided.Value = doubleSided;
                bool changed = false;
                materialResource.Reconcile(material, composition, ref changed);
                renderer.Render(
                    composition,
                    cameraResource,
                    [nearResource, farResource],
                    [],
                    Colors.Black,
                    Colors.White,
                    1f
                );
                byte[] actual = renderer.DownloadPixels();

                var freshMaterial = new PBRMaterial
                {
                    AlbedoMap = { Value = map },
                    AlphaCutoff = { Value = cutoff },
                    DoubleSided = { Value = doubleSided },
                };
                var freshNear = new Plane3D
                {
                    Width = { Value = 2f },
                    Height = { Value = 2f },
                    Rotation = { Value = new Vector3(90, 0, 0) },
                    Material = { Value = freshMaterial },
                };
                using var freshResource = (Object3D.Resource)freshNear.ToResource(composition);
                renderer.Render(
                    composition,
                    cameraResource,
                    [freshResource, farResource],
                    [],
                    Colors.Black,
                    Colors.White,
                    1f
                );
                byte[] expected = renderer.DownloadPixels();
                Assert.That(
                    actual,
                    Is.EqualTo(expected),
                    $"Frame cutoff={cutoff}, doubleSided={doubleSided} must match a fresh material."
                );
                results.Add(actual);
            }
            return results.ToArray();
        });

        Vector4 cutoff0 = ReadPixel(rendered[0], Size, 48, 64);
        Vector4 cutoffHalf = ReadPixel(rendered[1], Size, 48, 64);
        TestContext.Out.WriteLine($"Switched: cutoff 0 left {cutoff0}, cutoff 0.5 left {cutoffHalf}");
        Assert.Multiple(() =>
        {
            Assert.That(cutoff0.Y, Is.GreaterThan(0.9f), "With cutoff 0 the transparent half is drawn opaque.");
            Assert.That(
                cutoffHalf.X,
                Is.GreaterThan(0.9f),
                "With cutoff 0.5 the transparent half shows the red plane."
            );
            Assert.That(cutoffHalf.Y, Is.LessThan(0.1f));
        });
    }

    private (byte[] Pixels, int Samples) RenderHolesScene(ImageTextureSource map, float cutoff, int sampleCount) =>
        RenderInFrontOfRed(
            new PBRMaterial { AlbedoMap = { Value = map }, AlphaCutoff = { Value = cutoff } },
            sampleCount
        );

    private (byte[] Pixels, int Samples) RenderInFrontOfRed(PBRMaterial material, int sampleCount)
    {
        var near = new Plane3D
        {
            Width = { Value = 2f },
            Height = { Value = 2f },
            Rotation = { Value = new Vector3(90, 0, 0) },
            Material = { Value = material },
        };
        var far = new Plane3D
        {
            Width = { Value = 2f },
            Height = { Value = 2f },
            Rotation = { Value = new Vector3(90, 0, 0) },
            Position = { Value = new Vector3(0, 0, 1) },
            Material = { Value = new PBRMaterial { Albedo = { Value = Colors.Red } } },
        };
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context, sampleCount);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);
            using var cameraResource = CreateCamera(composition, front: true);
            using var nearResource = (Object3D.Resource)near.ToResource(composition);
            using var farResource = (Object3D.Resource)far.ToResource(composition);
            renderer.Render(
                composition,
                cameraResource,
                [nearResource, farResource],
                [],
                Colors.Black,
                Colors.White,
                1f
            );
            return (renderer.DownloadPixels(), renderer.SampleCount);
        });
    }

    private (byte[] Pixels, int Samples) RenderDiagonalEdge(ImageTextureSource map, int sampleCount)
    {
        var plane = new Plane3D
        {
            Width = { Value = 2f },
            Height = { Value = 2f },
            Rotation = { Value = new Vector3(90, 0, 0) },
            Material =
            {
                Value = new PBRMaterial
                {
                    Albedo = { Value = Color.FromRgb(0, 255, 0) },
                    AlbedoMap = { Value = map },
                    AlphaCutoff = { Value = 0.5f },
                },
            },
        };
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context, sampleCount);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);
            using var cameraResource = CreateCamera(composition, front: true);
            using var planeResource = (Object3D.Resource)plane.ToResource(composition);
            renderer.Render(composition, cameraResource, [planeResource], [], Colors.White, Colors.White, 1f);
            return (renderer.DownloadPixels(), renderer.SampleCount);
        });
    }

    private byte[] RenderMapPlane(ImageTextureSource map)
    {
        var plane = new Plane3D
        {
            Width = { Value = 2f },
            Height = { Value = 2f },
            Rotation = { Value = new Vector3(90, 0, 0) },
            Material = { Value = new PBRMaterial { AlbedoMap = { Value = map } } },
        };
        return RenderObjects(
            [plane],
            [],
            new Vector3(0, 0, -CameraDistance),
            Vector3.Zero,
            -Vector3.UnitY,
            Colors.Black,
            Colors.White,
            1f,
            sampleCount: 1
        );
    }

    private byte[] RenderLitPlane(bool doubleSided, bool front, bool mirrored = false)
    {
        var plane = new Plane3D
        {
            Width = { Value = 2f },
            Height = { Value = 2f },
            Scale = { Value = new Vector3(mirrored ? -1 : 1, 1, 1) },
            Rotation = { Value = new Vector3(90, 0, 0) },
            Material =
            {
                Value = new PBRMaterial
                {
                    Albedo = { Value = Colors.White },
                    Roughness = { Value = 0.8f },
                    DoubleSided = { Value = doubleSided },
                },
            },
        };
        var light = new DirectionalLight3D
        {
            Direction = { Value = front ? Vector3.UnitZ : -Vector3.UnitZ },
            Intensity = { Value = 2f },
        };
        Vector3 cameraPosition = new(0, 0, front ? -CameraDistance : CameraDistance);
        return RenderObjects(
            [plane],
            [light],
            cameraPosition,
            Vector3.Zero,
            -Vector3.UnitY,
            new Color(255, 0, 0, 255),
            Colors.Black,
            0f,
            sampleCount: 1
        );
    }

    private int RenderShadowCount(string lightType, ImageTextureSource map)
    {
        var material = new PBRMaterial
        {
            AlbedoMap = { Value = map },
            AlphaCutoff = { Value = 0.5f },
            DoubleSided = { Value = true },
        };
        ModelMesh mesh = CreateGroundQuad(6f, 6f, uvMax: 3f);
        var caster = new MeshObject3D
        {
            Position = { Value = new Vector3(0, 3, 0) },
            CastShadows = { Value = true },
            Mesh = { Value = mesh },
            Material = { Value = material },
        };
        var ground = new Cube3D
        {
            Width = { Value = 20f },
            Height = { Value = 0.1f },
            Depth = { Value = 20f },
            Position = { Value = new Vector3(0, -1.05f, 0) },
            ReceiveShadows = { Value = true },
            Material =
            {
                Value = new PBRMaterial
                {
                    Albedo = { Value = new Color(255, 180, 180, 180) },
                    Roughness = { Value = 0.8f },
                },
            },
        };
        Light3D light = CreateShadowLight(lightType);

        byte[] shadowed = RenderObjects(
            [ground, caster],
            [light],
            new Vector3(8, 10, 8),
            Vector3.Zero,
            Vector3.UnitY,
            new Color(255, 40, 50, 60),
            Colors.White,
            0.15f,
            sampleCount: 1,
            width: 600,
            height: 400,
            castShadows: true
        );
        Light3D unshadowedLight = CreateShadowLight(lightType);
        unshadowedLight.CastsShadow.Value = false;
        byte[] lit = RenderObjects(
            [ground, caster],
            [unshadowedLight],
            new Vector3(8, 10, 8),
            Vector3.Zero,
            Vector3.UnitY,
            new Color(255, 40, 50, 60),
            Colors.White,
            0.15f,
            sampleCount: 1,
            width: 600,
            height: 400,
            castShadows: false
        );
        return CountDarkenedPixels(shadowed, lit, 600, 400);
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

    private static int CountDarkenedPixels(byte[] shadowed, byte[] unshadowed, int width, int height)
    {
        ReadOnlySpan<Half> s = MemoryMarshal.Cast<byte, Half>(shadowed);
        ReadOnlySpan<Half> u = MemoryMarshal.Cast<byte, Half>(unshadowed);
        int darkened = 0;
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            float sl = 0.2126f * (float)s[o] + 0.7152f * (float)s[o + 1] + 0.0722f * (float)s[o + 2];
            float ul = 0.2126f * (float)u[o] + 0.7152f * (float)u[o + 1] + 0.0722f * (float)u[o + 2];
            if (ul - sl > 0.05f)
                darkened++;
        }
        return darkened;
    }

    private byte[] RenderObjects(
        IReadOnlyList<Object3D> objects,
        IReadOnlyList<Light3D> lights,
        Vector3 cameraPosition,
        Vector3 cameraTarget,
        Vector3 cameraUp,
        Color background,
        Color ambient,
        float ambientIntensity,
        int sampleCount,
        int width = Size,
        int height = Size,
        bool castShadows = true
    )
    {
        foreach (Light3D light in lights)
            light.CastsShadow.Value = castShadows;
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context, sampleCount);
            renderer.Initialize(width, height);
            var composition = new CompositionContext(MediaTime.Zero);
            var camera = new PerspectiveCamera
            {
                Position = { Value = cameraPosition },
                Target = { Value = cameraTarget },
                Up = { Value = cameraUp },
                FieldOfView = { Value = 45f },
                NearPlane = { Value = 0.1f },
                FarPlane = { Value = 100f },
            };
            using var cameraResource = (PerspectiveCamera.Resource)camera.ToResource(composition);
            var objectResources = new List<Object3D.Resource>();
            var lightResources = new List<Light3D.Resource>();
            try
            {
                foreach (Object3D obj in objects)
                    objectResources.Add((Object3D.Resource)obj.ToResource(composition));
                foreach (Light3D light in lights)
                    lightResources.Add((Light3D.Resource)light.ToResource(composition));
                renderer.Render(
                    composition,
                    cameraResource,
                    objectResources,
                    lightResources,
                    background,
                    ambient,
                    ambientIntensity
                );
                return renderer.DownloadPixels();
            }
            finally
            {
                foreach (Object3D.Resource obj in objectResources)
                    obj.Dispose();
                foreach (Light3D.Resource light in lightResources)
                    light.Dispose();
            }
        });
    }

    private static PerspectiveCamera.Resource CreateCamera(CompositionContext composition, bool front)
    {
        var camera = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, front ? -CameraDistance : CameraDistance) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 45f },
            NearPlane = { Value = 0.1f },
            FarPlane = { Value = 100f },
        };
        return (PerspectiveCamera.Resource)camera.ToResource(composition);
    }

    private static ModelMesh CreateFacingCameraQuad(float width, float height, float uvMax)
    {
        float halfW = width / 2;
        float halfH = height / 2;
        var vertices = new[]
        {
            new Vertex3D(new Vector3(-halfW, -halfH, 0), new Vector3(0, 0, -1), new Vector2(0, 0)),
            new Vertex3D(new Vector3(halfW, -halfH, 0), new Vector3(0, 0, -1), new Vector2(uvMax, 0)),
            new Vertex3D(new Vector3(halfW, halfH, 0), new Vector3(0, 0, -1), new Vector2(uvMax, uvMax)),
            new Vertex3D(new Vector3(-halfW, halfH, 0), new Vector3(0, 0, -1), new Vector2(0, uvMax)),
        };
        return CreateMesh(vertices, [0u, 1, 2, 0, 2, 3]);
    }

    private static ModelMesh CreateGroundQuad(float width, float depth, float uvMax)
    {
        float halfW = width / 2;
        float halfD = depth / 2;
        var vertices = new[]
        {
            new Vertex3D(new Vector3(-halfW, 0, halfD), new Vector3(0, -1, 0), new Vector2(0, 0)),
            new Vertex3D(new Vector3(halfW, 0, halfD), new Vector3(0, -1, 0), new Vector2(uvMax, 0)),
            new Vertex3D(new Vector3(halfW, 0, -halfD), new Vector3(0, -1, 0), new Vector2(uvMax, uvMax)),
            new Vertex3D(new Vector3(-halfW, 0, -halfD), new Vector3(0, -1, 0), new Vector2(0, uvMax)),
        };
        return CreateMesh(vertices, [0u, 1, 2, 0, 2, 3]);
    }

    private static ModelMesh CreateMesh(Vertex3D[] vertices, uint[] indices)
    {
        var mesh = new ModelMesh { Vertices = { Value = [.. vertices] }, Indices = { Value = [.. indices] } };
        return mesh;
    }

    private ImageTextureSource CreateMap(string name, int width, int height, (byte R, byte G, byte B, byte A)[] pixels)
    {
        return CreateMap(name, width, height, (x, y) => pixels[y * width + x]);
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
            for (int x = 0; x < width; x++)
            {
                var p = pixelAt(x, y);
                bitmap.SetPixel(x, y, new SKColor(p.R, p.G, p.B, p.A));
            }
            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        var image = new ImageSource();
        image.ReadFrom(new Uri(path));
        return new ImageTextureSource { Source = { Value = image } };
    }

    private static Vector4 ReadPixel(byte[] pixels, int width, int x, int y) =>
        ReadColor(MemoryMarshal.Cast<byte, Half>(pixels), width, x, y);

    private static Vector4 ReadColor(ReadOnlySpan<Half> values, int width, int x, int y)
    {
        int i = (y * width + x) * 4;
        return new Vector4((float)values[i], (float)values[i + 1], (float)values[i + 2], (float)values[i + 3]);
    }
}
