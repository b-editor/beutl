using System.Numerics;
using System.Runtime.InteropServices;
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

[TestFixture]
[NonParallelizable]
public sealed class TransparentMaterialTests
{
    private const int Size = 128;
    private const float CameraDistance = 4.8284271f;
    private static readonly Color s_background = Color.FromRgb(40, 120, 200);

    private IGraphicsContext _context = null!;
    private DirectoryInfo _directory = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _context = GpuTestEnvironment.EnsureAvailable();
        _directory = Directory.CreateTempSubdirectory("beutl-transparent-material-");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _directory.Delete(true);
    }

    [TestCase(0f)]
    [TestCase(0.5f)]
    [TestCase(1f)]
    public void Opacity_premultiplies_the_lit_color_over_the_background(float opacity)
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = opacity },
        };

        byte[] pixels = RenderPlane(material, s_background, [], Colors.White, 1f, sampleCount: 1);
        Vector4 pixel = ReadCenter(pixels);
        Vector4 expected = ExpectedOverBackground(material, s_background, opacity, Colors.White, 1f);
        TestContext.Out.WriteLine($"Opacity {opacity}: pixel {pixel}, expected {expected}");
        Assert.Multiple(() =>
        {
            Assert.That(pixel.X, Is.EqualTo(expected.X).Within(0.01f), "red");
            Assert.That(pixel.Y, Is.EqualTo(expected.Y).Within(0.01f), "green");
            Assert.That(pixel.Z, Is.EqualTo(expected.Z).Within(0.01f), "blue");
            Assert.That(pixel.W, Is.EqualTo(expected.W).Within(0.01f), "alpha");
            if (opacity == 0f)
            {
                Vector3 background = s_background.ToLinearPremultiplied().AsVector3();
                Assert.That(Vector3.Distance(pixel.AsVector3(), background), Is.LessThan(0.03f),
                    "At opacity 0 the material adds almost nothing.");
            }
            else if (opacity == 1f)
            {
                Assert.That(Vector3.Distance(pixel.AsVector3(), Vector3.One), Is.LessThan(0.01f),
                    "At opacity 1 the background is gone.");
            }

            Assert.That(pixel.Y, Is.GreaterThanOrEqualTo(-0.01f));
        });
    }

    [Test]
    public void Color_alpha_counts_once_with_a_highlight()
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Color.FromArgb(128, 255, 220, 180) },
            Opacity = { Value = 0.7f },
        };
        var light = new DirectionalLight3D
        {
            Direction = { Value = Vector3.UnitZ },
            Color = { Value = Colors.White },
            Intensity = { Value = 1f },
        };

        byte[] pixels = RenderPlane(material, s_background, [light], Colors.White, 1f, sampleCount: 1);
        Vector4 pixel = ReadCenter(pixels);
        Vector4 expected = ExpectedOverBackground(material, s_background, 0.7f, Colors.White, 1f, light: light);
        TestContext.Out.WriteLine($"Color alpha 0.5: pixel {pixel}, expected {expected}");
        Assert.Multiple(() =>
        {
            Assert.That(pixel.X, Is.EqualTo(expected.X).Within(0.01f), "red");
            Assert.That(pixel.Y, Is.EqualTo(expected.Y).Within(0.01f), "green");
            Assert.That(pixel.Z, Is.EqualTo(expected.Z).Within(0.01f), "blue");
            Assert.That(pixel.W, Is.EqualTo(expected.W).Within(0.01f), "alpha");
        });
    }

    [TestCase(0)]
    [TestCase(128)]
    [TestCase(255)]
    public void Color_map_alpha_counts_once_and_zero_shows_only_the_background(byte alpha)
    {
        ImageTextureSource map = CreateMap("alpha.png", 1, 1, [(255, 255, 255, alpha)]);
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.7f },
            ColorMap = { Value = map },
        };
        var light = new DirectionalLight3D
        {
            Direction = { Value = Vector3.UnitZ },
            Color = { Value = Colors.White },
            Intensity = { Value = 1f },
        };

        byte[] pixels = RenderPlane(material, s_background, [light], Colors.White, 1f, sampleCount: 1);
        Vector4 pixel = ReadCenter(pixels);
        float premultiplied = alpha / 255f;
        var texColor = new Vector4(premultiplied, premultiplied, premultiplied, premultiplied);
        Vector4 expected = ExpectedOverBackground(
            material, s_background, 0.7f, Colors.White, 1f, texColor, light);
        TestContext.Out.WriteLine($"Map alpha {alpha}: pixel {pixel}, expected {expected}");
        Assert.Multiple(() =>
        {
            Assert.That(pixel.X, Is.EqualTo(expected.X).Within(0.01f), "red");
            Assert.That(pixel.Y, Is.EqualTo(expected.Y).Within(0.01f), "green");
            Assert.That(pixel.Z, Is.EqualTo(expected.Z).Within(0.01f), "blue");
            Assert.That(pixel.W, Is.EqualTo(expected.W).Within(0.01f), "alpha");
            if (alpha == 0)
            {
                Vector4 background = s_background.ToLinearPremultiplied();
                Assert.That(pixel.X, Is.EqualTo(background.X).Within(0.001f),
                    "Alpha 0 shows only the background even under a highlight.");
                Assert.That(pixel.Y, Is.EqualTo(background.Y).Within(0.001f));
                Assert.That(pixel.Z, Is.EqualTo(background.Z).Within(0.001f));
                Assert.That(pixel.W, Is.EqualTo(1f).Within(0.001f));
            }
        });
    }

    [Test]
    public void Directional_highlight_adds_the_same_value_at_low_and_high_opacity()
    {
        var light = new DirectionalLight3D
        {
            Direction = { Value = Vector3.UnitZ },
            Color = { Value = Colors.White },
            Intensity = { Value = 1f },
        };
        Vector3 lightLinear = light.Color.Value.ToLinearPremultiplied().AsVector3() * light.Intensity.Value;

        Vector3[] highlights = [HighlightAtOpacity(0.1f), HighlightAtOpacity(0.9f)];
        TestContext.Out.WriteLine($"Highlights: low {highlights[0]}, high {highlights[1]}");
        Assert.Multiple(() =>
        {
            Assert.That(highlights[0].X, Is.GreaterThan(0.02f), "The highlight must be visible.");
            Assert.That(highlights[0].X, Is.EqualTo(highlights[1].X).Within(0.01f), "red");
            Assert.That(highlights[0].Y, Is.EqualTo(highlights[1].Y).Within(0.01f), "green");
            Assert.That(highlights[0].Z, Is.EqualTo(highlights[1].Z).Within(0.01f), "blue");
        });

        Vector3 HighlightAtOpacity(float opacity)
        {
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = opacity },
            };
            Vector4 lit = ReadCenter(RenderPlane(material, s_background, [light], Colors.White, 1f, sampleCount: 1));
            Vector4 unlit = ReadCenter(RenderPlane(material, s_background, [], Colors.White, 1f, sampleCount: 1));
            Vector4 expectedUnlit = ExpectedOverBackground(material, s_background, opacity, Colors.White, 1f);
            Vector4 expectedLit = ExpectedOverBackground(
                material, s_background, opacity, Colors.White, 1f, light: light);
            Assert.That(lit.X, Is.EqualTo(expectedLit.X).Within(0.01f));
            Assert.That(unlit.X, Is.EqualTo(expectedUnlit.X).Within(0.01f));

            Vector4 added = lit - unlit;
            float f0 = FresnelF0(material.IndexOfRefraction.Value);
            float coverage = opacity + (1f - opacity) * (f0 * 0.5f);
            Vector3 diffuse = material.Color.Value.ToLinearPremultiplied().AsVector3() * lightLinear * coverage;
            return new Vector3(added.X, added.Y, added.Z) - diffuse;
        }
    }

    [Test]
    public void Msaa_keeps_the_center_pixel()
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
        };
        (byte[] onePixel, int oneSamples) = RenderPlaneScene(
            material, s_background, [], Colors.White, 1f, sampleCount: 1);
        (byte[] fourPixels, int fourSamples) = RenderPlaneScene(
            material, s_background, [], Colors.White, 1f, sampleCount: 4);
        Assert.That(oneSamples, Is.EqualTo(1));
        Assert.That(fourSamples, Is.EqualTo(4));

        Vector4 one = ReadCenter(onePixel);
        Vector4 four = ReadCenter(fourPixels);
        TestContext.Out.WriteLine($"MSAA: one {one}, four {four}");
        Assert.Multiple(() =>
        {
            Assert.That(four.X, Is.EqualTo(one.X).Within(0.001f));
            Assert.That(four.Y, Is.EqualTo(one.Y).Within(0.001f));
            Assert.That(four.Z, Is.EqualTo(one.Z).Within(0.001f));
            Assert.That(four.W, Is.EqualTo(one.W).Within(0.001f));
        });
    }

    [Test]
    public void Double_sided_draws_a_pane_from_behind_and_one_sided_does_not()
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
        };
        byte[] offPixels = RenderPlane(
            material, s_background, [], Colors.White, 1f, sampleCount: 1, front: false);
        material.DoubleSided.Value = true;
        byte[] onPixels = RenderPlane(
            material, s_background, [], Colors.White, 1f, sampleCount: 1, front: false);

        Vector4 off = ReadCenter(offPixels);
        Vector4 on = ReadCenter(onPixels);
        Vector4 background = s_background.ToLinearPremultiplied();
        Vector4 expected = ExpectedOverBackground(
            material, s_background, 0.5f, Colors.White, 1f, back: true);
        TestContext.Out.WriteLine($"Behind: off {off}, on {on}, expected {expected}");
        Assert.Multiple(() =>
        {
            Assert.That(off.X, Is.EqualTo(background.X).Within(0.001f), "One-sided pane is culled from behind.");
            Assert.That(off.Y, Is.EqualTo(background.Y).Within(0.001f));
            Assert.That(off.Z, Is.EqualTo(background.Z).Within(0.001f));
            Assert.That(on.X, Is.EqualTo(expected.X).Within(0.01f), "Double-sided pane is drawn from behind.");
            Assert.That(on.Y, Is.EqualTo(expected.Y).Within(0.01f));
            Assert.That(on.Z, Is.EqualTo(expected.Z).Within(0.01f));
            Assert.That(on.W, Is.EqualTo(expected.W).Within(0.01f));
            Assert.That(Vector3.Distance(on.AsVector3(), background.AsVector3()), Is.GreaterThan(0.05f));
        });
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public void Double_sided_plane_matches_the_plain_front_with_mirrored_lights(bool front, bool mirrored)
    {
        Color ambientColor = Colors.White;
        const float ambientIntensity = 0.2f;
        Vector4 plain = ReadCenter(RenderDoubleSidedPane(true, false));
        Vector4 actual = ReadCenter(RenderDoubleSidedPane(front, mirrored));
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.4f },
            DoubleSided = { Value = true },
        };
        var frontLight = new DirectionalLight3D
        {
            Direction = { Value = Vector3.UnitZ },
            Color = { Value = Colors.White },
            Intensity = { Value = 1f },
        };
        Vector4 expected = ExpectedOverBackground(
            material, s_background, 0.4f, ambientColor, ambientIntensity, light: frontLight);
        TestContext.Out.WriteLine($"Front {front}, mirrored {mirrored}: plain {plain}, actual {actual}, expected {expected}");
        Assert.Multiple(() =>
        {
            Assert.That(actual.X, Is.EqualTo(plain.X).Within(0.01f), "red matches the plain front");
            Assert.That(actual.Y, Is.EqualTo(plain.Y).Within(0.01f), "green matches the plain front");
            Assert.That(actual.Z, Is.EqualTo(plain.Z).Within(0.01f), "blue matches the plain front");
            Assert.That(actual.X, Is.EqualTo(expected.X).Within(0.01f), "red matches the lighting formula");
            Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(0.01f), "green matches the lighting formula");
            Assert.That(actual.Z, Is.EqualTo(expected.Z).Within(0.01f), "blue matches the lighting formula");
        });

        byte[] RenderDoubleSidedPane(bool isFront, bool isMirrored)
        {
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0.4f },
                DoubleSided = { Value = true },
            };
            var light = new DirectionalLight3D
            {
                Direction = { Value = isFront ? Vector3.UnitZ : -Vector3.UnitZ },
                Color = { Value = Colors.White },
                Intensity = { Value = 1f },
            };
            return RenderPlane(
                material, s_background, [light], ambientColor, ambientIntensity,
                sampleCount: 1, isFront, isMirrored);
        }
    }

    [Test]
    public void Switching_one_material_resource_between_variants_renders_like_fresh_materials()
    {
        bool[] frames = [false, true, true, false, false, true, false, true];
        byte[][] rendered = GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);
            using var cameraResource = CreateCamera(composition, front: false);
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0.5f },
            };
            using var materialResource = (TransparentMaterial.Resource)material.ToResource(composition);
            using var nearResource = (Object3D.Resource)new Plane3D
            {
                Width = { Value = 2f },
                Height = { Value = 2f },
                Rotation = { Value = new Vector3(90, 0, 0) },
            }.ToResource(composition);
            nearResource.Material = materialResource;

            var results = new List<byte[]>();
            foreach (bool doubleSided in frames)
            {
                material.DoubleSided.Value = doubleSided;
                bool changed = false;
                materialResource.Reconcile(material, composition, ref changed);
                renderer.Render(composition, cameraResource, [nearResource], [], s_background, Colors.White, 1f);
                byte[] actual = renderer.DownloadPixels();

                var freshMaterial = new TransparentMaterial
                {
                    Color = { Value = Colors.White },
                    Opacity = { Value = 0.5f },
                    DoubleSided = { Value = doubleSided },
                };
                var freshPlane = new Plane3D
                {
                    Width = { Value = 2f },
                    Height = { Value = 2f },
                    Rotation = { Value = new Vector3(90, 0, 0) },
                    Material = { Value = freshMaterial },
                };
                using var freshResource = (Object3D.Resource)freshPlane.ToResource(composition);
                renderer.Render(composition, cameraResource, [freshResource], [], s_background, Colors.White, 1f);
                byte[] expected = renderer.DownloadPixels();
                Assert.That(actual, Is.EqualTo(expected),
                    $"Frame doubleSided={doubleSided} must match a fresh material.");
                results.Add(actual);
            }

            return results.ToArray();
        });

        Vector4 background = s_background.ToLinearPremultiplied();
        Vector4 off = ReadCenter(rendered[0]);
        Vector4 on = ReadCenter(rendered[1]);
        TestContext.Out.WriteLine($"Switched: one-sided {off}, double-sided {on}");
        Assert.Multiple(() =>
        {
            Assert.That(off.X, Is.EqualTo(background.X).Within(0.001f));
            Assert.That(off.Y, Is.EqualTo(background.Y).Within(0.001f));
            Assert.That(off.Z, Is.EqualTo(background.Z).Within(0.001f));
            Assert.That(Vector3.Distance(on.AsVector3(), background.AsVector3()), Is.GreaterThan(0.05f));
        });
    }

    private byte[] RenderPlane(
        TransparentMaterial material,
        Color background,
        IReadOnlyList<Light3D> lights,
        Color ambientColor,
        float ambientIntensity,
        int sampleCount,
        bool front = true,
        bool mirrored = false)
    {
        return RenderPlaneScene(
            material, background, lights, ambientColor, ambientIntensity, sampleCount, front, mirrored).Pixels;
    }

    private (byte[] Pixels, int Samples) RenderPlaneScene(
        TransparentMaterial material,
        Color background,
        IReadOnlyList<Light3D> lights,
        Color ambientColor,
        float ambientIntensity,
        int sampleCount,
        bool front = true,
        bool mirrored = false)
    {
        var plane = new Plane3D
        {
            Width = { Value = 2f },
            Height = { Value = 2f },
            Scale = { Value = new Vector3(mirrored ? -1f : 1f, 1f, 1f) },
            Rotation = { Value = new Vector3(90, 0, 0) },
            Material = { Value = material },
        };
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context, sampleCount);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);
            using var cameraResource = CreateCamera(composition, front);
            using var planeResource = (Object3D.Resource)plane.ToResource(composition);
            var lightResources = new List<Light3D.Resource>();
            try
            {
                foreach (Light3D light in lights)
                    lightResources.Add((Light3D.Resource)light.ToResource(composition));
                renderer.Render(composition, cameraResource, [planeResource], lightResources,
                    background, ambientColor, ambientIntensity);
                return (renderer.DownloadPixels(), renderer.SampleCount);
            }
            finally
            {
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

    private static Vector4 ExpectedOverBackground(
        TransparentMaterial material,
        Color background,
        float opacity,
        Color ambientColor,
        float ambientIntensity,
        Vector4? texColor = null,
        DirectionalLight3D? light = null,
        bool back = false)
    {
        Vector4 baseColor = material.Color.Value.ToLinearPremultiplied();
        if (texColor is { } texture)
            baseColor *= texture;
        Vector4 backgroundColor = background.ToLinearPremultiplied();
        Vector4 ambient = ambientColor.ToLinearPremultiplied() * ambientIntensity;
        Vector3 lightDirection = light is null
            ? Vector3.Normalize(new Vector3(0, -1, -1))
            : Vector3.Normalize(light.Direction.Value);
        Vector3 lightColor = light is null
            ? Vector3.One
            : light.Color.Value.ToLinearPremultiplied().AsVector3() * light.Intensity.Value;

        Vector3 normal = back ? Vector3.UnitZ : -Vector3.UnitZ;
        Vector3 view = normal;
        Vector3 toLight = Vector3.Normalize(-lightDirection);
        float f0 = FresnelF0(material.IndexOfRefraction.Value);
        float nDotV = MathF.Max(Vector3.Dot(normal, view), 0f);
        float fresnel = f0 + (1f - f0) * MathF.Pow(1f - nDotV, 5f);
        float nDotL = MathF.Max(Vector3.Dot(normal, toLight), 0f);
        Vector3 half = Vector3.Normalize(view + toLight);
        float nDotH = MathF.Max(Vector3.Dot(normal, half), 0f);
        float roughness = material.Roughness.Value;
        float shininess = MathF.Max(2f / ((roughness * roughness) + 0.001f) - 2f, 1f);
        float spec = MathF.Pow(nDotH, shininess);

        Vector3 baseRgb = baseColor.AsVector3();
        Vector3 diffuse = baseRgb * lightColor * nDotL;
        Vector3 diffuseAmbient = baseRgb * ambient.AsVector3();
        Vector3 specular = lightColor * spec * fresnel;
        float coverage = opacity + (1f - opacity) * (fresnel * 0.5f);
        Vector3 lit = ((diffuseAmbient + diffuse) * coverage) + (specular * baseColor.W);
        float alpha = coverage * baseColor.W;
        return new Vector4(
            lit + (backgroundColor.AsVector3() * (1f - alpha)),
            alpha + (backgroundColor.W * (1f - alpha)));
    }

    private static float FresnelF0(float ior)
    {
        float ratio = (ior - 1f) / (ior + 1f);
        return ratio * ratio;
    }

    private static Vector4 ReadCenter(byte[] pixels) => ReadPixel(pixels, Size, Size / 2, Size / 2);

    private static Vector4 ReadPixel(byte[] pixels, int width, int x, int y)
    {
        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int i = (y * width + x) * 4;
        return new Vector4(
            (float)values[i], (float)values[i + 1], (float)values[i + 2], (float)values[i + 3]);
    }

    private ImageTextureSource CreateMap(
        string name, int width, int height, (byte R, byte G, byte B, byte A)[] pixels)
    {
        return CreateMap(name, width, height, (x, y) => pixels[y * width + x]);
    }

    private ImageTextureSource CreateMap(
        string name, int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixelAt)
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
}
