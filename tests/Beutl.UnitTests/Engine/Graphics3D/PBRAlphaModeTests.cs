using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public sealed class PBRAlphaModeTests
{
    private static readonly Point s_center = new(960, 540);

    private DirectoryInfo _directory = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-pbr-alpha-");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _directory.Delete(true);
    }

    [TestCase(0f, 0, false)]
    [TestCase(0f, 255, false)]
    [TestCase(0.4f, 0, true)]
    [TestCase(0.5f, 127, true)]
    [TestCase(0.5f, 128, false)]
    public void A_material_whose_albedo_alpha_alone_is_below_the_cutoff_is_invisible(
        float cutoff,
        byte alpha,
        bool expected
    )
    {
        using var material = (PBRMaterial.Resource)
            new PBRMaterial
            {
                Albedo = { Value = new Color(alpha, 255, 255, 255) },
                AlphaCutoff = { Value = cutoff },
            }.ToResource(CompositionContext.Default);

        Assert.That(material.IsInvisible, Is.EqualTo(expected));
    }

    [Test]
    public void Cutout_needs_a_cutoff_and_an_albedo_map_and_repeats()
    {
        ImageTextureSource map = CreateMap("map.png", 2, 1, [(255, 255, 255, 0), (255, 255, 255, 255)]);
        using var noCutoff = (PBRMaterial.Resource)
            new PBRMaterial { AlbedoMap = { Value = map } }.ToResource(CompositionContext.Default);
        using var noMap = (PBRMaterial.Resource)
            new PBRMaterial { AlphaCutoff = { Value = 0.5f } }.ToResource(CompositionContext.Default);
        using var active = (PBRMaterial.Resource)
            new PBRMaterial
            {
                Albedo = { Value = new Color(102, 255, 255, 255) },
                AlbedoMap = { Value = map },
                AlphaCutoff = { Value = 0.3f },
            }.ToResource(CompositionContext.Default);

        Assert.Multiple(() =>
        {
            Assert.That(noCutoff.Cutout, Is.Null);
            Assert.That(noMap.Cutout, Is.Null);
            Assert.That(active.Cutout, Is.Not.Null);
            Assert.That(active.Cutout!.Value.Repeats, Is.True);
            Assert.That(active.Cutout!.Value.AlphaScale, Is.EqualTo(102 / 255f).Within(0.0001f));
            Assert.That(active.Cutout!.Value.Cutoff, Is.EqualTo(0.3f).Within(0.0001f));
        });
    }

    [TestCase(-200f, false)]
    [TestCase(200f, true)]
    public void Picking_a_plane_answers_only_where_its_cutout_map_keeps_it(float x, bool expected)
    {
        ImageTextureSource map = CreateMap("plane.png", 2, 1, [(255, 255, 255, 0), (255, 255, 255, 255)]);
        using Camera3D.Resource camera = CreateCamera(farPlane: 10000);
        var plane = new Plane3D
        {
            Rotation = { Value = new Vector3(90, 0, 0) },
            Material =
            {
                Value = new PBRMaterial { AlbedoMap = { Value = map }, AlphaCutoff = { Value = 0.5f } },
            },
        };
        using var resource = (Object3D.Resource)plane.ToResource(CompositionContext.Default);

        Object3D.Resource? hit = HitTester3D.HitTest(new Point(960 + x, 540), 1920, 1080, camera, [resource]);

        Assert.That(hit is not null, Is.EqualTo(expected));
    }

    [Test]
    public void Picking_wraps_a_repeating_cutout_map()
    {
        ImageTextureSource map = CreateMap("repeat.png", 2, 1, [(255, 255, 255, 0), (255, 255, 255, 255)]);
        var meshModel = new ModelMesh
        {
            Vertices =
            {
                Value =
                [
                    new Vertex3D(new Vector3(-1.5f, -0.5f, 0), new Vector3(0, 0, -1), new Vector2(0, 0)),
                    new Vertex3D(new Vector3(1.5f, -0.5f, 0), new Vector3(0, 0, -1), new Vector2(3, 0)),
                    new Vertex3D(new Vector3(1.5f, 0.5f, 0), new Vector3(0, 0, -1), new Vector2(3, 3)),
                    new Vertex3D(new Vector3(-1.5f, 0.5f, 0), new Vector3(0, 0, -1), new Vector2(0, 3)),
                ],
            },
            Indices = { Value = [0u, 1, 2, 0, 2, 3] },
        };
        using var mesh = (Mesh.Resource)meshModel.ToResource(CompositionContext.Default);
        using var material = (PBRMaterial.Resource)
            new PBRMaterial
            {
                AlbedoMap = { Value = map },
                AlphaCutoff = { Value = 0.5f },
                DoubleSided = { Value = true },
            }.ToResource(CompositionContext.Default);

        // Texture coordinates run from 0 to 3, so x = 0.75 is u = 2.25 (a hole) and x = 1.25 is u = 2.75 (kept).
        bool hitHole = HitTester3D.RayIntersectsMesh(
            new Ray3D(new Vector3(0.75f, 0, -2), new Vector3(0, 0, 1)),
            mesh,
            cullBackFaces: !material.IsDoubleSided,
            mirrored: false,
            material.Cutout,
            out _
        );
        bool hitKept = HitTester3D.RayIntersectsMesh(
            new Ray3D(new Vector3(1.25f, 0, -2), new Vector3(0, 0, 1)),
            mesh,
            cullBackFaces: !material.IsDoubleSided,
            mirrored: false,
            material.Cutout,
            out _
        );

        Assert.Multiple(() =>
        {
            Assert.That(hitHole, Is.False);
            Assert.That(hitKept, Is.True);
        });
    }

    [TestCase(90f, false, true)]
    [TestCase(-90f, false, false)]
    [TestCase(-90f, true, true)]
    [TestCase(90f, true, true)]
    public void A_back_face_is_hit_only_when_double_sided(float rotationX, bool doubleSided, bool expected)
    {
        using Camera3D.Resource camera = CreateCamera(farPlane: 10000);
        var plane = new Plane3D
        {
            Rotation = { Value = new Vector3(rotationX, 0, 0) },
            Material = { Value = new PBRMaterial { DoubleSided = { Value = doubleSided } } },
        };
        using var resource = (Object3D.Resource)plane.ToResource(CompositionContext.Default);

        Object3D.Resource? hit = HitTester3D.HitTest(s_center, 1920, 1080, camera, [resource]);

        Assert.That(hit is not null, Is.EqualTo(expected));
    }

    [TestCase(90f, false, true)]
    [TestCase(-90f, false, false)]
    [TestCase(-90f, true, true)]
    [TestCase(90f, true, true)]
    public void A_transparent_back_face_is_hit_only_when_double_sided(float rotationX, bool doubleSided, bool expected)
    {
        using Camera3D.Resource camera = CreateCamera(farPlane: 10000);
        var plane = new Plane3D
        {
            Rotation = { Value = new Vector3(rotationX, 0, 0) },
            Material = { Value = new TransparentMaterial { DoubleSided = { Value = doubleSided } } },
        };
        using var resource = (Object3D.Resource)plane.ToResource(CompositionContext.Default);

        Object3D.Resource? hit = HitTester3D.HitTest(s_center, 1920, 1080, camera, [resource]);

        Assert.That(hit is not null, Is.EqualTo(expected));
    }

    private static Camera3D.Resource CreateCamera(float farPlane)
    {
        var camera = new PerspectiveCamera();
        camera.FarPlane.Value = farPlane;
        return (Camera3D.Resource)camera.ToResource(CompositionContext.Default);
    }

    private ImageTextureSource CreateMap(string name, int width, int height, (byte R, byte G, byte B, byte A)[] pixels)
    {
        string path = Path.Combine(_directory.FullName, name);
        using (var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
        {
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var p = pixels[y * width + x];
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
