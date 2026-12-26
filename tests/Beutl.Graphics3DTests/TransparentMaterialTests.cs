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
        var material = new TransparentMaterial { Color = { Value = Colors.White }, Opacity = { Value = opacity } };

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
                Assert.That(
                    Vector3.Distance(pixel.AsVector3(), background),
                    Is.LessThan(0.03f),
                    "At opacity 0 the material adds almost nothing."
                );
            }
            else if (opacity == 1f)
            {
                Assert.That(
                    Vector3.Distance(pixel.AsVector3(), Vector3.One),
                    Is.LessThan(0.01f),
                    "At opacity 1 the background is gone."
                );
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
        Vector4 expected = ExpectedOverBackground(material, s_background, 0.7f, Colors.White, 1f, lights: [light]);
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
        Vector4 expected = ExpectedOverBackground(material, s_background, 0.7f, Colors.White, 1f, texColor, [light]);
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
                Assert.That(
                    pixel.X,
                    Is.EqualTo(background.X).Within(0.001f),
                    "Alpha 0 shows only the background even under a highlight."
                );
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
            var material = new TransparentMaterial { Color = { Value = Colors.White }, Opacity = { Value = opacity } };
            Vector4 lit = ReadCenter(RenderPlane(material, s_background, [light], Colors.White, 1f, sampleCount: 1));
            Vector4 unlit = ReadCenter(RenderPlane(material, s_background, [], Colors.White, 1f, sampleCount: 1));
            Vector4 expectedUnlit = ExpectedOverBackground(material, s_background, opacity, Colors.White, 1f);
            Vector4 expectedLit = ExpectedOverBackground(
                material,
                s_background,
                opacity,
                Colors.White,
                1f,
                lights: [light]
            );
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
        var material = new TransparentMaterial { Color = { Value = Colors.White }, Opacity = { Value = 0.5f } };
        (byte[] onePixel, int oneSamples) = RenderPlaneScene(
            material,
            s_background,
            [],
            Colors.White,
            1f,
            sampleCount: 1
        );
        (byte[] fourPixels, int fourSamples) = RenderPlaneScene(
            material,
            s_background,
            [],
            Colors.White,
            1f,
            sampleCount: 4
        );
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
        var material = new TransparentMaterial { Color = { Value = Colors.White }, Opacity = { Value = 0.5f } };
        byte[] offPixels = RenderPlane(material, s_background, [], Colors.White, 1f, sampleCount: 1, front: false);
        material.DoubleSided.Value = true;
        byte[] onPixels = RenderPlane(material, s_background, [], Colors.White, 1f, sampleCount: 1, front: false);

        Vector4 off = ReadCenter(offPixels);
        Vector4 on = ReadCenter(onPixels);
        Vector4 background = s_background.ToLinearPremultiplied();
        Vector4 expected = ExpectedOverBackground(material, s_background, 0.5f, Colors.White, 1f, back: true);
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
            material,
            s_background,
            0.4f,
            ambientColor,
            ambientIntensity,
            lights: [frontLight]
        );
        TestContext.Out.WriteLine(
            $"Front {front}, mirrored {mirrored}: plain {plain}, actual {actual}, expected {expected}"
        );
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
                material,
                s_background,
                [light],
                ambientColor,
                ambientIntensity,
                sampleCount: 1,
                isFront,
                isMirrored
            );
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
            var material = new TransparentMaterial { Color = { Value = Colors.White }, Opacity = { Value = 0.5f } };
            using var materialResource = (TransparentMaterial.Resource)material.ToResource(composition);
            using var nearResource = (Object3D.Resource)
                new Plane3D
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
                Assert.That(
                    actual,
                    Is.EqualTo(expected),
                    $"Frame doubleSided={doubleSided} must match a fresh material."
                );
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

    [Test]
    public void Point_light_attenuates_with_distance()
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            Roughness = { Value = 0.2f },
        };
        var light = CreatePointLight(range: 2.5f);

        Vector4 actual = ReadCenter(RenderPlane(material, s_background, [light], Colors.White, 0.1f, sampleCount: 1));
        Vector4 expected = ExpectedOverBackground(material, s_background, 0.5f, Colors.White, 0.1f, lights: [light]);
        AssertPixelMatchesFormula(actual, expected, "Point light");
    }

    [Test]
    public void Point_light_beyond_its_range_adds_nothing()
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            Roughness = { Value = 0.2f },
        };
        PointLight3D inRange = CreatePointLight(range: 2.5f);
        PointLight3D outOfRange = CreatePointLight(range: 1.5f);

        Vector4 lit = ReadCenter(RenderPlane(material, s_background, [inRange], Colors.White, 0.1f, sampleCount: 1));
        Vector4 unlit = ReadCenter(
            RenderPlane(material, s_background, [outOfRange], Colors.White, 0.1f, sampleCount: 1)
        );
        Vector4 expectedUnlit = ExpectedOverBackground(
            material,
            s_background,
            0.5f,
            Colors.White,
            0.1f,
            lights: [outOfRange]
        );
        Vector4 expectedUnlitWithoutLight = ExpectedOverBackground(material, s_background, 0.5f, Colors.White, 0.1f);
        TestContext.Out.WriteLine(
            $"In range {lit}, out of range {unlit}, expected {expectedUnlit}, without light {expectedUnlitWithoutLight}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(
                Vector3.Distance(lit.AsVector3(), unlit.AsVector3()),
                Is.GreaterThan(0.05f),
                "The light in range must illuminate the pane."
            );
            Assert.That(Vector4.Distance(unlit, expectedUnlit), Is.LessThan(0.01f), "out-of-range formula");
            Assert.That(
                Vector4.Distance(unlit, expectedUnlitWithoutLight),
                Is.LessThan(0.01f),
                "Beyond its range a light adds nothing."
            );
        });
    }

    [TestCase(0f, true)]
    [TestCase(20f, true)]
    [TestCase(40f, false)]
    public void Spot_light_lights_the_center_fades_at_the_soft_edge_and_stops_outside_the_cone(
        float angleDegrees,
        bool contributes
    )
    {
        const float innerAngle = 10f;
        const float outerAngle = 30f;
        float radians = angleDegrees * MathF.PI / 180f;
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            Roughness = { Value = 0.3f },
        };
        var light = new SpotLight3D
        {
            Position = { Value = new Vector3(0f, 0f, -2f) },
            Direction = { Value = new Vector3(-MathF.Sin(radians), 0f, MathF.Cos(radians)) },
            Color = { Value = Colors.White },
            Intensity = { Value = 1.2f },
            Range = { Value = 10f },
            InnerConeAngle = { Value = innerAngle },
            OuterConeAngle = { Value = outerAngle },
            ConstantAttenuation = { Value = 1f },
            LinearAttenuation = { Value = 0.25f },
            QuadraticAttenuation = { Value = 0.05f },
        };

        Vector4 actual = ReadCenter(RenderPlane(material, s_background, [light], Colors.White, 0.1f, sampleCount: 1));
        Vector4 expected = ExpectedOverBackground(material, s_background, 0.5f, Colors.White, 0.1f, lights: [light]);
        Vector4 unlit = ExpectedOverBackground(material, s_background, 0.5f, Colors.White, 0.1f);
        TestContext.Out.WriteLine($"Spot {angleDegrees} degrees: pixel {actual}, expected {expected}, unlit {unlit}");
        Assert.Multiple(() =>
        {
            AssertPixelChannels(actual, expected, "spot formula");
            if (contributes)
                Assert.That(
                    Vector3.Distance(actual.AsVector3(), unlit.AsVector3()),
                    Is.GreaterThan(0.01f),
                    "The light must contribute inside its cone."
                );
            else
                Assert.That(
                    Vector3.Distance(actual.AsVector3(), unlit.AsVector3()),
                    Is.LessThan(0.01f),
                    "The light must add nothing outside its cone."
                );
        });
    }

    [Test]
    public void Two_lights_add_their_contributions()
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.4f },
            Roughness = { Value = 0.25f },
        };
        var directional = new DirectionalLight3D
        {
            Direction = { Value = Vector3.Normalize(new Vector3(0.3f, 0.4f, 1f)) },
            Color = { Value = Color.FromRgb(255, 180, 120) },
            Intensity = { Value = 0.4f },
        };
        var point = new PointLight3D
        {
            Position = { Value = new Vector3(0.5f, 0f, -2f) },
            Color = { Value = Color.FromRgb(120, 180, 255) },
            Intensity = { Value = 0.8f },
            Range = { Value = 5f },
            ConstantAttenuation = { Value = 1f },
            LinearAttenuation = { Value = 0.2f },
            QuadraticAttenuation = { Value = 0.1f },
        };

        Vector4 actual = ReadCenter(
            RenderPlane(material, s_background, [directional, point], Colors.White, 0.1f, sampleCount: 1)
        );
        Vector4 expected = ExpectedOverBackground(
            material,
            s_background,
            0.4f,
            Colors.White,
            0.1f,
            lights: [directional, point]
        );
        AssertPixelMatchesFormula(actual, expected, "Two lights");
    }

    [Test]
    public void Three_directional_lights_of_different_colors_sum()
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            Roughness = { Value = 0.2f },
        };
        var red = new DirectionalLight3D
        {
            Direction = { Value = Vector3.Normalize(new Vector3(0.4f, 0.2f, 1f)) },
            Color = { Value = Color.FromRgb(255, 80, 60) },
            Intensity = { Value = 0.5f },
        };
        var green = new DirectionalLight3D
        {
            Direction = { Value = Vector3.Normalize(new Vector3(-0.6f, 0.1f, 1f)) },
            Color = { Value = Color.FromRgb(70, 255, 110) },
            Intensity = { Value = 0.7f },
        };
        var blue = new DirectionalLight3D
        {
            Direction = { Value = Vector3.Normalize(new Vector3(0.1f, -0.5f, 1f)) },
            Color = { Value = Color.FromRgb(60, 100, 255) },
            Intensity = { Value = 0.9f },
        };

        Vector4 actual = ReadCenter(
            RenderPlane(material, s_background, [red, green, blue], Colors.White, 0.1f, sampleCount: 1)
        );
        Vector4 expected = ExpectedOverBackground(
            material,
            s_background,
            0.5f,
            Colors.White,
            0.1f,
            lights: [red, green, blue]
        );
        AssertPixelMatchesFormula(actual, expected, "Three directional lights");
    }

    [Test]
    public void Nine_lights_count_only_the_first_eight()
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            Roughness = { Value = 0.3f },
        };
        var lights = new List<Light3D>();
        for (int i = 0; i < 8; i++)
        {
            lights.Add(
                new DirectionalLight3D
                {
                    Direction =
                    {
                        Value = Vector3.Normalize(new Vector3(-0.7f + (0.2f * i), 0.3f * ((i % 3) - 1), 1f)),
                    },
                    Color = { Value = Colors.White },
                    Intensity = { Value = 0.1f },
                }
            );
        }

        lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.UnitZ },
                Color = { Value = Colors.White },
                Intensity = { Value = 5f },
            }
        );

        Vector4 actual = ReadCenter(RenderPlane(material, s_background, lights, Colors.White, 0.05f, sampleCount: 1));
        Vector4 expected = ExpectedOverBackground(material, s_background, 0.5f, Colors.White, 0.05f, lights: lights);
        TestContext.Out.WriteLine($"Nine lights: pixel {actual}, expected first eight {expected}");
        AssertPixelMatchesFormula(actual, expected, "Nine lights");
    }

    [Test]
    public void A_light_behind_the_pane_adds_no_diffuse_light_or_highlight()
    {
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 2.5f },
            Roughness = { Value = 1f },
        };
        Vector3 toLight = Vector3.Normalize(new Vector3(0.999f, 0f, 0.04f));
        var light = new DirectionalLight3D
        {
            Direction = { Value = -toLight },
            Color = { Value = Colors.White },
            Intensity = { Value = 1f },
        };

        Vector4 actual = ReadCenter(RenderPlane(material, s_background, [light], Colors.White, 0.2f, sampleCount: 1));
        Vector4 expected = ExpectedOverBackground(material, s_background, 0.5f, Colors.White, 0.2f, lights: [light]);
        Vector4 withoutLight = ExpectedOverBackground(material, s_background, 0.5f, Colors.White, 0.2f);
        TestContext.Out.WriteLine($"Behind light: pixel {actual}, expected {expected}, without light {withoutLight}");
        Assert.Multiple(() =>
        {
            AssertPixelChannels(actual, expected, "behind light formula");
            Assert.That(
                Vector3.Distance(actual.AsVector3(), withoutLight.AsVector3()),
                Is.LessThan(0.01f),
                "A light behind the pane must add neither diffuse light nor a highlight."
            );
        });
    }

    [Test]
    public void Without_lights_or_ambient_only_the_background_shows_through_the_coverage()
    {
        var material = new TransparentMaterial { Color = { Value = Colors.White }, Opacity = { Value = 0.5f } };

        Vector4 actual = ReadCenter(RenderPlane(material, s_background, [], Colors.Black, 0f, sampleCount: 1));
        Vector4 expected = ExpectedOverBackground(material, s_background, 0.5f, Colors.Black, 0f);
        AssertPixelMatchesFormula(actual, expected, "No light, no ambient");

        float coverage = 0.5f + ((1f - 0.5f) * (FresnelF0(material.IndexOfRefraction.Value) * 0.5f));
        Vector4 background = s_background.ToLinearPremultiplied();
        Assert.Multiple(() =>
        {
            Assert.That(actual.X, Is.EqualTo(background.X * (1f - coverage)).Within(0.01f), "red");
            Assert.That(actual.Y, Is.EqualTo(background.Y * (1f - coverage)).Within(0.01f), "green");
            Assert.That(actual.Z, Is.EqualTo(background.Z * (1f - coverage)).Within(0.01f), "blue");
        });
    }

    [Test]
    public void GlassBesideOpaqueAtOpacityOneAndRoughnessOne_StaysWithinTheFresnelGap()
    {
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);
            using var camera = CreateCamera(composition, front: true);
            var lightModel = new DirectionalLight3D
            {
                Direction = { Value = Vector3.UnitZ },
                Color = { Value = Colors.White },
                Intensity = { Value = 1f },
            };
            using var lightResource = (DirectionalLight3D.Resource)lightModel.ToResource(composition);
            var glassMaterial = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 1f },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = 1f },
            };
            var opaqueMaterial = new PBRMaterial
            {
                Albedo = { Value = Colors.White },
                Metallic = { Value = 0f },
                Roughness = { Value = 1f },
            };
            using var glassPane = (Object3D.Resource)MakePane(-0.6f, glassMaterial).ToResource(composition);
            using var opaquePane = (Object3D.Resource)MakePane(0.6f, opaqueMaterial).ToResource(composition);

            renderer.Render(
                composition,
                camera,
                [glassPane, opaquePane],
                [lightResource],
                Colors.Black,
                Colors.Black,
                0f
            );
            byte[] pixels = renderer.DownloadPixels();
            Vector4 glass = ReadPixel(pixels, Size, 45, Size / 2);
            Vector4 opaque = ReadPixel(pixels, Size, 83, Size / 2);
            float maxDifference = MathF.Max(
                MathF.Abs(glass.X - opaque.X),
                MathF.Max(MathF.Abs(glass.Y - opaque.Y), MathF.Abs(glass.Z - opaque.Z))
            );
            // At normal incidence and roughness 1, glass leaves its diffuse unattenuated and adds a Fresnel-scaled
            // Blinn-Phong highlight of f0; opaque PBR attenuates diffuse by (1 - f0) and adds f0 / 4 of GGX highlight.
            // The gap between 1 + f0 and 1 - f0 + f0 / 4 is 1.75 f0; allow up to 2 f0 for filtering and rounding.
            float f0 = FresnelF0(glassMaterial.IndexOfRefraction.Value);
            float tolerance = 2f * f0;
            TestContext.Out.WriteLine(
                $"Glass {glass}, opaque {opaque}, max difference {maxDifference}, tolerance {tolerance}"
            );
            Assert.Multiple(() =>
            {
                Assert.That(glass.X, Is.GreaterThan(0.5f), "glass is lit");
                Assert.That(opaque.X, Is.GreaterThan(0.5f), "opaque is lit");
                Assert.That(maxDifference, Is.LessThan(tolerance));
            });
        });
    }

    [Test]
    public void SharedMaterialDrawnTwiceWithChangingLightsMatchesFreshMaterials()
    {
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);
            using var camera = CreateCamera(composition, front: true);
            var sharedMaterial = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0.5f },
                Roughness = { Value = 0.2f },
            };
            using var sharedMaterialResource = (TransparentMaterial.Resource)sharedMaterial.ToResource(composition);
            using var leftShared = CreatePane(composition, -0.6f, sharedMaterialResource);
            using var rightShared = CreatePane(composition, 0.6f, sharedMaterialResource);
            Object3D.Resource[] sharedObjects = [leftShared, rightShared];

            (Vector3 Direction, Color Color, float Intensity)[] configurations =
            [
                (Vector3.UnitZ, Colors.White, 1f),
                (Vector3.Normalize(new Vector3(0.4f, 0.2f, 1f)), Color.FromRgb(255, 80, 60), 0.8f),
                (Vector3.Normalize(new Vector3(-0.3f, 0.5f, 1f)), Color.FromRgb(80, 140, 255), 1.2f),
            ];
            foreach ((Vector3 direction, Color color, float intensity) in configurations)
            {
                var lightModel = new DirectionalLight3D
                {
                    Direction = { Value = direction },
                    Color = { Value = color },
                    Intensity = { Value = intensity },
                };
                using var lightResource = (DirectionalLight3D.Resource)lightModel.ToResource(composition);

                renderer.Render(composition, camera, sharedObjects, [lightResource], s_background, Colors.White, 0.1f);
                byte[] actual = renderer.DownloadPixels();

                var freshLeftMaterial = new TransparentMaterial
                {
                    Color = { Value = Colors.White },
                    Opacity = { Value = 0.5f },
                    Roughness = { Value = 0.2f },
                };
                var freshRightMaterial = new TransparentMaterial
                {
                    Color = { Value = Colors.White },
                    Opacity = { Value = 0.5f },
                    Roughness = { Value = 0.2f },
                };
                using var freshLeftMaterialResource = (TransparentMaterial.Resource)
                    freshLeftMaterial.ToResource(composition);
                using var freshRightMaterialResource = (TransparentMaterial.Resource)
                    freshRightMaterial.ToResource(composition);
                using var freshLeft = CreatePane(composition, -0.6f, freshLeftMaterialResource);
                using var freshRight = CreatePane(composition, 0.6f, freshRightMaterialResource);
                renderer.Render(
                    composition,
                    camera,
                    [freshLeft, freshRight],
                    [lightResource],
                    s_background,
                    Colors.White,
                    0.1f
                );
                byte[] expected = renderer.DownloadPixels();

                Assert.That(
                    actual,
                    Is.EqualTo(expected),
                    $"Frame with light direction {direction} must match fresh materials."
                );
            }
        });
    }

    private static PointLight3D CreatePointLight(float range) =>
        new()
        {
            Position = { Value = new Vector3(0f, 0f, -2f) },
            Color = { Value = Color.FromRgb(255, 200, 120) },
            Intensity = { Value = 0.8f },
            Range = { Value = range },
            ConstantAttenuation = { Value = 1f },
            LinearAttenuation = { Value = 0.5f },
            QuadraticAttenuation = { Value = 0.25f },
        };

    private static void AssertPixelMatchesFormula(Vector4 actual, Vector4 expected, string label)
    {
        TestContext.Out.WriteLine($"{label}: pixel {actual}, expected {expected}");
        AssertPixelChannels(actual, expected, label);
    }

    private static void AssertPixelChannels(Vector4 actual, Vector4 expected, string label)
    {
        Assert.Multiple(() =>
        {
            Assert.That(actual.X, Is.EqualTo(expected.X).Within(0.01f), $"{label} red");
            Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(0.01f), $"{label} green");
            Assert.That(actual.Z, Is.EqualTo(expected.Z).Within(0.01f), $"{label} blue");
            Assert.That(actual.W, Is.EqualTo(expected.W).Within(0.01f), $"{label} alpha");
        });
    }

    private static Plane3D MakePane(float x, Material3D material) =>
        new()
        {
            Width = { Value = 0.8f },
            Height = { Value = 2f },
            Position = { Value = new Vector3(x, 0f, 0f) },
            Rotation = { Value = new Vector3(90f, 0f, 0f) },
            Material = { Value = material },
        };

    private static Object3D.Resource CreatePane(
        CompositionContext composition,
        float x,
        Material3D.Resource materialResource
    )
    {
        var pane = new Plane3D
        {
            Width = { Value = 0.8f },
            Height = { Value = 2f },
            Position = { Value = new Vector3(x, 0f, 0f) },
            Rotation = { Value = new Vector3(90f, 0f, 0f) },
        };
        var resource = (Object3D.Resource)pane.ToResource(composition);
        resource.Material = materialResource;
        return resource;
    }

    private byte[] RenderPlane(
        TransparentMaterial material,
        Color background,
        IReadOnlyList<Light3D> lights,
        Color ambientColor,
        float ambientIntensity,
        int sampleCount,
        bool front = true,
        bool mirrored = false
    )
    {
        return RenderPlaneScene(
            material,
            background,
            lights,
            ambientColor,
            ambientIntensity,
            sampleCount,
            front,
            mirrored
        ).Pixels;
    }

    private (byte[] Pixels, int Samples) RenderPlaneScene(
        TransparentMaterial material,
        Color background,
        IReadOnlyList<Light3D> lights,
        Color ambientColor,
        float ambientIntensity,
        int sampleCount,
        bool front = true,
        bool mirrored = false
    )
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
                renderer.Render(
                    composition,
                    cameraResource,
                    [planeResource],
                    lightResources,
                    background,
                    ambientColor,
                    ambientIntensity
                );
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

    internal static Vector4 ExpectedOverBackground(
        TransparentMaterial material,
        Color background,
        float opacity,
        Color ambientColor,
        float ambientIntensity,
        Vector4? texColor = null,
        IReadOnlyList<Light3D>? lights = null,
        bool back = false,
        Vector4? environmentIrradiance = null,
        Vector3? environmentReflection = null,
        float environmentIntensity = 0f
    )
    {
        Vector4 baseColor = material.Color.Value.ToLinearPremultiplied();
        if (texColor is { } texture)
            baseColor *= texture;
        Vector4 backgroundColor = background.ToLinearPremultiplied();
        Vector3 ambientColorLinear = (ambientColor.ToLinearPremultiplied() * ambientIntensity).AsVector3();

        Vector3 normal = back ? Vector3.UnitZ : -Vector3.UnitZ;
        Vector3 view = normal;
        float f0 = FresnelF0(material.IndexOfRefraction.Value);
        float nDotV = MathF.Max(Vector3.Dot(normal, view), 0f);
        float fresnel = f0 + (1f - f0) * MathF.Pow(1f - nDotV, 5f);
        float roughness = material.Roughness.Value;
        float shininess = MathF.Max(2f / ((roughness * roughness) + 0.001f) - 2f, 1f);

        Vector3 baseRgb = baseColor.AsVector3();
        Vector3 diffuse = Vector3.Zero;
        Vector3 specular = Vector3.Zero;
        if (lights is not null)
        {
            int count = Math.Min(lights.Count, RenderContext3D.MaxLights);
            for (int i = 0; i < count; i++)
            {
                LightData data = ToLightData(lights[i]);
                Vector3 toLight;
                Vector3 radiance;
                if (data.Type == (int)LightType.Directional)
                {
                    toLight = Vector3.Normalize(-data.PositionOrDirection);
                    radiance = data.Color * data.Intensity;
                }
                else
                {
                    Vector3 lightToFrag = data.PositionOrDirection;
                    float distance = lightToFrag.Length();
                    if (distance > data.Range)
                        continue;
                    toLight = lightToFrag / distance;
                    float attenuation =
                        1f
                        / (
                            data.ConstantAttenuation
                            + (data.LinearAttenuation * distance)
                            + (data.QuadraticAttenuation * distance * distance)
                        );
                    float spotEffect = 1f;
                    if (data.Type == (int)LightType.Spot)
                    {
                        float theta = Vector3.Dot(toLight, Vector3.Normalize(-data.Direction));
                        float epsilon = data.InnerCutoff - data.OuterCutoff;
                        spotEffect = Math.Clamp((theta - data.OuterCutoff) / epsilon, 0f, 1f);
                        if (spotEffect <= 0f)
                            continue;
                    }

                    radiance = data.Color * data.Intensity * attenuation * spotEffect;
                }

                float nDotL = MathF.Max(Vector3.Dot(normal, toLight), 0f);
                if (nDotL <= 0f)
                    continue;
                diffuse += baseRgb * radiance * nDotL;
                Vector3 half = Vector3.Normalize(view + toLight);
                float nDotH = MathF.Max(Vector3.Dot(normal, half), 0f);
                float spec = MathF.Pow(nDotH, shininess);
                specular += radiance * spec * fresnel * nDotL;
            }
        }

        Vector3 ambient = baseRgb * ambientColorLinear;
        if (environmentIrradiance is { } irradiance)
        {
            ambient =
                baseRgb
                * ((irradiance.AsVector3() * environmentIntensity) + (ambientColorLinear * (1f - irradiance.W)));
        }

        Vector3 reflection = Vector3.Zero;
        if (environmentReflection is { } reflected)
        {
            float environmentRoughness = MathF.Max(roughness, 0.04f);
            Vector2 brdf = EnvironmentBrdf(environmentRoughness, nDotV);
            reflection = reflected * (f0 * brdf.X + brdf.Y) * environmentIntensity;
        }

        float coverage = opacity + (1f - opacity) * (fresnel * 0.5f);
        Vector3 lit = ((ambient + diffuse) * coverage) + ((specular + reflection) * baseColor.W);
        float alpha = coverage * baseColor.W;
        return new Vector4(
            lit + (backgroundColor.AsVector3() * (1f - alpha)),
            alpha + (backgroundColor.W * (1f - alpha))
        );
    }

    private static LightData ToLightData(Light3D light) =>
        light switch
        {
            DirectionalLight3D directional => new LightData
            {
                PositionOrDirection = LightData.NormalizeDirection(directional.Direction.Value),
                Type = (int)LightType.Directional,
                Color = directional.Color.Value.ToLinearPremultiplied().AsVector3(),
                Intensity = directional.Intensity.Value,
                Direction = Vector3.Zero,
                Range = float.MaxValue,
                ConstantAttenuation = 1f,
                LinearAttenuation = 0f,
                QuadraticAttenuation = 0f,
                InnerCutoff = 0f,
                OuterCutoff = 0f,
                ShadowIndex = -1,
            },
            PointLight3D point => new LightData
            {
                PositionOrDirection = point.Position.Value,
                Type = (int)LightType.Point,
                Color = point.Color.Value.ToLinearPremultiplied().AsVector3(),
                Intensity = point.Intensity.Value,
                Direction = Vector3.Zero,
                Range = point.Range.Value,
                ConstantAttenuation = point.ConstantAttenuation.Value,
                LinearAttenuation = point.LinearAttenuation.Value,
                QuadraticAttenuation = point.QuadraticAttenuation.Value,
                InnerCutoff = 0f,
                OuterCutoff = 0f,
                ShadowIndex = -1,
            },
            SpotLight3D spot => new LightData
            {
                PositionOrDirection = spot.Position.Value,
                Type = (int)LightType.Spot,
                Color = spot.Color.Value.ToLinearPremultiplied().AsVector3(),
                Intensity = spot.Intensity.Value,
                Direction = LightData.NormalizeDirection(spot.Direction.Value),
                Range = spot.Range.Value,
                ConstantAttenuation = spot.ConstantAttenuation.Value,
                LinearAttenuation = spot.LinearAttenuation.Value,
                QuadraticAttenuation = spot.QuadraticAttenuation.Value,
                InnerCutoff = MathF.Cos(spot.InnerConeAngle.Value * MathF.PI / 180f),
                OuterCutoff = MathF.Cos(spot.OuterConeAngle.Value * MathF.PI / 180f),
                ShadowIndex = -1,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(light)),
        };

    private static Vector2 EnvironmentBrdf(float roughness, float nDotV)
    {
        var c0 = new Vector4(-1.0f, -0.0275f, -0.572f, 0.022f);
        var c1 = new Vector4(1.0f, 0.0425f, 1.04f, -0.04f);
        Vector4 r = (roughness * c0) + c1;
        float a004 = (MathF.Min(r.X * r.X, MathF.Pow(2f, -9.28f * nDotV)) * r.X) + r.Y;
        return (new Vector2(-1.04f, 1.04f) * a004) + new Vector2(r.Z, r.W);
    }

    internal static float FresnelF0(float ior)
    {
        float ratio = (ior - 1f) / (ior + 1f);
        return ratio * ratio;
    }

    private static Vector4 ReadCenter(byte[] pixels) => ReadPixel(pixels, Size, Size / 2, Size / 2);

    private static Vector4 ReadPixel(byte[] pixels, int width, int x, int y)
    {
        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int i = (y * width + x) * 4;
        return new Vector4((float)values[i], (float)values[i + 1], (float)values[i + 2], (float)values[i + 3]);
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
}
