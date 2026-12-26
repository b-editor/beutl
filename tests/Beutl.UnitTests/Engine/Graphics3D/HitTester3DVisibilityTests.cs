using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

// Picking answers only for what the camera actually shows.
[TestFixture]
public class HitTester3DVisibilityTests
{
    private static readonly Point s_center = new(960, 540);

    private static Camera3D.Resource CreateCamera(float farPlane)
    {
        var camera = new PerspectiveCamera();
        camera.FarPlane.Value = farPlane;
        return (Camera3D.Resource)camera.ToResource(CompositionContext.Default);
    }

    [TestCase(0f, true)]
    [TestCase(2000f, false)]
    public void Objects_BeyondTheFarPlane_AreNotHit(float z, bool expected)
    {
        using var camera = CreateCamera(farPlane: 1500);
        var cube = new Cube3D();
        cube.Position.Value = new Vector3(0, 0, z);
        using var resource = (Object3D.Resource)cube.ToResource(CompositionContext.Default);

        Object3D.Resource? hit = HitTester3D.HitTest(s_center, 1920, 1080, camera, [resource]);

        Assert.That(hit is not null, Is.EqualTo(expected));
    }

    // A plane is one-sided: turned toward the camera it is drawn and hit; turned away it is culled and missed.
    // Mirroring reverses its winding, so rendering then shows the other side (checked against a GPU render).
    [TestCase(90f, 1f, true)]
    [TestCase(-90f, 1f, false)]
    [TestCase(90f, -1f, false)]
    [TestCase(-90f, -1f, true)]
    public void OneSidedPlane_IsHitOnlyOnTheSideRenderingShows(float rotationX, float scaleX, bool expected)
    {
        using var camera = CreateCamera(farPlane: 10000);
        var plane = new Plane3D();
        plane.Rotation.Value = new Vector3(rotationX, 0, 0);
        plane.Scale.Value = new Vector3(scaleX, 1, 1);
        using var resource = (Object3D.Resource)plane.ToResource(CompositionContext.Default);

        Object3D.Resource? hit = HitTester3D.HitTest(s_center, 1920, 1080, camera, [resource]);

        Assert.That(hit is not null, Is.EqualTo(expected));
    }

    // Two squares 300 px apart make one card; the gap between them shows nothing and lets clicks through.
    [TestCase(-300f, true)]
    [TestCase(0f, false)]
    [TestCase(300f, true)]
    public void Card_AnswersOnlyWhereItsDrawablesShow(float x, bool expected)
    {
        using var camera = CreateCamera(farPlane: 10000);
        var card = new DrawableObject3D();
        card.Children.Add(CreateSquare(-300));
        card.Children.Add(CreateSquare(300));
        using var resource = (DrawableObject3D.Resource)card.ToResource(CompositionContext.Default);
        resource.UpdateLayout(new Size(1920, 1080), density: 1);

        Object3D.Resource? hit = HitTester3D.HitTest(new Point(960 + x, 540), 1920, 1080, camera, [resource]);

        Assert.That(hit is not null, Is.EqualTo(expected));
    }

    [Test]
    public void Card_WithAFullyTransparentMaterial_IsNotHit()
    {
        using var camera = CreateCamera(farPlane: 10000);
        var card = new DrawableObject3D();
        card.Children.Add(CreateSquare(0));
        ((Beutl.Graphics3D.Materials.UnlitMaterial)card.Material.Value!).Opacity.Value = 0;
        using var resource = (DrawableObject3D.Resource)card.ToResource(CompositionContext.Default);
        resource.UpdateLayout(new Size(1920, 1080), density: 1);

        Assert.That(HitTester3D.HitTest(s_center, 1920, 1080, camera, [resource]), Is.Null);
    }

    // A plane whose color map shows nothing on its left half: what a cut-out hides lets clicks through.
    [TestCase(AlphaMode.Mask, -200f, false)]
    [TestCase(AlphaMode.Mask, 200f, true)]
    [TestCase(AlphaMode.Blend, -200f, true)]
    [TestCase(AlphaMode.Opaque, -200f, true)]
    public void Plane_WithAColorMap_AnswersOnlyWhereItsAlphaModeKeepsIt(AlphaMode mode, float x, bool expected)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("beutl-unlit-hit-");
        try
        {
            string path = Path.Combine(directory.FullName, "map.png");
            using (var bitmap = new SKBitmap(new SKImageInfo(2, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
            {
                bitmap.SetPixel(0, 0, new SKColor(255, 255, 255, 0));
                bitmap.SetPixel(1, 0, new SKColor(255, 255, 255, 255));
                using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                using FileStream stream = File.Create(path);
                data.SaveTo(stream);
            }

            var image = new ImageSource();
            image.ReadFrom(new Uri(path));
            using var camera = CreateCamera(farPlane: 10000);
            var plane = new Plane3D();
            plane.Rotation.Value = new Vector3(90, 0, 0);
            plane.Material.Value = new UnlitMaterial
            {
                AlphaMode = { Value = mode },
                ColorMap = { Value = new ImageTextureSource { Source = { Value = image } } },
            };
            using var resource = (Object3D.Resource)plane.ToResource(CompositionContext.Default);

            Object3D.Resource? hit = HitTester3D.HitTest(new Point(960 + x, 540), 1920, 1080, camera, [resource]);

            Assert.That(hit is not null, Is.EqualTo(expected));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public void Mesh_WithAFullyTransparentUnlitMaterial_IsNotHit()
    {
        using var camera = CreateCamera(farPlane: 10000);
        var cube = new Cube3D();
        cube.Material.Value = new Beutl.Graphics3D.Materials.UnlitMaterial { Opacity = { Value = 0 } };
        using var resource = (Object3D.Resource)cube.ToResource(CompositionContext.Default);

        Assert.That(HitTester3D.HitTest(s_center, 1920, 1080, camera, [resource]), Is.Null);
    }

    [Test]
    public void Mesh_WithAFullyTransparentUnlitMaterial_CastsNoShadow()
    {
        var cube = new Cube3D();
        cube.Material.Value = new Beutl.Graphics3D.Materials.UnlitMaterial { Opacity = { Value = 0 } };
        using var hidden = (Object3D.Resource)cube.ToResource(CompositionContext.Default);
        using var shown = (Object3D.Resource)new Cube3D().ToResource(CompositionContext.Default);

        Assert.Multiple(() =>
        {
            Assert.That(hidden.PartCastsVisibleShadow(0), Is.False);
            Assert.That(shown.PartCastsVisibleShadow(0), Is.True);
        });
    }

    // Glass still reflects at zero opacity.
    [TestCase(0, 0.5f, false)]
    [TestCase(1, 0.5f, true)]
    [TestCase(255, 0f, true)]
    public void Glass_IsHitAndCastsAShadow_UnlessItsColorIsFullyTransparent(byte alpha, float opacity, bool expected)
    {
        using var camera = CreateCamera(farPlane: 10000);
        var cube = new Cube3D();
        cube.Material.Value = new Beutl.Graphics3D.Materials.TransparentMaterial
        {
            Color = { Value = new Color(alpha, 255, 255, 255) },
            Opacity = { Value = opacity },
        };
        using var resource = (Object3D.Resource)cube.ToResource(CompositionContext.Default);

        Assert.Multiple(() =>
        {
            Assert.That(
                HitTester3D.HitTest(s_center, 1920, 1080, camera, [resource]) is not null,
                Is.EqualTo(expected)
            );
            Assert.That(resource.PartCastsVisibleShadow(0), Is.EqualTo(expected));
        });
    }

    // An opaque unlit mesh is drawn in the transparent pass but writes depth, so the earlier one stays visible.
    [TestCase(0f, false)]
    [TestCase(1f, true)]
    public void CoincidentGlassMeshes_TheEarlierOneTakesTheHitOnlyWhenItRefracts(float thickness, bool earlier)
    {
        using var camera = CreateCamera(farPlane: 10000);
        Cube3D Glass() =>
            new()
            {
                Material =
                {
                    Value = new Beutl.Graphics3D.Materials.TransparentMaterial { Thickness = { Value = thickness } },
                },
            };
        using var first = (Object3D.Resource)Glass().ToResource(CompositionContext.Default);
        using var second = (Object3D.Resource)Glass().ToResource(CompositionContext.Default);

        Assert.That(
            HitTester3D.HitTest(s_center, 1920, 1080, camera, [first, second]),
            Is.SameAs(earlier ? first : second)
        );
    }

    [Test]
    public void CoincidentOpaqueUnlitMeshes_TheEarlierOneTakesTheHit()
    {
        using var camera = CreateCamera(farPlane: 10000);
        var firstCube = new Cube3D { Material = { Value = new Beutl.Graphics3D.Materials.UnlitMaterial() } };
        var secondCube = new Cube3D { Material = { Value = new Beutl.Graphics3D.Materials.UnlitMaterial() } };
        using var first = (Object3D.Resource)firstCube.ToResource(CompositionContext.Default);
        using var second = (Object3D.Resource)secondCube.ToResource(CompositionContext.Default);

        Assert.That(HitTester3D.HitTest(s_center, 1920, 1080, camera, [first, second]), Is.SameAs(first));
    }

    // Overlapping unmoved cards lie at the same depth; the later one is drawn on top and takes the click.
    [Test]
    public void CoplanarCards_TheLaterOneTakesTheHit()
    {
        using var camera = CreateCamera(farPlane: 10000);
        var first = new DrawableObject3D();
        first.Children.Add(CreateSquare(0));
        var second = new DrawableObject3D();
        second.Children.Add(CreateSquare(0));
        using var firstResource = (DrawableObject3D.Resource)first.ToResource(CompositionContext.Default);
        using var secondResource = (DrawableObject3D.Resource)second.ToResource(CompositionContext.Default);
        firstResource.UpdateLayout(new Size(1920, 1080), density: 1);
        secondResource.UpdateLayout(new Size(1920, 1080), density: 1);

        Assert.Multiple(() =>
        {
            Assert.That(
                HitTester3D.HitTest(s_center, 1920, 1080, camera, [firstResource, secondResource]),
                Is.SameAs(secondResource)
            );
            Assert.That(
                HitTester3D.HitTestWithPath(s_center, 1920, 1080, camera, [firstResource, secondResource]).Last(),
                Is.SameAs(secondResource)
            );
        });
    }

    // Opaque objects write depth and pass only when nearer, so of two in the same place the earlier shows.
    [Test]
    public void CoincidentOpaqueMeshes_TheEarlierOneTakesTheHit()
    {
        using var camera = CreateCamera(farPlane: 10000);
        using var first = (Object3D.Resource)new Cube3D().ToResource(CompositionContext.Default);
        using var second = (Object3D.Resource)new Cube3D().ToResource(CompositionContext.Default);

        Assert.Multiple(() =>
        {
            Assert.That(HitTester3D.HitTest(s_center, 1920, 1080, camera, [first, second]), Is.SameAs(first));
            Assert.That(
                HitTester3D.HitTestWithPath(s_center, 1920, 1080, camera, [first, second]).Last(),
                Is.SameAs(first)
            );
        });
    }

    // Opaque geometry is drawn first and hides transparent geometry at the same depth, whatever the order.
    [TestCase(true)]
    [TestCase(false)]
    public void AtEqualDepth_AnOpaqueMeshWinsOverATransparentOne(bool transparentFirst)
    {
        using var camera = CreateCamera(farPlane: 10000);
        var glass = new Cube3D();
        glass.Material.Value = new Beutl.Graphics3D.Materials.TransparentMaterial();
        using var transparent = (Object3D.Resource)glass.ToResource(CompositionContext.Default);
        using var opaque = (Object3D.Resource)new Cube3D().ToResource(CompositionContext.Default);
        Object3D.Resource[] objects = transparentFirst ? [transparent, opaque] : [opaque, transparent];

        Assert.That(HitTester3D.HitTest(s_center, 1920, 1080, camera, objects), Is.SameAs(opaque));
    }

    private static RectShape CreateSquare(float x)
    {
        var rect = new RectShape();
        rect.Width.Value = 100;
        rect.Height.Value = 100;
        rect.Fill.Value = Brushes.Red;
        rect.Transform.Value = new TranslateTransform(x, 0);
        return rect;
    }
}
