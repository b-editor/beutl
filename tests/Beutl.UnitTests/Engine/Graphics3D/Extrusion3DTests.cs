using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Nodes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.TestInfrastructure;
using Moq;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public class Extrusion3DTests
{
    private static readonly Size s_canvas = new(1920, 1080);

    [OneTimeSetUp]
    public void RegisterFonts() => _ = TypefaceProvider.Typeface();

    private static CompositionContext CreateContext() => new(MediaTime.Zero) { Fonts = TestFonts.Manager };

    private static RectShape CreateRect(float x, float y)
    {
        var rect = new RectShape();
        rect.Width.Value = 400;
        rect.Height.Value = 250;
        rect.Fill.Value = Brushes.Red;
        rect.Transform.Value = new TranslateTransform(x, y);
        return rect;
    }

    private static TextBlock CreateText(string text, float x = 0, float y = 0) => new()
    {
        Text = { Value = text },
        FontFamily = { Value = new FontFamily("Noto Sans JP") },
        Size = { Value = 160 },
        Transform = { Value = new TranslateTransform(x, y) },
    };

    private static Extrusion3D.Resource LayOut(Extrusion3D extrusion, Size canvas)
    {
        var resource = (Extrusion3D.Resource)extrusion.ToResource(CreateContext());
        resource.UpdateLayout(canvas, density: 1);
        return resource;
    }

    private static Extrusion3D.Resource LayOut(params Drawable[] children)
    {
        var extrusion = new Extrusion3D();
        foreach (Drawable child in children)
            extrusion.Children.Add(child);
        return LayOut(extrusion, s_canvas);
    }

    private static void Reconcile(Extrusion3D extrusion, Extrusion3D.Resource resource)
    {
        bool versionBumped = false;
        resource.Reconcile(extrusion, CreateContext(), ref versionBumped);
    }

    [Test]
    public void TakesTheDrawablesBeforeItInTheFlow_AndReachesTheSceneAsAnObject()
    {
        string basePath = Path.Combine(Path.GetTempPath(), $"beutl_extrusion3d_{Guid.NewGuid():N}");
        Directory.CreateDirectory(basePath);
        try
        {
            var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(basePath, "test.scene")) };
            var element = new Element
            {
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(Path.Combine(basePath, "element.layer"))
            };
            var rect = CreateRect(0, 0);
            var extrusion = new Extrusion3D();
            var scene3D = new Scene3D();
            element.AddObject(rect);
            element.AddObject(extrusion);
            element.AddObject(scene3D);
            scene.Children.Add(element);
            using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);

            CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);

            // Element.AddObject puts a portal in front of each flow operator; it draws nothing.
            Assert.That(
                frame.Objects.Select(o => o.GetOriginal()).Where(o => o is not PortalObject),
                Is.EqualTo(new EngineObject?[] { scene3D }));
            var sceneResource = frame.Objects.OfType<Scene3D.Resource>().Single();
            Object3D.Resource objectResource = sceneResource.Objects.Single();
            Assert.That(objectResource, Is.InstanceOf<Extrusion3D.Resource>());
            var extrusionResource = (Extrusion3D.Resource)objectResource;
            Assert.That(extrusionResource.Children.Select(c => c.GetOriginal()), Is.EqualTo(new[] { rect }));
        }
        finally
        {
            Directory.Delete(basePath, recursive: true);
        }
    }

    [Test]
    public void Defaults_ToAPbrMaterialThatCastsAndReceivesShadows_AndASolid40Deep()
    {
        var extrusion = new Extrusion3D();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(extrusion.Material.Value, Is.InstanceOf<PBRMaterial>());
            Assert.That(extrusion.SideMaterial.Value, Is.Null);
            Assert.That(extrusion.CastShadows.Value, Is.True);
            Assert.That(extrusion.ReceiveShadows.Value, Is.True);
            Assert.That(extrusion.Depth.Value, Is.EqualTo(40));
        }
    }

    // The front face lies where the drawables sit on a 2D canvas the size of the scene, at z = 0, and the solid
    // extends away from the viewer, so Position (0, 0, 0) shows it where 2D would.
    [Test]
    public void Layout_PutsTheFrontFaceWhereTheDrawablesSitInTwoDimensions_AndTheBackFaceAtDepth()
    {
        using Extrusion3D.Resource resource = LayOut(CreateRect(400, 150));

        // The rect covers (1160, 565, 400, 250) on the canvas, (200, 25) to (600, 275) around its center.
        (Vector3 frontMin, Vector3 frontMax) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        (Vector3 backMin, Vector3 backMax) = WorldBounds(resource, ExtrusionMeshBuilder.BackZ);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.ContentOffset, Is.EqualTo(new Vector3(400, 150, 20)));
            AssertVector(frontMin, new Vector3(200, 25, 0), "the front face's least corner");
            AssertVector(frontMax, new Vector3(600, 275, 0), "the front face's greatest corner");
            AssertVector(backMin, new Vector3(200, 25, 40), "the back face's least corner");
            AssertVector(backMax, new Vector3(600, 275, 40), "the back face's greatest corner");
        }
    }

    // The faces cover what the glyphs fill, where the text is drawn on the canvas, line by line.
    [Test]
    public void TextFaces_CoverTheGlyphsFill_WhereTheTextSitsOnTheCanvas()
    {
        TextBlock text = CreateText("Beutl\n押し出し", -300, 120);
        using Extrusion3D.Resource resource = LayOut(text);
        var block = (TextBlock.Resource)resource.Children.Single();

        double expectedArea = 0;
        foreach (Span<FormattedText> line in block.GetTextElements().Lines)
        {
            foreach (FormattedText item in line)
                expectedArea += CoverageArea(item.GetFillPath());
        }

        Rect painted = MeasureOnCanvas(block, s_canvas);
        double area = FrontArea(resource.GetPartMesh(0)!);
        (Vector3 min, Vector3 max) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        TestContext.Out.WriteLine($"area {area} against {expectedArea}; painted {painted}; front {min} to {max}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expectedArea, Is.GreaterThan(10000), "The text must fill something to compare.");
            Assert.That(area, Is.EqualTo(expectedArea).Within(0.2).Percent);
            AssertVector(min, new Vector3(painted.Left - 960, painted.Top - 540, 0), "the front face's least corner", 0.25f);
            AssertVector(max, new Vector3(painted.Right - 960, painted.Bottom - 540, 0), "the front face's greatest corner", 0.25f);
        }
    }

    [Test]
    public void AStrokeWithoutAFill_ExtrudesTheStroke()
    {
        RectShape rect = CreateRect(0, 0);
        rect.Fill.Value = null;
        rect.Pen.Value = new Pen { Thickness = { Value = 20 } };

        using Extrusion3D.Resource resource = LayOut(rect);

        // A centred stroke 20 wide around 400 x 250: 420 x 270 outside, 380 x 230 inside.
        Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(420 * 270 - 380 * 230).Within(1));
    }

    [Test]
    public void AFillAndAStroke_ExtrudeTheirUnion()
    {
        RectShape rect = CreateRect(0, 0);
        rect.Pen.Value = new Pen { Thickness = { Value = 20 } };

        using Extrusion3D.Resource resource = LayOut(rect);

        Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(420 * 270).Within(1));
    }

    // Both contours run the same way, so only the even-odd rule leaves the inner square open. Beside another shape
    // the path reaches the union of what is painted; alone it goes to the outline as it is.
    [TestCase(false)]
    [TestCase(true)]
    public void AnEvenOddPath_KeepsItsHoles(bool besideAnotherShape)
    {
        var geometry = PathGeometry.Parse("M0,0 L300,0 L300,300 L0,300 Z M100,100 L200,100 L200,200 L100,200 Z");
        geometry.FillType.Value = PathFillType.EvenOdd;
        var shape = new GeometryShape { Data = { Value = geometry }, Fill = { Value = Brushes.White } };
        Drawable[] children = besideAnotherShape ? [shape, CreateRect(-700, 0)] : [shape];

        using Extrusion3D.Resource resource = LayOut(children);

        double expected = 300 * 300 - 100 * 100 + (besideAnotherShape ? 400 * 250 : 0);
        Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(expected).Within(1));
    }

    // A shadow far off the rect changes what is drawn but not the outline, which is taken before filter effects.
    [Test]
    public void AFilterEffect_LeavesTheOutlineAsItIs()
    {
        RectShape shadowed = CreateRect(100, 50);
        shadowed.FilterEffect.Value = new DropShadow
        {
            Position = { Value = new Point(300, 300) },
            Sigma = { Value = new Size(10, 10) },
        };

        using Extrusion3D.Resource plain = LayOut(CreateRect(100, 50));
        using Extrusion3D.Resource withEffect = LayOut(shadowed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withEffect.GetPartMesh(0)!.GetVertices().ToArray(),
                Is.EqualTo(plain.GetPartMesh(0)!.GetVertices().ToArray()));
            Assert.That(withEffect.ContentOffset, Is.EqualTo(plain.ContentOffset));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AnImageOrADisabledDrawable_BuildsNothing(bool image)
    {
        string path = Path.Combine(Path.GetTempPath(), $"beutl_extrusion3d_{Guid.NewGuid():N}.png");
        try
        {
            Drawable drawable = image
                ? new SourceImage { Source = { Value = TestImages.WriteImage(path, size: 64) } }
                : CreateRect(0, 0);
            drawable.IsEnabled.Value = image;

            using Extrusion3D.Resource resource = LayOut(drawable);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resource.GetMesh(), Is.Null);
                Assert.That(resource.GetPartMesh(0), Is.Null);
                Assert.That(resource.GetPartMesh(1), Is.Null);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void WithoutDrawables_DrawsNothing()
    {
        using Extrusion3D.Resource resource = LayOut();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.PartCount, Is.EqualTo(2));
            Assert.That(resource.GetMesh(), Is.Null);
            Assert.That(resource.GetPartMesh(0), Is.Null);
            Assert.That(resource.GetPartMesh(1), Is.Null);
        }
    }

    [Test]
    public void ChangingTheDepth_KeepsTheMesh_AndMovesOnlyTheWorldMatrix()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateText("Beutl"));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        Matrix4x4 before = resource.GetWorldMatrix();

        extrusion.Depth.Value = 100;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        (Vector3 backMin, _) = WorldBounds(resource, ExtrusionMeshBuilder.BackZ);
        (Vector3 frontMin, _) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        using (Assert.EnterMultipleScope())
        {
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
            Assert.That(resource.GetWorldMatrix(), Is.Not.EqualTo(before));
            Assert.That(frontMin.Z, Is.EqualTo(0).Within(1e-3f));
            Assert.That(backMin.Z, Is.EqualTo(100).Within(1e-3f));
        }
    }

    // A drawable aligned to an edge of the canvas moves when the scene's size does, so the solid is built again.
    [Test]
    public void ChangingTheSceneSize_LaysTheDrawablesOutAgain()
    {
        RectShape rect = CreateRect(0, 0);
        rect.AlignmentX.Value = AlignmentX.Left;
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        int built = resource.GetPartMesh(0)!.Version;
        // The rect covers x 0 to 400, so its center is 200 from the left edge of a canvas 1920 wide.
        AssertVector(resource.ContentOffset, new Vector3(200 - 960, 0, 20), "the offset on the first canvas");

        resource.UpdateLayout(new Size(640, 360), density: 1);

        Assert.That(resource.GetPartMesh(0)!.Version, Is.Not.EqualTo(built));
        AssertVector(resource.ContentOffset, new Vector3(200 - 320, 0, 20), "the offset on the smaller canvas");
    }

    // A drawable at the top-left corner paints the same paths on a canvas of any size, so the meshes stay and only
    // the offset from the canvas's center follows.
    [Test]
    public void ChangingTheSceneSize_KeepsTheMeshOfADrawableAtTheTopLeftCorner()
    {
        RectShape rect = CreateRect(0, 0);
        rect.AlignmentX.Value = AlignmentX.Left;
        rect.AlignmentY.Value = AlignmentY.Top;
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        // The rect covers (0, 0) to (400, 250), so its center is (200, 125) from the corner of either canvas.
        AssertVector(resource.ContentOffset, new Vector3(200 - 960, 125 - 540, 20), "the offset on the first canvas");

        resource.UpdateLayout(new Size(640, 360), density: 1);

        using (Assert.EnterMultipleScope())
        {
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
            AssertVector(resource.ContentOffset, new Vector3(200 - 320, 125 - 180, 20), "the offset on the smaller canvas");
        }
    }

    // A fill paints the same paths in any color, so the meshes stay when its color changes, as an animated color
    // does on every frame, and when another brush takes its place.
    [TestCase(false)]
    [TestCase(true)]
    public void ChangingOnlyTheFill_KeepsTheMeshes(bool text)
    {
        TextBlock block = CreateText("Beutl");
        RectShape rect = CreateRect(100, 50);
        IExpressionProperty<Brush?> fill = text ? block.Fill : rect.Fill;
        var brush = new SolidColorBrush(Colors.Red);
        fill.Value = brush;
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(text ? block : rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        int laidOut = resource.Version;

        brush.Color.Value = Colors.Blue;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        int recolored = resource.Version;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recolored, Is.Not.EqualTo(laidOut), "The new color must reach the resource.");
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
        }

        fill.Value = new SolidColorBrush(Colors.Green);
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Version, Is.Not.EqualTo(recolored), "The new brush must reach the resource.");
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
        }
    }

    public enum OutlineChange
    {
        Width,
        StrokeAdded,
        StrokeThickness,
        Translation,
        FillRule,
        ConicWeight,
    }

    // Each change moves the paths the drawable paints. The fill rule and the conic weight do so without moving a
    // point or the bounds.
    [TestCase(OutlineChange.Width)]
    [TestCase(OutlineChange.StrokeAdded)]
    [TestCase(OutlineChange.StrokeThickness)]
    [TestCase(OutlineChange.Translation)]
    [TestCase(OutlineChange.FillRule)]
    [TestCase(OutlineChange.ConicWeight)]
    public void ChangingTheOutline_RebuildsTheMeshes(OutlineChange change)
    {
        RectShape rect = CreateRect(100, 50);
        var pen = new Pen { Thickness = { Value = 20 } };
        Drawable drawable = rect;
        Action apply;
        switch (change)
        {
            case OutlineChange.Width:
                apply = () => rect.Width.Value = 500;
                break;
            case OutlineChange.StrokeAdded:
                apply = () => rect.Pen.Value = pen;
                break;
            case OutlineChange.StrokeThickness:
                rect.Pen.Value = pen;
                apply = () => pen.Thickness.Value = 30;
                break;
            case OutlineChange.Translation:
                apply = () => ((TranslateTransform)rect.Transform.Value!).X.Value = 110;
                break;
            case OutlineChange.FillRule:
                // Both squares run the same way, so the winding rule fills the inner one that even-odd leaves open.
                var squares = PathGeometry.Parse("M0,0 L300,0 L300,300 L0,300 Z M100,100 L200,100 L200,200 L100,200 Z");
                squares.FillType.Value = PathFillType.EvenOdd;
                drawable = new GeometryShape { Data = { Value = squares }, Fill = { Value = Brushes.White } };
                apply = () => squares.FillType.Value = PathFillType.Winding;
                break;
            default:
                var conic = new ConicSegment(new Point(300, 0), new Point(300, 300), 0.5f);
                var figure = new PathFigure { StartPoint = { Value = new Point(0, 0) }, IsClosed = { Value = true } };
                figure.Segments.Add(conic);
                var bulge = new PathGeometry();
                bulge.Figures.Add(figure);
                drawable = new GeometryShape { Data = { Value = bulge }, Fill = { Value = Brushes.White } };
                apply = () => conic.Weight.Value = 2;
                break;
        }

        var extrusion = new Extrusion3D();
        extrusion.Children.Add(drawable);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);

        apply();
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        // What a first layout of the changed drawable builds.
        using Extrusion3D.Resource fresh = LayOut(extrusion, s_canvas);
        using (Assert.EnterMultipleScope())
        {
            faces.AssertRebuilt(resource, 0);
            walls.AssertRebuilt(resource, 1);
            Assert.That(MeshState.Of(resource, 0).Vertices, Is.Not.EqualTo(faces.Vertices), "The faces must differ.");
            Assert.That(MeshState.Of(resource, 0).Vertices, Is.EqualTo(MeshState.Of(fresh, 0).Vertices));
            Assert.That(MeshState.Of(resource, 1).Vertices, Is.EqualTo(MeshState.Of(fresh, 1).Vertices));
            Assert.That(resource.ContentOffset, Is.EqualTo(fresh.ContentOffset));
        }
    }

    // An ellipse in the rect's place has the rect's bounds, so only the paths themselves tell the two apart.
    [Test]
    public void AnEllipseInPlaceOfARectWithItsBounds_RebuildsTheMeshes()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(100, 50));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        (Vector3 rectMin, Vector3 rectMax) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(400 * 250).Within(1));

        extrusion.Children.Clear();
        extrusion.Children.Add(new EllipseShape
        {
            Width = { Value = 400 },
            Height = { Value = 250 },
            Fill = { Value = Brushes.Red },
            Transform = { Value = new TranslateTransform(100, 50) },
        });
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        (Vector3 min, Vector3 max) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        using (Assert.EnterMultipleScope())
        {
            AssertVector(min, rectMin, "the ellipse's least corner", 0.01f);
            AssertVector(max, rectMax, "the ellipse's greatest corner", 0.01f);
            faces.AssertRebuilt(resource, 0);
            walls.AssertRebuilt(resource, 1);
            Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(Math.PI * 200 * 125).Within(0.5).Percent);
        }
    }

    // Nothing painted is a state of its own: the solid goes with its only drawable and comes back with an equal one.
    [Test]
    public void RemovingTheOnlyDrawable_EmptiesTheSolid_AndAnEqualOneBuildsItAgain()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(100, 50));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        Vertex3D[] faces = MeshState.Of(resource, 0).Vertices;
        Vertex3D[] walls = MeshState.Of(resource, 1).Vertices;
        Vector3 offset = resource.ContentOffset;

        extrusion.Children.Clear();
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.GetMesh(), Is.Null);
            Assert.That(resource.GetPartMesh(0), Is.Null);
            Assert.That(resource.GetPartMesh(1), Is.Null);
            Assert.That(resource.ContentOffset, Is.EqualTo(Vector3.Zero));
        }

        extrusion.Children.Add(CreateRect(100, 50));
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(faces, Is.Not.Empty);
            Assert.That(resource.GetPartMesh(0)?.GetVertices().ToArray(), Is.EqualTo(faces));
            Assert.That(resource.GetPartMesh(1)?.GetVertices().ToArray(), Is.EqualTo(walls));
            Assert.That(resource.ContentOffset, Is.EqualTo(offset));
        }
    }

    // Frames that change nothing the outline comes from reuse the mesh; editing the text rebuilds it.
    [Test]
    public void FramesThroughTheFlow_RebuildOnlyWhenTheTextChanges()
    {
        string basePath = Path.Combine(Path.GetTempPath(), $"beutl_extrusion3d_{Guid.NewGuid():N}");
        Directory.CreateDirectory(basePath);
        try
        {
            var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(basePath, "test.scene")) };
            var element = new Element
            {
                Length = { Value = MediaTime.FromSeconds(2) },
                Uri = new Uri(Path.Combine(basePath, "element.layer"))
            };
            TextBlock text = CreateText("Beutl");
            element.AddObject(text);
            element.AddObject(new Extrusion3D());
            element.AddObject(new Scene3D());
            scene.Children.Add(element);
            using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);

            Extrusion3D.Resource first = Evaluate(MediaTime.Zero);
            MeshState faces = MeshState.Of(first, 0);
            MeshState walls = MeshState.Of(first, 1);

            Extrusion3D.Resource second = Evaluate(MediaTime.FromSeconds(1));
            Assert.That(second, Is.SameAs(first), "The frames must share the resource for the mesh to carry over.");
            faces.AssertUnchanged(second, 0);
            walls.AssertUnchanged(second, 1);

            // The fill's color reaches the extrusion but is no part of the outline.
            int version = second.Version;
            text.Fill.Value = new SolidColorBrush(Colors.Red);
            Extrusion3D.Resource recolored = Evaluate(MediaTime.FromSeconds(1));
            Assert.That(recolored.Version, Is.Not.EqualTo(version), "The new color must reach the extrusion.");
            faces.AssertUnchanged(recolored, 0);
            walls.AssertUnchanged(recolored, 1);

            text.Text.Value = "Beutl 3D";
            Extrusion3D.Resource third = Evaluate(MediaTime.FromSeconds(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(third.GetPartMesh(0), Is.SameAs(faces.Part), "A rebuild keeps the mesh resources.");
                Assert.That(MeshState.Of(third, 0).Vertices, Is.Not.SameAs(faces.Vertices));
                Assert.That(MeshState.Of(third, 1).Vertices, Is.Not.SameAs(walls.Vertices));
                Assert.That(third.GetPartMesh(0)!.Version, Is.Not.EqualTo(faces.Version));
            }

            Extrusion3D.Resource Evaluate(MediaTime time)
            {
                CompositionFrame frame = compositor.EvaluateGraphics(time);
                var extrusion = (Extrusion3D.Resource)frame.Objects.OfType<Scene3D.Resource>().Single().Objects.Single();
                extrusion.UpdateLayout(s_canvas, density: 1);
                return extrusion;
            }
        }
        finally
        {
            Directory.Delete(basePath, recursive: true);
        }
    }

    // Only shadow passes read a part's vertices before it is drawn, so a part that neither casts nor receives shadows
    // goes to the device without anything reading it first. A rebuild must still replace what is there.
    [Test]
    public void ARebuiltMesh_ReplacesWhatTheDeviceHolds_ThoughNothingReadItFirst()
    {
        TextBlock text = CreateText("Beutl");
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(text);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        IGraphicsContext device = CreateBufferingContext();
        Mesh.Resource faces = resource.GetPartMesh(0)!;
        MeshBufferUploadHelper.Ensure(device, faces);
        int uploaded = faces.UploadedIndexCount;

        text.Text.Value = "Beutl 3D";
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);
        MeshBufferUploadHelper.Ensure(device, faces);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(faces.UploadedIndexCount, Is.Not.EqualTo(uploaded));
            Assert.That(faces.UploadedIndexCount, Is.EqualTo(faces.IndexCount));
        }
    }

    [Test]
    public void TheWalls_UseTheMaterial_UntilASideMaterialIsSet()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(0, 0));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.GetPartMesh(0), Is.SameAs(resource.GetMesh()));
            Assert.That(resource.GetPartMesh(1), Is.Not.Null.And.Not.SameAs(resource.GetMesh()));
            Assert.That(resource.GetPartMaterial(0), Is.SameAs(resource.Material));
            Assert.That(resource.GetPartMaterial(1), Is.SameAs(resource.Material));
        }

        extrusion.SideMaterial.Value = new UnlitMaterial();
        Reconcile(extrusion, resource);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.GetPartMaterial(0), Is.SameAs(resource.Material));
            Assert.That(resource.GetPartMaterial(1), Is.InstanceOf<UnlitMaterial.Resource>());
            Assert.That(resource.GetPartMaterial(1), Is.SameAs(resource.SideMaterial));
        }
    }

    // The scene lays every object out as it records, so an extrusion has its meshes by the time it is drawn.
    [Test]
    public void RecordingTheScene_LaysTheExtrusionOut()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(0, 0));
        var scene = new Scene3D { RenderWidth = { Value = 640 }, RenderHeight = { Value = 360 } };
        using var resource = (Scene3D.Resource)scene.ToResource(CreateContext());
        var extrusionResource = (Extrusion3D.Resource)extrusion.ToResource(CreateContext());
        resource.Objects.Add(extrusionResource);
        Assert.That(extrusionResource.GetMesh(), Is.Null, "Nothing is laid out before the scene records.");
        using var node = new Scene3DRenderNode(resource);
        using var request = new RenderRequest(new RenderRequestOptions(
            RenderIntent.Preview,
            RenderRequestPurpose.Frame,
            targetDomain: new Rect(0, 0, 640, 360),
            cachePolicy: RenderCacheOptions.Disabled));

        _ = new RenderRequestRecorder(request).Record(node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(extrusionResource.GetPartMesh(0), Is.Not.Null);
            Assert.That(extrusionResource.GetPartMesh(1), Is.Not.Null);
            // The rect sits at the center of a 640 x 360 canvas.
            Assert.That(extrusionResource.ContentOffset, Is.EqualTo(new Vector3(0, 0, 20)));
        }
    }

    // Append composes after the transforms above it and Set replaces them, as ImmediateCanvas.PushTransform does.
    [Test]
    public void TheArea_ComposesTransformsAsTheCanvasDoes()
    {
        using var root = new ContainerRenderNode();
        var translate = new TransformRenderNode(Matrix.CreateTranslation(100, 0), TransformOperator.Prepend);
        var appended = new TransformRenderNode(Matrix.CreateScale(2, 2), TransformOperator.Append);
        appended.AddChild(new RectangleRenderNode(new Rect(0, 0, 10, 10), Brushes.Resource.White, null));
        var set = new TransformRenderNode(Matrix.CreateTranslation(500, 500), TransformOperator.Set);
        set.AddChild(new RectangleRenderNode(new Rect(0, 0, 10, 10), Brushes.Resource.White, null));
        translate.AddChild(appended);
        translate.AddChild(set);
        root.AddChild(translate);

        using SKPath area = PaintedArea.Collect(root)!;

        using (Assert.EnterMultipleScope())
        {
            // Translated, then doubled: (200, 0) to (220, 20). Doubled first would cover (100, 0) to (120, 20).
            Assert.That(area.Contains(210, 10), Is.True);
            Assert.That(area.Contains(110, 5), Is.False);
            // Set: (500, 500) to (510, 510), not offset by the translation above it.
            Assert.That(area.Contains(505, 505), Is.True);
            Assert.That(area.Contains(605, 505), Is.False);
        }
    }

    // Rectangles and ellipses are filled and stroked as the canvas draws them: the stroke through PenHelper.
    [Test]
    public void TheArea_FillsAndStrokesRectanglesAndEllipses()
    {
        using var pen = (Pen.Resource)new Pen { Thickness = { Value = 20 } }.ToResource(CompositionContext.Default);
        using var root = new ContainerRenderNode();
        root.AddChild(new RectangleRenderNode(new Rect(0, 0, 400, 250), null, pen));
        root.AddChild(new EllipseRenderNode(new Rect(1000, 0, 200, 100), Brushes.Resource.White, null));
        root.AddChild(new EllipseRenderNode(new Rect(0, 1000, 100, 100), null, null));

        using SKPath area = PaintedArea.Collect(root)!;
        ExtrusionOutline outline = ExtrusionOutline.Create(area)!;

        // The stroked rect's ring and the filled ellipse; the ellipse with neither paints nothing.
        double expected = 420 * 270 - 380 * 230 + Math.PI * 100 * 50;
        Assert.That(OutlineArea(outline), Is.EqualTo(expected).Within(0.5).Percent);
        Assert.That(outline.Bounds.Bottom, Is.LessThan(1000));
    }

    // A track matte's matte only masks the content beside it, so its shapes add nothing.
    [Test]
    public void TheArea_LeavesOutATrackMattesMatte()
    {
        CompositionContext context = CreateContext();
        using Drawable.Resource content = CreateRect(0, 0).ToResource(context);
        using Drawable.Resource matte = new EllipseShape { Width = { Value = 1600 }, Height = { Value = 900 } }.ToResource(context);
        var matteContent = new TrackMatteContent();
        matteContent.Update([matte]);
        using var root = new ContainerRenderNode();
        var domain = new Rect(s_canvas);
        using (var graphics = new GraphicsContext2D(root, s_canvas))
        {
            using (graphics.PushNode(
                       domain,
                       static d => new TrackMatteRenderNode(MatteMode.Alpha, d),
                       static (node, d) => node.Update(MatteMode.Alpha, d)))
            {
                graphics.DrawDrawable(content);
                graphics.DrawNode(
                    matteContent,
                    static matte => new TrackMatteSourceRenderNode(matte, s_canvas, 1),
                    static (node, matte) => node.Update(matte, s_canvas, 1));
            }
        }

        using SKPath area = PaintedArea.Collect(root)!;

        Assert.That(area.TightBounds, Is.EqualTo(new SKRect(760, 415, 1160, 665)));
    }

    // Under the default camera the walls of content off the view's center show beside the front face, but the
    // front face itself shows exactly where the text is drawn in 2D.
    [Test]
    public void TheFrontFace_ShowsWhereTheTextIsDrawnInTwoDimensions()
    {
        IGraphicsContext graphics = VulkanTestEnvironment.EnsureAvailable();
        if (!graphics.Supports3DRendering)
            Assert.Ignore("3D rendering is unavailable.");

        // A 1080-high frame shows the z = 0 plane at one unit per pixel, so the frame and a 2D render of the
        // canvas share their pixels.
        var canvas = new Size(640, 1080);
        const int width = 640;
        const int height = 1080;
        TextBlock CreateBlock()
        {
            TextBlock block = CreateText("Beutl", -120, -300);
            block.FontWeight.Value = FontWeight.Bold;
            return block;
        }

        (byte[] coverage, byte[] frame) = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CreateContext();
            byte[] painted = RenderCoverage(CreateBlock(), canvas, context);

            var extrusion = new Extrusion3D
            {
                Material = { Value = new UnlitMaterial { Color = { Value = Colors.Red } } },
                SideMaterial = { Value = new UnlitMaterial { Color = { Value = Colors.Blue } } },
            };
            extrusion.Children.Add(CreateBlock());
            using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(context);
            using var resource = (Extrusion3D.Resource)extrusion.ToResource(context);
            resource.UpdateLayout(canvas, density: 1);
            using var renderer = new Renderer3D(graphics);
            renderer.Initialize(width, height);
            renderer.Render(context, camera, [resource], [], Colors.Black, Colors.White, 1);

            using SKSurface surface = renderer.CreateSkiaSurface()!;
            using SKImage image = surface.Snapshot();
            // SKBitmap.FromImage would read into 8 bits without the surface's linear color space.
            var pixels = new SKBitmap(image.Info);
            Assert.That(image.ReadPixels(pixels.Info, pixels.GetPixels(), pixels.RowBytes, 0, 0), Is.True);
            using var bitmap = new Bitmap(pixels);
            using Bitmap converted = bitmap.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
            return (painted, converted.GetPixelSpan().ToArray());
        });

        int faces = 0;
        int walls = 0;
        int mismatches = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                bool face = frame[i + 2] > 128 && frame[i] < 64;
                bool wall = frame[i] > 128 && frame[i + 2] < 64;
                faces += face ? 1 : 0;
                walls += wall ? 1 : 0;
                bool inside = coverage[(y * width) + x] >= 128;
                if (face != inside && !NearTheEdge(x, y))
                    mismatches++;
            }
        }

        TestContext.Out.WriteLine($"faces {faces}, walls {walls}, mismatches {mismatches}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(faces, Is.GreaterThan(5000), "The front face must show.");
            Assert.That(walls, Is.GreaterThan(500), "The walls of text off the view's center must show beside it.");
            Assert.That(mismatches, Is.Zero, "Beyond 1 px of the text's edge, the front face shows where 2D draws.");
        }

        // Whether a pixel within 1 px of this one lies on the other side of the 2D edge.
        bool NearTheEdge(int x, int y)
        {
            bool inside = coverage[(y * width) + x] >= 128;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    int ny = y + dy;
                    if (nx >= 0 && ny >= 0 && nx < width && ny < height && coverage[(ny * width) + nx] >= 128 != inside)
                        return true;
                }
            }

            return false;
        }
    }

    private static IGraphicsContext CreateBufferingContext()
    {
        var context = new Mock<IGraphicsContext>();
        context
            .Setup(x => x.CreateBuffer(It.IsAny<ulong>(), It.IsAny<BufferUsage>(), It.IsAny<MemoryProperty>()))
            .Returns((ulong size, BufferUsage _, MemoryProperty _) => new StubBuffer(size));
        return context.Object;
    }

    // The coverage the drawable paints on each pixel of a canvas rendered at one pixel per unit.
    private static byte[] RenderCoverage(Drawable drawable, Size canvas, CompositionContext context)
    {
        var coverage = new byte[(int)canvas.Width * (int)canvas.Height];
        using Drawable.Resource resource = drawable.ToResource(context);
        using var root = new ContainerRenderNode();
        using (var graphics = new GraphicsContext2D(root, canvas))
            graphics.DrawDrawable(resource);

        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(canvas),
            CacheOptions = RenderCacheOptions.Disabled,
        });
        using RenderNodeRasterization raster = renderer.Rasterize();
        using Bitmap bitmap = raster.Bitmap!.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
        int left = (int)MathF.Round(raster.Bounds.X);
        int top = (int)MathF.Round(raster.Bounds.Y);
        for (int y = 0; y < bitmap.Height; y++)
        {
            Span<byte> row = bitmap.GetRow(y);
            for (int x = 0; x < bitmap.Width; x++)
            {
                int cx = left + x;
                int cy = top + y;
                if (cx >= 0 && cy >= 0 && cx < canvas.Width && cy < canvas.Height)
                    coverage[(cy * (int)canvas.Width) + cx] = row[(x * 4) + 3];
            }
        }

        return coverage;
    }

    // Where the 2D pipeline places what the drawable paints on the canvas.
    private static Rect MeasureOnCanvas(Drawable.Resource drawable, Size canvas)
    {
        using var root = new ContainerRenderNode();
        using (var graphics = new GraphicsContext2D(root, canvas))
            graphics.DrawDrawable(drawable);

        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(canvas),
        });
        return renderer.Measure().OutputBounds;
    }

    // The area a path fills, from its anti-aliased coverage at four samples per unit along each axis.
    private static double CoverageArea(SKPath path)
    {
        if (path.IsEmpty)
            return 0;

        const int scale = 4;
        SKRect bounds = path.Bounds;
        int width = (int)Math.Ceiling(bounds.Width * scale) + 4;
        int height = (int)Math.Ceiling(bounds.Height * scale) + 4;
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Alpha8));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Empty);
            canvas.Scale(scale);
            canvas.Translate(-bounds.Left + 0.5f, -bounds.Top + 0.5f);
            using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Black };
            canvas.DrawPath(path, paint);
        }

        long sum = 0;
        foreach (byte value in bitmap.GetPixelSpan())
            sum += value;
        return sum / 255.0 / (scale * scale);
    }

    // The area of the faces mesh's front triangles.
    private static double FrontArea(Mesh.Resource faces)
    {
        ReadOnlySpan<Vertex3D> vertices = faces.GetVertices();
        ReadOnlySpan<uint> indices = faces.GetIndices();
        double area = 0;
        for (int i = 0; i < indices.Length; i += 3)
        {
            Vector3 a = vertices[(int)indices[i]].Position;
            Vector3 b = vertices[(int)indices[i + 1]].Position;
            Vector3 c = vertices[(int)indices[i + 2]].Position;
            if (a.Z == ExtrusionMeshBuilder.FrontZ)
                area += TriangleArea(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y), new Vector2(c.X, c.Y));
        }

        return area;
    }

    private static double OutlineArea(ExtrusionOutline outline)
    {
        double area = 0;
        for (int i = 0; i < outline.Triangles.Length; i += 3)
        {
            area += TriangleArea(
                outline.Points[outline.Triangles[i]],
                outline.Points[outline.Triangles[i + 1]],
                outline.Points[outline.Triangles[i + 2]]);
        }

        return area;
    }

    private static double TriangleArea(Vector2 a, Vector2 b, Vector2 c)
        => Math.Abs((((double)b.X - a.X) * ((double)c.Y - a.Y)) - (((double)b.Y - a.Y) * ((double)c.X - a.X))) / 2;

    // The world bounds of the faces mesh's vertices at the given mesh Z.
    private static (Vector3 Min, Vector3 Max) WorldBounds(Object3D.Resource resource, float z)
    {
        Matrix4x4 world = resource.GetWorldMatrix();
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (Vertex3D vertex in resource.GetPartMesh(0)!.GetVertices())
        {
            if (vertex.Position.Z != z)
                continue;

            Vector3 point = Vector3.Transform(vertex.Position, world);
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }

        return (min, max);
    }

    private static void AssertVector(Vector3 actual, Vector3 expected, string what, float tolerance = 1e-3f)
    {
        Assert.That(actual.X, Is.EqualTo(expected.X).Within(tolerance), $"{what}: X");
        Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(tolerance), $"{what}: Y");
        Assert.That(actual.Z, Is.EqualTo(expected.Z).Within(tolerance), $"{what}: Z");
    }

    // A part's mesh as it stands: the resource, its version and the arrays it was last given.
    private readonly record struct MeshState(Mesh.Resource Part, int Version, Vertex3D[] Vertices, uint[] Indices)
    {
        public static MeshState Of(Object3D.Resource resource, int part)
        {
            var mesh = (ModelMesh.Resource)resource.GetPartMesh(part)!;
            return new MeshState(
                mesh,
                mesh.Version,
                ImmutableCollectionsMarshal.AsArray(mesh.Vertices)!,
                ImmutableCollectionsMarshal.AsArray(mesh.Indices)!);
        }

        public void AssertUnchanged(Object3D.Resource resource, int part)
        {
            MeshState now = Of(resource, part);
            Assert.That(now.Part, Is.SameAs(Part), $"part {part}: the mesh resource");
            Assert.That(now.Version, Is.EqualTo(Version), $"part {part}: the mesh version");
            Assert.That(now.Vertices, Is.SameAs(Vertices), $"part {part}: the vertex array");
            Assert.That(now.Indices, Is.SameAs(Indices), $"part {part}: the index array");
        }

        // A rebuild keeps the mesh resource and gives it new arrays under a new version.
        public void AssertRebuilt(Object3D.Resource resource, int part)
        {
            MeshState now = Of(resource, part);
            Assert.That(now.Part, Is.SameAs(Part), $"part {part}: the mesh resource");
            Assert.That(now.Version, Is.Not.EqualTo(Version), $"part {part}: the mesh version");
            Assert.That(now.Vertices, Is.Not.SameAs(Vertices), $"part {part}: the vertex array");
            Assert.That(now.Indices, Is.Not.SameAs(Indices), $"part {part}: the index array");
        }
    }
}
