using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class UnlitMaskCoverageTests
{
    private const int Size = 128;

    // At 45 degrees and this distance, one world unit spans 32 px, so the 2x2 square spans 64 x 64 px.
    private const float CameraDistance = 4.8284271f;

    // Shifts the square by half a pixel, so its outer edges cross pixel centers and MSAA gives them partial coverage.
    private const float HalfPixelShift = 1f / 64f;

    private static readonly Vector4 s_background = new(0f, 0f, 0f, 1f);
    private static readonly Vector4 s_fullColor = new(0f, 1f, 0f, 1f);

    private DirectoryInfo _directory = null!;
    private ImageTextureSource _map = null!;
    private ImageTextureSource _sharpMap = null!;

    [OneTimeSetUp]
    public void CreateMaps()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-mask-coverage-");
        // A diagonal alpha edge that ramps over 8 texels, 2 px on screen, as the edges of a smoothly drawn cut-out
        // do. The cut-out still decides each pixel at once, so without coverage the edge is a hard staircase.
        _map = CreateMap("map.png", 256, (x, y) => Math.Clamp((x - y) / 8f + 0.5f, 0f, 1f));
        // A hard vertical edge, one texel per pixel and on pixel boundaries, inside one 2x2 pixel quad: the pixel
        // beside it reads an alpha of exactly 0 next to one that reads 1.
        _sharpMap = CreateMap("sharp.png", 64, (x, _) => x >= 31 ? 1f : 0f);
    }

    private ImageTextureSource CreateMap(string name, int size, Func<int, int, float> alphaAt)
    {
        string path = Path.Combine(_directory.FullName, name);
        using (var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
        {
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                    bitmap.SetPixel(x, y, new SKColor(255, 255, 255, (byte)MathF.Round(alphaAt(x, y) * 255)));
            }

            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        var image = new ImageSource();
        image.ReadFrom(new Uri(path));
        return new ImageTextureSource { Source = { Value = image } };
    }

    [OneTimeTearDown]
    public void DeleteMap()
    {
        _directory.Delete(true);
    }

    [Test]
    public void MaskCutout_WithoutMsaa_IsBinary()
    {
        (byte[] pixels, int samples) = Render(AntiAliasingMode.Off);

        Assert.That(samples, Is.EqualTo(1));
        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int full = 0;
        int background = 0;
        for (int y = 32; y <= 96; y++)
        {
            for (int x = 32; x <= 96; x++)
            {
                Vector4 color = ReadColor(values, x, y);
                bool isBackground = IsNear(color, s_background);
                bool isFull = IsNear(color, s_fullColor);
                Assert.That(
                    isBackground || isFull,
                    Is.True,
                    $"Pixel ({x}, {y}) is ({color.X:F3}, {color.Y:F3}, {color.Z:F3}, {color.W:F3})."
                );
                if (isFull)
                    full++;
                else
                    background++;
            }
        }

        TestContext.Out.WriteLine($"Off: full {full}, background {background}");
        Assert.That(full, Is.GreaterThan(1000));
        Assert.That(background, Is.GreaterThan(1000));
    }

    [Test]
    public void MaskCutout_WithMsaa4x_HasPartialEdgePixels()
    {
        (byte[] pixels, int samples) = Render(AntiAliasingMode.Msaa4x);

        Assert.That(samples, Is.EqualTo(4));
        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        var partialValues = new SortedSet<float>();
        int edgeRows = 0;
        int partial = 0;
        // Rows away from the square's outer edges, each with a partial pixel within two pixels of the diagonal.
        for (int y = 35; y <= 92; y++)
        {
            edgeRows++;
            bool rowHasPartial = false;
            for (int x = y - 2; x <= y + 2; x++)
            {
                float green = ReadColor(values, x, y).Y;
                if (green > 0.1f && green < 0.9f)
                {
                    rowHasPartial = true;
                    partialValues.Add(MathF.Round(green, 3));
                }
            }

            if (rowHasPartial)
                partial++;
        }

        // Pixels well away from the diagonal, the square's outer edges, and each other's coverage.
        int awayPixels = 0;
        int awayWrong = 0;
        for (int y = 34; y <= 93; y++)
        {
            for (int x = 34; x <= 93; x++)
            {
                if (Math.Abs(x - y) < 3)
                    continue;

                awayPixels++;
                Vector4 color = ReadColor(values, x, y);
                if (!IsNear(color, s_background) && !IsNear(color, s_fullColor))
                {
                    awayWrong++;
                    TestContext.Out.WriteLine($"Away pixel ({x}, {y}) is {color}.");
                }
            }
        }

        // The background is opaque, so a partly kept edge must not leave a pixel partly transparent.
        int translucent = 0;
        for (int y = 32; y <= 96; y++)
        {
            for (int x = 32; x <= 96; x++)
            {
                if (MathF.Abs(ReadColor(values, x, y).W - 1f) > 1f / 255f)
                    translucent++;
            }
        }

        TestContext.Out.WriteLine(
            $"4x: partial {partial}/{edgeRows}, values {string.Join(", ", partialValues.Take(8))}, "
                + $"away wrong {awayWrong}/{awayPixels}, translucent {translucent}"
        );
        Assert.That(partialValues, Has.Count.GreaterThan(0), "Expected some partial edge pixels.");
        Assert.That(partial, Is.GreaterThanOrEqualTo(edgeRows / 2));
        Assert.That(awayWrong, Is.Zero);
        Assert.That(translucent, Is.Zero);
    }

    // Over a transparent background the resolved edge is premultiplied: its color is its alpha times the full color.
    [Test]
    public void MaskCutout_WithMsaa4x_OverTransparency_StaysPremultiplied()
    {
        (byte[] pixels, int samples) = Render(AntiAliasingMode.Msaa4x, Colors.Transparent);

        Assert.That(samples, Is.EqualTo(4));
        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int partial = 0;
        int mismatched = 0;
        for (int y = 32; y <= 96; y++)
        {
            for (int x = 32; x <= 96; x++)
            {
                Vector4 color = ReadColor(values, x, y);
                if (color.W > 0.1f && color.W < 0.9f)
                    partial++;
                if (MathF.Abs(color.Y - color.W) > 2f / 255f || color.X > 1f / 255f || color.Z > 1f / 255f)
                {
                    mismatched++;
                    if (mismatched <= 5)
                        TestContext.Out.WriteLine($"Pixel ({x}, {y}) is {color}.");
                }
            }
        }

        TestContext.Out.WriteLine($"Transparent 4x: partial {partial}, mismatched {mismatched}");
        Assert.That(partial, Is.GreaterThan(31));
        Assert.That(mismatched, Is.Zero);
    }

    [Test]
    public void MaskCutout_WithMsaa4x_KeepsPartialPolygonEdgePixels()
    {
        (byte[] pixels, int samples) = Render(AntiAliasingMode.Msaa4x);

        Assert.That(samples, Is.EqualTo(4));
        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int total = 0;
        int partial = 0;
        for (int x = 38; x <= 58; x++)
        {
            total++;
            float green = ReadColor(values, x, 32).Y;
            if (green > 0.1f && green < 0.9f)
                partial++;
        }

        TestContext.Out.WriteLine($"Polygon edge: partial {partial}/{total}");
        Assert.That(partial, Is.GreaterThan(total / 2));
    }

    // A pixel beside a hard edge reads no color at all, so it must not keep samples and show black there.
    [Test]
    public void MaskCutout_WithMsaa4x_AtAHardEdge_AddsNoDarkFringe()
    {
        (byte[] pixels, int samples) = Render(AntiAliasingMode.Msaa4x, Colors.Transparent, sharp: true);

        Assert.That(samples, Is.EqualTo(4));
        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int mismatched = 0;
        for (int y = 32; y <= 96; y++)
        {
            for (int x = 32; x <= 96; x++)
            {
                Vector4 color = ReadColor(values, x, y);
                if (MathF.Abs(color.Y - color.W) > 2f / 255f)
                {
                    mismatched++;
                    if (mismatched <= 5)
                        TestContext.Out.WriteLine($"Pixel ({x}, {y}) is {color}.");
                }
            }
        }

        TestContext.Out.WriteLine($"Hard edge: mismatched {mismatched}");
        Assert.That(mismatched, Is.Zero);
    }

    // A flat alpha the cut-out keeps draws as it does without multisampling: exactly at the cutoff it keeps all its
    // samples, not half, and below 1/255 over a lower cutoff it is not dropped as a pixel without color.
    [TestCase(1f, 1f)]
    [TestCase(0.001f, 0.002f)]
    public void MaskCutout_WithMsaa4x_KeepsAFlatAlphaTheCutOutKeeps(float alphaCutoff, float opacity)
    {
        (byte[] single, _) = Render(AntiAliasingMode.Off, alphaCutoff: alphaCutoff, opacity: opacity);
        (byte[] pixels, int samples) = Render(AntiAliasingMode.Msaa4x, alphaCutoff: alphaCutoff, opacity: opacity);

        Assert.That(samples, Is.EqualTo(4));
        ReadOnlySpan<Half> expected = MemoryMarshal.Cast<byte, Half>(single);
        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int kept = 0;
        int wrong = 0;
        for (int y = 34; y <= 93; y++)
        {
            for (int x = 34; x <= 93; x++)
            {
                if (x - y < 4)
                    continue;

                Vector4 reference = ReadColor(expected, x, y);
                Assert.That(reference.W, Is.EqualTo(1f).Within(1f / 255f), $"Without MSAA, ({x}, {y}) is kept.");
                kept++;
                if (!IsNear(ReadColor(values, x, y), reference))
                    wrong++;
            }
        }

        TestContext.Out.WriteLine($"Cutoff {alphaCutoff}, opacity {opacity}: wrong {wrong}/{kept}");
        Assert.That(kept, Is.GreaterThan(1000));
        Assert.That(wrong, Is.Zero);
    }

    private static bool IsNear(Vector4 color, Vector4 expected)
    {
        const float tolerance = 1f / 255f;
        return MathF.Abs(color.X - expected.X) <= tolerance
            && MathF.Abs(color.Y - expected.Y) <= tolerance
            && MathF.Abs(color.Z - expected.Z) <= tolerance
            && MathF.Abs(color.W - expected.W) <= tolerance;
    }

    private (byte[] Pixels, int Samples) Render(
        AntiAliasingMode antiAliasing,
        Color? background = null,
        float alphaCutoff = 0.5f,
        bool sharp = false,
        float opacity = 1f
    )
    {
        Scene3D scene = CreateScene(
            antiAliasing,
            background ?? Colors.Black,
            alphaCutoff,
            opacity,
            sharp ? _sharpMap : _map,
            shift: !sharp
        );
        GpuTestEnvironment.EnsureAvailable();
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CompositionContext.Default;
            using Scene3D.Resource resource = scene.ToResource(context);
            bool changed = false;
            resource.Reconcile(scene, context, ref changed);
            using var node = new Scene3DRenderNode(resource);
            node.Update(resource);
            using var renderer = new RenderNodeRenderer(
                node,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = new Rect(0, 0, Size, Size),
                    OutputScale = 1,
                    MaxWorkingScale = 1,
                    CacheOptions = RenderCacheOptions.Disabled,
                }
            );
            using RenderNodeRasterization raster = renderer.Rasterize();
            Assert.That(raster.Bitmap, Is.Not.Null);
            Assert.That(resource.Renderer, Is.Not.Null);
            return (resource.Renderer!.DownloadPixels(), resource.Renderer.SampleCount);
        });
    }

    private Scene3D CreateScene(
        AntiAliasingMode antiAliasing,
        Color background,
        float alphaCutoff,
        float opacity,
        ImageTextureSource map,
        bool shift
    )
    {
        var scene = new Scene3D
        {
            RenderWidth = { Value = Size },
            RenderHeight = { Value = Size },
            BackgroundColor = { Value = background },
            AmbientIntensity = { Value = 1f },
            AntiAliasing = { Value = antiAliasing },
        };
        scene.Camera.Value = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, -CameraDistance) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 45f },
            NearPlane = { Value = 0.1f },
        };
        scene.Objects.Add(
            new Plane3D
            {
                Width = { Value = 2f },
                Height = { Value = 2f },
                Rotation = { Value = new Vector3(90f, 0f, 0f) },
                Position = { Value = shift ? new Vector3(HalfPixelShift, HalfPixelShift, 0f) : Vector3.Zero },
                Material =
                {
                    Value = new UnlitMaterial
                    {
                        Color = { Value = Color.FromRgb(0, 255, 0) },
                        Opacity = { Value = opacity },
                        AlphaMode = { Value = AlphaMode.Mask },
                        AlphaCutoff = { Value = alphaCutoff },
                        ColorMap = { Value = map },
                    },
                },
            }
        );
        return scene;
    }

    private static Vector4 ReadColor(ReadOnlySpan<Half> values, int x, int y)
    {
        int i = (y * Size + x) * 4;
        return new Vector4((float)values[i], (float)values[i + 1], (float)values[i + 2], (float)values[i + 3]);
    }
}
