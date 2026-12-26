using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Beutl.Animation;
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
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Nodes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Media.TextFormatting;
using Beutl.ProjectSystem;
using Beutl.Serialization;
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

    private static TextBlock CreateText(string text, float x = 0, float y = 0) =>
        new()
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
                Uri = new Uri(Path.Combine(basePath, "element.layer")),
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
                Is.EqualTo(new EngineObject?[] { scene3D })
            );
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
            AssertVector(
                min,
                new Vector3(painted.Left - 960, painted.Top - 540, 0),
                "the front face's least corner",
                0.25f
            );
            AssertVector(
                max,
                new Vector3(painted.Right - 960, painted.Bottom - 540, 0),
                "the front face's greatest corner",
                0.25f
            );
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

    // Text of 72, where a second line 100 further down lies clear of the first one's bounds.
    private static TextBlock CreateLine(string text, float y = 0)
    {
        TextBlock line = CreateText(text, 0, y);
        line.Size.Value = 72;
        return line;
    }

    // "夏" has contours inside a hole, and holes in those. Each line is one path, whether the lines are two
    // drawables or one, and a union that turns contours around to give its paths one winding fills such holes.
    [TestCase(false)]
    [TestCase(true)]
    public void GlyphsWithHolesOnTwoLines_KeepTheirRingsHolesAndArea(bool inOneTextBlock)
    {
        using Extrusion3D.Resource first = LayOut(CreateLine("夏"));
        using Extrusion3D.Resource second = LayOut(CreateLine("可"));
        using Extrusion3D.Resource both = inOneTextBlock
            ? LayOut(CreateLine("夏\n可"))
            : LayOut(CreateLine("夏"), CreateLine("可", 100));

        ExtrusionOutline[] alone = [first.Outline!, second.Outline!];
        ExtrusionOutline together = both.Outline!;
        TestContext.Out.WriteLine(
            $"alone: {string.Join(" and ", alone.Select(Describe))}; together: {Describe(together)}"
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(alone.Select(CountHoles), Is.All.Positive, "Each glyph must have a hole to keep.");
            Assert.That(together.Rings, Has.Length.EqualTo(alone.Sum(outline => outline.Rings.Length)));
            Assert.That(CountHoles(together), Is.EqualTo(alone.Sum(CountHoles)));
            Assert.That(OutlineArea(together), Is.EqualTo(alone.Sum(OutlineArea)).Within(0.01).Percent);
        }

        static string Describe(ExtrusionOutline outline) =>
            $"{outline.Rings.Length} rings, {CountHoles(outline)} holes, area {OutlineArea(outline):F1}";
    }

    // Drawables that each paint one path, in arrangements that tell the ways to unite paths apart.
    private static IEnumerable<TestCaseData> DrawablesToUnite()
    {
        // Paths with holes whose bounds are apart.
        yield return Case("TwoLinesOfGlyphs", () =>
            [CreateLine("永遠の春夏秋冬風景画"), CreateLine("東京特許許可局鳥歌朝", 100)]
        );

        // The copy's contours run the other way, so appended to the text under the winding rule they would cancel
        // it where the two overlap.
        yield return Case("TextUnderItsMirroredCopy", () =>
        {
            TextBlock mirrored = CreateText("F夏");
            mirrored.Transform.Value = new ScaleTransform(-100, 100);
            return [CreateText("F夏"), mirrored];
        });

        // The two paths of text with a pen. The stroke covers the fill's edge everywhere.
        yield return Case("TheFillOfTextAndTheStrokeOfItsPen", () =>
        {
            TextBlock stroke = CreateLine("夏可");
            stroke.Fill.Value = null;
            stroke.Pen.Value = CreateTextPen();
            return [CreateLine("夏可"), stroke];
        });

        // Both squares of the frame run the same way, so only its own rule leaves the inner one open, and the rect
        // crosses that hole.
        yield return Case("AnEvenOddFrameUnderAWindingRect", () =>
        {
            var geometry = PathGeometry.Parse("M0,0 L300,0 L300,300 L0,300 Z M100,100 L200,100 L200,200 L100,200 Z");
            geometry.FillType.Value = PathFillType.EvenOdd;
            var frame = new GeometryShape { Data = { Value = geometry }, Fill = { Value = Brushes.White } };
            var rect = new RectShape
            {
                Width = { Value = 120 },
                Height = { Value = 400 },
                Fill = { Value = Brushes.White },
                Transform = { Value = new TranslateTransform(100, 0) },
            };
            return [frame, rect];
        });

        // A convex path over one that is not, which reaches past it on both sides. The two run opposite ways, so
        // under one winding rule the rect would cut the text where it should cover it.
        yield return Case("TextUnderARect", () => [CreateText("夏可B8"), CreateRect(0, 0)]);

        // A stroke that ends exactly at the letters' edge, so the two paths share it point for point.
        foreach (StrokeAlignment alignment in new[] { StrokeAlignment.Outside, StrokeAlignment.Inside })
        {
            yield return Case($"TextAndItsStroke{alignment}AsAnotherDrawable", () =>
            {
                TextBlock stroke = CreateTextWithPen(alignment, StrokeOrder.AboveFill, split: false);
                stroke.Fill.Value = null;
                return [CreateLine(PenText), stroke];
            });
        }

        yield return Case("TheSameTextThreeTimes", () =>
            [CreateLine("夏可B8"), CreateLine("夏可B8"), CreateLine("夏可B8")]
        );

        // Edge to edge, where the edges are whole numbers and where they are not.
        yield return Case("RectsEdgeToEdge", () =>
            [
                .. Enumerable
                    .Range(0, 30)
                    .Select(i =>
                        (Drawable)
                            new RectShape
                            {
                                Width = { Value = 33.3f },
                                Height = { Value = 20 },
                                Fill = { Value = Brushes.White },
                                Transform = { Value = new TranslateTransform((i % 6) * 33.3f, (i / 6) * 20) },
                            }
                    ),
            ]
        );

        yield return Case("EllipsesInARowThatOverlapTheirNeighbours", () =>
            [
                .. Enumerable
                    .Range(0, 48)
                    .Select(i =>
                        (Drawable)
                            new EllipseShape
                            {
                                Width = { Value = 50 },
                                Height = { Value = 44 },
                                Fill = { Value = Brushes.White },
                                Transform = { Value = new TranslateTransform((i - 23.5f) * 34, (i % 3) * 12) },
                            }
                    ),
            ]
        );

        yield return Case("GlyphsInARowThatOverlapTheirNeighbours", () =>
            [
                .. "永遠の春夏秋冬風景画東京特許許可局鳥歌朝".Select(
                    (glyph, i) =>
                    {
                        TextBlock text = CreateLine(glyph.ToString());
                        text.Transform.Value = new TranslateTransform((i - 9.5f) * 50, (i % 2) * 20);
                        return (Drawable)text;
                    }
                ),
            ]
        );

        static TestCaseData Case(string name, Func<Drawable[]> create) =>
            new TestCaseData(create).SetArgDisplayNames(name);
    }

    private static Pen CreateTextPen() => new() { Thickness = { Value = 2 }, Brush = { Value = Brushes.White } };

    // The outline is held against what the paths paint one by one, which no union has a part in.
    [TestCaseSource(nameof(DrawablesToUnite))]
    public void TheUnion_PaintsWhatItsPathsPaint_EachByItsOwnFillRule(Func<Drawable[]> create)
    {
        CompositionContext context = CreateContext();
        Drawable.Resource[] drawables = [.. create().Select(drawable => drawable.ToResource(context))];
        SKPath[] paths = [.. drawables.Select(PaintedPath)];
        try
        {
            using PaintedPaths painted = PaintedArea.CollectPaths(drawables, s_canvas);
            using var onePathEach = new PaintedPaths([.. paths.Select(path => new SKPath(path))]);
            Assert.That(painted.Matches(onePathEach), Is.True, "The drawables together paint the path of each.");

            ExtrusionOutline? outline = ExtrusionOutline.Create(painted.Paths);

            Assert.That(outline, Is.Not.Null);
            using SKPath united = CreatePath(outline!);
            (int different, int covered) = ComparePainted(paths, united);
            TestContext.Out.WriteLine(
                $"{paths.Length} paths, {covered} pixels painted, {different} painted differently"
            );
            using (Assert.EnterMultipleScope())
            {
                Assert.That(covered, Is.GreaterThan(10_000), "The paths must paint something to compare.");
                Assert.That(different, Is.Zero);
            }
        }
        finally
        {
            foreach (SKPath path in paths)
                path.Dispose();
            foreach (Drawable.Resource drawable in drawables)
                drawable.Dispose();
        }
    }

    // A pen makes two paths of one text, its fill and its stroke, so text with a pen is united even on one line.
    [Test]
    public void TextWithAPen_KeepsTheLettersHoles_NarrowedByTheStroke()
    {
        TextBlock withPen = CreateLine("夏可");
        withPen.Pen.Value = CreateTextPen();

        using Extrusion3D.Resource plain = LayOut(CreateLine("夏可"));
        using Extrusion3D.Resource stroked = LayOut(withPen);

        ExtrusionOutline fill = plain.Outline!;
        ExtrusionOutline both = stroked.Outline!;
        TestContext.Out.WriteLine(
            $"fill: {CountHoles(fill)} holes of {HoleArea(fill):F1}, area {OutlineArea(fill):F1}; "
                + $"with the pen: {CountHoles(both)} holes of {HoleArea(both):F1}, area {OutlineArea(both):F1}"
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CountHoles(fill), Is.Positive, "The glyphs must have holes to keep.");
            Assert.That(CountHoles(both), Is.EqualTo(CountHoles(fill)));
            Assert.That(HoleArea(both), Is.Positive.And.LessThan(HoleArea(fill)));
            Assert.That(OutlineArea(both), Is.GreaterThan(OutlineArea(fill)));
        }
    }

    // Skia's path operations get this text wrong with a pen along its edge.
    private const string PenText = "書道龍拡張夏可";

    private static TextBlock CreateTextWithPen(StrokeAlignment alignment, StrokeOrder order, bool split)
    {
        TextBlock text = CreateLine(PenText);
        text.SplitByCharacters.Value = split;
        text.Pen.Value = new Pen
        {
            Thickness = { Value = 8 },
            Brush = { Value = Brushes.White },
            StrokeAlignment = { Value = alignment },
            StrokeOrder = { Value = order },
        };
        return text;
    }

    // Such a stroke ends exactly at the letters' edge, along which path operations leave out areas or fail. With strokes
    // below the fill the two are painted by nodes of their own, and with split characters so is every letter.
    [Test]
    public void TextWithAPenAlongTheLettersEdge_CoversItsFillAndItsStroke(
        [Values(StrokeAlignment.Outside, StrokeAlignment.Inside)] StrokeAlignment alignment,
        [Values] StrokeOrder order,
        [Values] bool split
    )
    {
        CompositionContext context = CreateContext();
        // The pen outside the letters paints, together with the fill, what a centered one of twice its thickness does.
        TextBlock band = CreateTextWithPen(StrokeAlignment.Center, StrokeOrder.AboveFill, split: false);
        band.Fill.Value = null;
        band.Pen.Value!.Thickness.Value *= 2;
        using Drawable.Resource fillResource = CreateLine(PenText).ToResource(context);
        using Drawable.Resource bandResource = band.ToResource(context);
        using SKPath fillPath = PaintedPath(fillResource);
        using SKPath bandPath = PaintedPath(bandResource);
        SKPath[] expected = alignment == StrokeAlignment.Outside ? [fillPath, bandPath] : [fillPath];

        using Extrusion3D.Resource extrusion = LayOut(CreateTextWithPen(alignment, order, split));

        Assert.That(extrusion.Outline, Is.Not.Null);
        using SKPath outline = CreatePath(extrusion.Outline!);
        (int different, int covered) = ComparePainted(expected, outline);
        TestContext.Out.WriteLine($"{covered} pixels painted, {different} painted differently");
        Assert.That(different, Is.Zero);
    }

    // The stroke is collected once, not for each of the passes that paint the text, and not at all inside the letters.
    [Test]
    public void TextWithAPenAlongTheLettersEdge_GivesTheFillAndTheBandAlongIt(
        [Values(StrokeAlignment.Outside, StrokeAlignment.Inside)] StrokeAlignment alignment,
        [Values] StrokeOrder order
    )
    {
        CompositionContext context = CreateContext();
        TextBlock band = CreateTextWithPen(StrokeAlignment.Center, StrokeOrder.AboveFill, split: false);
        band.Fill.Value = null;
        band.Pen.Value!.Thickness.Value *= 2;
        using Drawable.Resource fillResource = CreateLine(PenText).ToResource(context);
        using Drawable.Resource bandResource = band.ToResource(context);
        using Drawable.Resource text = CreateTextWithPen(alignment, order, split: false).ToResource(context);

        using PaintedPaths painted = PaintedArea.CollectPaths([text], s_canvas);

        SKPath fillPath = PaintedPath(fillResource);
        SKPath bandPath = PaintedPath(bandResource);
        // The pass below the fill comes first.
        using var expected = new PaintedPaths(
            (alignment, order) switch
            {
                (StrokeAlignment.Inside, _) => [fillPath],
                (_, StrokeOrder.BelowFill) => [bandPath, fillPath],
                _ => [fillPath, bandPath],
            }
        );
        Assert.That(painted.Matches(expected), Is.True);
    }

    // Without a painted fill the stroke is all there is, so it stays as it is drawn: a ring that ends at the edge.
    [TestCase(StrokeAlignment.Outside, 420 * 270 - 400 * 250)]
    [TestCase(StrokeAlignment.Inside, 400 * 250 - 380 * 230)]
    public void AStrokeAlone_EndsAtTheEdgeOfTheFillItDoesNotHave(StrokeAlignment alignment, float expected)
    {
        RectShape rect = CreateRect(0, 0);
        rect.Fill.Value = null;
        rect.Pen.Value = new Pen
        {
            Thickness = { Value = 10 },
            Brush = { Value = Brushes.White },
            StrokeAlignment = { Value = alignment },
        };

        using Extrusion3D.Resource extrusion = LayOut(rect);

        Assert.That(OutlineArea(extrusion.Outline!), Is.EqualTo(expected).Within(0.1));
    }

    // An offset pushes the stroke off the fill, so the gap between the two stays open.
    [Test]
    public void AStrokeOutsideWithAnOffset_KeepsTheGapToTheFill()
    {
        RectShape rect = CreateRect(0, 0);
        rect.Pen.Value = new Pen
        {
            Thickness = { Value = 10 },
            Offset = { Value = 20 },
            Brush = { Value = Brushes.White },
            StrokeAlignment = { Value = StrokeAlignment.Outside },
        };

        using Extrusion3D.Resource extrusion = LayOut(rect);

        // The fill, and the ring from 20 to 30 outside its edge.
        Assert.That(OutlineArea(extrusion.Outline!), Is.EqualTo(400 * 250 + 460 * 310 - 440 * 290).Within(0.1));
    }

    private static SKPath CreatePath(ExtrusionOutline outline)
    {
        using var builder = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        foreach (ExtrusionRing ring in outline.Rings)
            ExtrusionOutline.AppendContour(builder, outline.Points.AsSpan(ring.Start, ring.Count));
        return builder.Detach();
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
            Assert.That(
                withEffect.GetPartMesh(0)!.GetVertices().ToArray(),
                Is.EqualTo(plain.GetPartMesh(0)!.GetVertices().ToArray())
            );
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

    // An opaque disc of this radius in the middle of a transparent square image of this size.
    private const int DiscImageSize = 200;
    private const float DiscRadius = 80;

    private static ImageSource WriteDiscImage(string path)
    {
        using var bitmap = new SKBitmap(
            new SKImageInfo(DiscImageSize, DiscImageSize, SKColorType.Rgba8888, SKAlphaType.Premul)
        );
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { IsAntialias = true, Color = SKColors.OrangeRed })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawCircle(DiscImageSize / 2f, DiscImageSize / 2f, DiscRadius, paint);
        }

        using (FileStream stream = File.Create(path))
            Assert.That(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100), Is.True);

        var source = new ImageSource();
        source.ReadFrom(new Uri(path));
        return source;
    }

    private static string CreateImagePath() =>
        Path.Combine(Path.GetTempPath(), $"beutl_extrusion3d_{Guid.NewGuid():N}.png");

    private static Extrusion3D CreateTracing(params Drawable[] children)
    {
        var extrusion = new Extrusion3D { OutlineSource = { Value = ExtrusionOutlineSource.Pixels } };
        foreach (Drawable child in children)
            extrusion.Children.Add(child);
        return extrusion;
    }

    // Traced from the pixels, an image is extruded where it is opaque, where it sits on the canvas.
    [Test]
    public void TracingThePixels_ExtrudesWhereAnImageIsOpaque()
    {
        string path = CreateImagePath();
        try
        {
            var image = new SourceImage { Source = { Value = WriteDiscImage(path) } };
            using Extrusion3D.Resource resource = LayOut(CreateTracing(image), s_canvas);

            ExtrusionOutline outline = resource.Outline!;
            using SKPath area = CreatePath(outline);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(outline.Rings, Has.Length.EqualTo(1));
                Assert.That(CoverageArea(area), Is.EqualTo(MathF.PI * DiscRadius * DiscRadius).Within(1).Percent);
                // The image is centered on the canvas.
                Assert.That(outline.Bounds.Center.X, Is.EqualTo(960).Within(0.2));
                Assert.That(outline.Bounds.Center.Y, Is.EqualTo(540).Within(0.2));
                Assert.That(outline.Bounds.Width, Is.EqualTo(DiscRadius * 2).Within(0.5));
                Assert.That(resource.GetPartMesh(0), Is.Not.Null);
                Assert.That(resource.GetPartMesh(1), Is.Not.Null);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Traced from the pixels, a filter effect shapes the solid: a shadow off the rect is extruded beside it.
    [Test]
    public void TracingThePixels_ExtrudesWhatAFilterEffectDraws()
    {
        RectShape shadowed = CreateRect(100, 50);
        shadowed.FilterEffect.Value = new DropShadow { Position = { Value = new Point(300, 300) } };

        using Extrusion3D.Resource resource = LayOut(CreateTracing(shadowed), s_canvas);

        ExtrusionOutline outline = resource.Outline!;
        using SKPath area = CreatePath(outline);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outline.Rings, Has.Length.EqualTo(2), "The rect and its shadow, apart.");
            Assert.That(CoverageArea(area), Is.EqualTo(2 * 400 * 250).Within(0.5).Percent);
        }
    }

    // Traced from the pixels, what is drawn past the canvas's edges is extruded too, as the outlines of shapes are: a rect
    // past the right edge, and one wholly off the canvas.
    [TestCase(900f)]
    [TestCase(3000f)]
    public void TracingThePixels_ExtrudesWhatLiesPastTheCanvas(float x)
    {
        using Extrusion3D.Resource resource = LayOut(CreateTracing(CreateRect(x, 0)), s_canvas);

        Rect bounds = resource.Outline!.Bounds;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounds.X, Is.EqualTo(960 - 200 + x).Within(0.2));
            Assert.That(bounds.Y, Is.EqualTo(540 - 125).Within(0.2));
            Assert.That(bounds.Width, Is.EqualTo(400).Within(0.2));
            Assert.That(bounds.Height, Is.EqualTo(250).Within(0.2));
        }
    }

    // A render longer than the GPU attaches is traced scaled down, whole, rather than refused.
    [Test]
    public void TracingThePixels_ScalesDownARenderPastItsLimit()
    {
        Object3DPartTests.RequireRenderer();
        RectShape wide = CreateRect(0, 0);
        wide.Width.Value = 20_000;
        wide.Height.Value = 400;

        Rect bounds = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Extrusion3D.Resource resource = LayOut(CreateTracing(wide), s_canvas);
            return resource.Outline!.Bounds;
        });

        // At 8192 pixels for 20,000 units, a pixel is about 2.4 units.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounds.X, Is.EqualTo(960 - 10_000).Within(2.5));
            Assert.That(bounds.Width, Is.EqualTo(20_000).Within(2.5));
            Assert.That(bounds.Height, Is.EqualTo(400).Within(2.5));
        }
    }

    // The render covers the bounds in whole pixels rounded outward, which must stay within the trace's limit wherever the
    // bounds start: a GPU that attaches 8192 pixels refuses 8193 (from review).
    [TestCase(-9040f, 20_000f)]
    [TestCase(-9040.3f, 20_000f)]
    [TestCase(0.7f, 8192.6f)]
    [TestCase(-123.45f, 30_000f)]
    public void TheTracedRender_StaysWithinTheLimit_WhereverItsBoundsStart(float x, float width)
    {
        var bounds = new Rect(x, 0.3f, width, 400);

        float scale = TracedArea.GetTraceScale(bounds);

        Assert.That(PixelRect.FromRect(bounds, scale).Width, Is.LessThanOrEqualTo(TracedArea.MaxTraceSize));
    }

    // A device that attaches less than the trace's limit, as Vulkan allows down to 4096, traces within its own (from
    // review): bounds that fit 8192 pixels at one per unit are scaled down to fit 4096.
    [TestCase(-123.45f, 6000f)]
    [TestCase(0.3f, 4095.8f)]
    public void TheTracedRender_StaysWithinASmallerDevicesLimit(float x, float width)
    {
        var bounds = new Rect(x, 0.3f, width, 400);

        float scale = TracedArea.GetTraceScale(bounds, maxSize: 4096);

        Assert.That(PixelRect.FromRect(bounds, scale).Width, Is.LessThanOrEqualTo(4096));
    }

    // A backdrop reads the whole target, which needs a domain: the drawables are then traced within the canvas, as before.
    [Test]
    public void TracingThePixels_WithABackdrop_TracesWithinTheCanvas()
    {
        using Extrusion3D.Resource resource = LayOut(CreateTracing(new SourceBackdrop(), CreateRect(900, 0)), s_canvas);

        Rect bounds = resource.Outline!.Bounds;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounds.X, Is.EqualTo(960 - 200 + 900).Within(0.2));
            Assert.That(bounds.Right, Is.EqualTo(1920).Within(0.2));
        }
    }

    // An effect animated over time draws something else at another time, and the solid follows it: the shadow lies under
    // the rect at first and off it a second later.
    [Test]
    public void TracingThePixels_FollowsAnEffectAnimatedOverTime()
    {
        var position = new KeyFrameAnimation<Point> { UseGlobalClock = { Value = true } };
        position.KeyFrames.Add(
            new KeyFrame<Point> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = new Point(0, 0) } }
        );
        position.KeyFrames.Add(
            new KeyFrame<Point>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = new Point(300, 300) },
            }
        );
        var shadow = new DropShadow();
        shadow.Position.SetKeyFrameAnimation(position);
        RectShape shadowed = CreateRect(100, 50);
        shadowed.FilterEffect.Value = shadow;
        Extrusion3D extrusion = CreateTracing(shadowed);

        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline atFirst = resource.Outline!;
        bool versionBumped = false;
        resource.Reconcile(
            extrusion,
            new CompositionContext(MediaTime.FromSeconds(1)) { Fonts = TestFonts.Manager },
            ref versionBumped
        );
        resource.UpdateLayout(s_canvas, density: 1);
        ExtrusionOutline later = resource.Outline!;

        using SKPath first = CreatePath(atFirst);
        using SKPath second = CreatePath(later);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(atFirst.Rings, Has.Length.EqualTo(1));
            Assert.That(CoverageArea(first), Is.EqualTo(400 * 250).Within(0.5).Percent);
            Assert.That(later.Rings, Has.Length.EqualTo(2));
            Assert.That(CoverageArea(second), Is.EqualTo(2 * 400 * 250).Within(0.5).Percent);
        }
    }

    // The drawables are traced at one pixel per canvas unit whatever the scene's density, so a reduced preview builds
    // the solid an export does.
    [Test]
    public void TracingThePixels_BuildsTheSameSolidAtAnyDensity()
    {
        string path = CreateImagePath();
        try
        {
            Extrusion3D extrusion = CreateTracing(new SourceImage { Source = { Value = WriteDiscImage(path) } });
            using var atHalf = (Extrusion3D.Resource)extrusion.ToResource(CreateContext());
            atHalf.UpdateLayout(s_canvas, HalfDensity);
            using var atTwice = (Extrusion3D.Resource)extrusion.ToResource(CreateContext());
            atTwice.UpdateLayout(s_canvas, 2);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(MeshState.Of(atHalf, 0).Vertices, Is.Not.Empty);
                Assert.That(MeshState.Of(atHalf, 0).Vertices, Is.EqualTo(MeshState.Of(atTwice, 0).Vertices));
                Assert.That(MeshState.Of(atHalf, 1).Vertices, Is.EqualTo(MeshState.Of(atTwice, 1).Vertices));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // The bevel and the paint change the meshes but not what the drawables draw, so the drawables are not rendered and
    // read back again for them.
    [Test]
    public void ChangingOnlyTheBevel_DoesNotTraceThePixelsAgain()
    {
        var probe = new DrawCountingRect();
        Extrusion3D extrusion = CreateTracing(probe);
        extrusion.BevelSize.Value = 4;
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        int traced = probe.Draws;
        int facesVersion = MeshState.Of(resource, 0).Version;

        extrusion.BevelDepth.Value = 8;
        extrusion.BevelProfile.Value = ExtrusionBevelProfile.Round;
        extrusion.ShowPaintOnFaces.Value = true;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traced, Is.GreaterThan(0));
            Assert.That(resource.BevelOutlines, Is.Not.Null);
            Assert.That(probe.Draws, Is.EqualTo(traced));
            Assert.That(MeshState.Of(resource, 0).Version, Is.Not.EqualTo(facesVersion), "The faces are built again.");
        }
    }

    [Test]
    public void SwitchingTheOutlineSource_BuildsTheOutlineAgain()
    {
        string path = CreateImagePath();
        try
        {
            var extrusion = new Extrusion3D();
            extrusion.Children.Add(new SourceImage { Source = { Value = WriteDiscImage(path) } });
            using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
            Assert.That(resource.GetMesh(), Is.Null, "An image has no outline of shapes.");

            extrusion.OutlineSource.Value = ExtrusionOutlineSource.Pixels;
            Reconcile(extrusion, resource);
            resource.UpdateLayout(s_canvas, density: 1);
            Assert.That(resource.GetMesh(), Is.Not.Null);

            extrusion.OutlineSource.Value = ExtrusionOutlineSource.Shapes;
            Reconcile(extrusion, resource);
            resource.UpdateLayout(s_canvas, density: 1);
            Assert.That(resource.GetMesh(), Is.Null);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A scene lays the extrusion out as it records on the render thread, where the drawables are rendered on the GPU and
    // read back to be traced, inside the scene's own render.
    [Test]
    public void TracingThePixels_WorksInsideASceneRender()
    {
        Object3DPartTests.RequireRenderer();
        string path = CreateImagePath();
        try
        {
            byte[] frame = VulkanTestEnvironment.InvokeOnRenderThread(() =>
            {
                Extrusion3D extrusion = CreateTracing(new SourceImage { Source = { Value = WriteDiscImage(path) } });
                using var scene = (Scene3D.Resource)CreateScene(s_canvas, extrusion).ToResource(CreateContext());
                return RenderScene(scene);
            });

            int width = (int)s_canvas.Width;
            byte Alpha(int x, int y) => frame[(((y * width) + x) * 4) + 3];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Alpha(960, 540), Is.EqualTo(255), "The disc's front face is in the middle.");
                Assert.That(Alpha(960 + (int)DiscRadius + 20, 540), Is.Zero, "Nothing lies beside the disc.");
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
            AssertVector(
                resource.ContentOffset,
                new Vector3(200 - 320, 125 - 180, 20),
                "the offset on the smaller canvas"
            );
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
        extrusion.Children.Add(
            new EllipseShape
            {
                Width = { Value = 400 },
                Height = { Value = 250 },
                Fill = { Value = Brushes.Red },
                Transform = { Value = new TranslateTransform(100, 50) },
            }
        );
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
                Uri = new Uri(Path.Combine(basePath, "element.layer")),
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
                var extrusion = (Extrusion3D.Resource)
                    frame.Objects.OfType<Scene3D.Resource>().Single().Objects.Single();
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
        using var request = new RenderRequest(
            new RenderRequestOptions(
                RenderIntent.Preview,
                RenderRequestPurpose.Frame,
                targetDomain: new Rect(0, 0, 640, 360),
                cachePolicy: RenderCacheOptions.Disabled
            )
        );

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

        using PaintedPaths painted = PaintedArea.CollectPaths(root);
        using SKPath area = CreatePath(ExtrusionOutline.Create(painted.Paths)!);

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

        using PaintedPaths painted = PaintedArea.CollectPaths(root);
        ExtrusionOutline outline = ExtrusionOutline.Create(painted.Paths)!;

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
        using Drawable.Resource matte = new EllipseShape
        {
            Width = { Value = 1600 },
            Height = { Value = 900 },
        }.ToResource(context);
        var matteContent = new TrackMatteContent();
        matteContent.Update([matte]);
        using var root = new ContainerRenderNode();
        var domain = new Rect(s_canvas);
        using (var graphics = new GraphicsContext2D(root, s_canvas))
        {
            using (
                graphics.PushNode(
                    domain,
                    static d => new TrackMatteRenderNode(MatteMode.Alpha, d),
                    static (node, d) => node.Update(MatteMode.Alpha, d)
                )
            )
            {
                graphics.DrawDrawable(content);
                graphics.DrawNode(
                    matteContent,
                    static matte => new TrackMatteSourceRenderNode(matte, s_canvas, 1),
                    static (node, matte) => node.Update(matte, s_canvas, 1)
                );
            }
        }

        using PaintedPaths painted = PaintedArea.CollectPaths(root);
        using SKPath area = CreatePath(ExtrusionOutline.Create(painted.Paths)!);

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
            using Bitmap converted = bitmap.Convert(
                BitmapColorType.Bgra8888,
                BitmapAlphaType.Premul,
                BitmapColorSpace.LinearSrgb
            );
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

    // A frame 1080 high shows the z = 0 plane at one unit per pixel under the default camera, so the front face of an
    // unmoved solid and a 2D render of the canvas share their pixels.
    private static readonly Size s_paintCanvas = new(640, 1080);

    // A gradient under a stroke of another color, and bold text over both. The stroke's inner edge and the glyphs'
    // edges are hard edges inside the outline, and none of them lies on a whole canvas unit.
    private static Drawable[] CreatePaintedDrawables()
    {
        var gradient = new LinearGradientBrush();
        gradient.GradientStops.Add(new GradientStop(Colors.Red, 0));
        gradient.GradientStops.Add(new GradientStop(Colors.Yellow, 1));
        var rect = new RectShape
        {
            Width = { Value = 420 },
            Height = { Value = 300 },
            Fill = { Value = gradient },
            Pen =
            {
                Value = new Pen { Brush = { Value = new SolidColorBrush(Colors.Blue) }, Thickness = { Value = 24 } },
            },
            Transform = { Value = new TranslateTransform(20.4f, -150.3f) },
        };
        TextBlock text = CreateText("Beu", 20.4f, -150.3f);
        text.Size.Value = 110;
        text.FontWeight.Value = FontWeight.Bold;
        text.Fill.Value = new SolidColorBrush(Colors.Green);
        return [rect, text];
    }

    // With the paint shown through a white unlit material, every pixel of the front face shows what 2D draws there,
    // at full density and at the half density of a reduced preview, where a texture that started on an odd canvas
    // unit would sit half a pixel off.
    [TestCase(1f, 100_000)]
    [TestCase(HalfDensity, 25_000)]
    public void ThePaint_ShowsOnTheFrontFaceWhatTwoDimensionsDrawThere(float density, int enough)
    {
        Object3DPartTests.RequireRenderer();

        (byte[] frame, byte[] twoDimensional) = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CreateContext();
            Extrusion3D extrusion = CreatePaintedExtrusion(new UnlitMaterial(), CreatePaintedDrawables());
            using var scene = (Scene3D.Resource)CreateScene(s_paintCanvas, extrusion).ToResource(context);
            return (
                RenderScene(scene, density),
                RenderDrawables(CreatePaintedDrawables(), s_paintCanvas, context, density)
            );
        });

        FrameDifference difference = CompareInside(frame, twoDimensional, s_paintCanvas, density);
        TestContext.Out.WriteLine(difference);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                difference.Compared,
                Is.GreaterThan(enough),
                "The drawables must cover enough of the frame to compare."
            );
            Assert.That(difference.Largest, Is.LessThanOrEqualTo(2), difference.ToString());
        }
    }

    [Test]
    public void ThePaint_IsOffByDefault_AndTheFacesAreThenMappedForAMaterialsTexture()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(100.4f, 50.3f));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);

        Vertex3D[] faces = MeshState.Of(resource, 0).Vertices;
        int count = faces.Length / 2;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(extrusion.ShowPaintOnFaces.Value, Is.False);
            Assert.That(extrusion.ShowPaintOnSides.Value, Is.False);
            Assert.That(resource.GetPartColorMap(0), Is.Null);
            Assert.That(resource.GetPartColorMap(1), Is.Null);
            Assert.That(faces, Is.EqualTo(ExtrusionMeshBuilder.BuildFaces(OutlineOf(resource, s_canvas)).Vertices));
            // U runs the other way on the back face, so a material's texture reads unmirrored from behind.
            for (int i = 0; i < count; i++)
            {
                Assert.That(
                    faces[count + i].TexCoord.X,
                    Is.EqualTo(1 - faces[i].TexCoord.X).Within(1e-5f),
                    $"vertex {i}: U"
                );
                Assert.That(faces[count + i].TexCoord.Y, Is.EqualTo(faces[i].TexCoord.Y), $"vertex {i}: V");
            }
        }
    }

    // The faces are mapped for the paint or for a material's texture, so the option builds them again, and nothing
    // else about when they are built changes.
    [Test]
    public void TurningThePaintOnOrOff_BuildsTheFacesForThatState_AndTheSameStateKeepsThem()
    {
        var brush = new SolidColorBrush(Colors.Red);
        RectShape rect = CreateRect(100.4f, 50.3f);
        rect.Fill.Value = brush;
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = OutlineOf(resource, s_canvas);
        Vertex3D[] forAMaterial = ExtrusionMeshBuilder.BuildFaces(outline).Vertices;
        // The rect covers (860.4, 465.3) to (1260.4, 715.3), which grows to multiples of four units.
        Vertex3D[] forThePaint = ExtrusionMeshBuilder.BuildFaces(outline, new Rect(860, 464, 404, 252)).Vertices;
        MeshState off = MeshState.Of(resource, 0);
        Vertex3D[] walls = MeshState.Of(resource, 1).Vertices;
        Assert.That(forThePaint, Is.Not.EqualTo(forAMaterial), "The two states must map the faces differently.");

        extrusion.ShowPaintOnFaces.Value = true;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        MeshState on = MeshState.Of(resource, 0);
        using (Assert.EnterMultipleScope())
        {
            off.AssertRebuilt(resource, 0);
            Assert.That(on.Vertices, Is.EqualTo(forThePaint));
            Assert.That(on.Indices, Is.EqualTo(off.Indices));
            Assert.That(
                MeshState.Of(resource, 1).Vertices,
                Is.EqualTo(walls),
                "The walls do not depend on the option."
            );
            Assert.That(resource.GetPartColorMap(0), Is.Not.Null);
            Assert.That(resource.GetPartColorMap(1), Is.Null);
        }

        // A new color moves what the layout reads but not the paths, so the layout runs and keeps the meshes.
        MeshState wallsOn = MeshState.Of(resource, 1);
        brush.Color.Value = Colors.Blue;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            on.AssertUnchanged(resource, 0);
            wallsOn.AssertUnchanged(resource, 1);
            Assert.That(resource.GetPartColorMap(0), Is.Not.Null);
        }

        extrusion.ShowPaintOnFaces.Value = false;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        MeshState offAgain = MeshState.Of(resource, 0);
        using (Assert.EnterMultipleScope())
        {
            on.AssertRebuilt(resource, 0);
            Assert.That(offAgain.Vertices, Is.EqualTo(forAMaterial));
            Assert.That(MeshState.Of(resource, 1).Vertices, Is.EqualTo(walls));
            Assert.That(resource.GetPartColorMap(0), Is.Null);
        }

        MeshState wallsOff = MeshState.Of(resource, 1);
        brush.Color.Value = Colors.Green;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            offAgain.AssertUnchanged(resource, 0);
            wallsOff.AssertUnchanged(resource, 1);
        }
    }

    // The sides have an option of their own: it maps the walls for the paint, leaves what the faces show alone, and
    // moves with what is painted as the faces' option does.
    [TestCase(false)]
    [TestCase(true)]
    public void TurningThePaintOnOrOffOnTheSides_BuildsTheWallsForThatState_AndLeavesTheFacesAsTheyAre(bool onFaces)
    {
        var brush = new SolidColorBrush(Colors.Red);
        RectShape rect = CreateRect(100.4f, 50.3f);
        rect.Fill.Value = brush;
        var extrusion = new Extrusion3D { ShowPaintOnFaces = { Value = onFaces } };
        extrusion.Children.Add(rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = OutlineOf(resource, s_canvas);
        // As for the faces, the paint covers the rect grown to multiples of four units.
        Vertex3D[] forThePaint = ExtrusionMeshBuilder.BuildWalls(outline, 0, new Rect(860, 464, 404, 252)).Vertices;
        Vertex3D[] faces = MeshState.Of(resource, 0).Vertices;
        MeshState off = MeshState.Of(resource, 1);

        extrusion.ShowPaintOnSides.Value = true;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        MeshState on = MeshState.Of(resource, 1);
        using (Assert.EnterMultipleScope())
        {
            off.AssertRebuilt(resource, 1);
            Assert.That(on.Vertices, Is.EqualTo(forThePaint));
            Assert.That(on.Vertices, Is.Not.EqualTo(off.Vertices));
            Assert.That(on.Indices, Is.EqualTo(off.Indices));
            Assert.That(
                MeshState.Of(resource, 0).Vertices,
                Is.EqualTo(faces),
                "The faces do not depend on the option."
            );
            Assert.That(resource.GetPartColorMap(0) != null, Is.EqualTo(onFaces));
            Assert.That(resource.GetPartColorMap(1), Is.Not.Null);
        }

        brush.Color.Value = Colors.Blue;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            on.AssertUnchanged(resource, 1);
            Assert.That(resource.GetPartColorMap(1), Is.Not.Null);
        }

        extrusion.ShowPaintOnSides.Value = false;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            on.AssertRebuilt(resource, 1);
            Assert.That(MeshState.Of(resource, 1).Vertices, Is.EqualTo(off.Vertices));
            Assert.That(resource.GetPartColorMap(0) != null, Is.EqualTo(onFaces));
            Assert.That(resource.GetPartColorMap(1), Is.Null);
        }
    }

    // The texture covers the outline's bounds grown to multiples of four canvas units, also where the outline reaches
    // outside the canvas. It follows the outline alone: the density changes neither it nor the faces mapped to it.
    [Test]
    public void ThePaintsTexture_CoversTheOutlinesBoundsOnAGridOfFourUnits_AtAnyDensity()
    {
        RectShape rect = CreateRect(-30.6f, 20.7f);
        rect.AlignmentX.Value = AlignmentX.Left;
        rect.AlignmentY.Value = AlignmentY.Top;
        var extrusion = new Extrusion3D { ShowPaintOnFaces = { Value = true } };
        extrusion.Children.Add(rect);
        // The rect covers (-30.6, 20.7) to (369.4, 270.7) on a canvas of any size.
        var expected = new Rect(-32, 20, 404, 252);

        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        using var atHalfDensity = (Extrusion3D.Resource)extrusion.ToResource(CreateContext());
        atHalfDensity.UpdateLayout(s_canvas, density: 0.5f);

        var paint = (DrawableContentTexture)resource.GetPartColorMap(0)!;
        var paintAtHalfDensity = (DrawableContentTexture)atHalfDensity.GetPartColorMap(0)!;
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paint.TextureDomain, Is.EqualTo(expected));
            Assert.That(paint.CanvasSize, Is.EqualTo(s_canvas));
            Assert.That(paintAtHalfDensity.TextureDomain, Is.EqualTo(expected));
            Assert.That(MeshState.Of(atHalfDensity, 0).Vertices, Is.EqualTo(faces.Vertices));
        }

        resource.UpdateLayout(s_canvas, density: 0.5f);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paint.TextureDomain, Is.EqualTo(expected));
            faces.AssertUnchanged(resource, 0);
        }

        // The paths stay on a smaller canvas, so the meshes do too, and the paint is drawn on the new canvas.
        var smaller = new Size(640, 360);
        resource.UpdateLayout(smaller, density: 1);

        using (Assert.EnterMultipleScope())
        {
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
            Assert.That(resource.GetPartColorMap(0), Is.SameAs(paint));
            Assert.That(paint.TextureDomain, Is.EqualTo(expected));
            Assert.That(paint.CanvasSize, Is.EqualTo(smaller));
        }
    }

    [Test]
    public void WithoutAnOutline_ThereIsNoPaintToShow()
    {
        var extrusion = new Extrusion3D { ShowPaintOnFaces = { Value = true }, ShowPaintOnSides = { Value = true } };
        extrusion.Children.Add(CreateRect(0, 0));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        Assert.That(resource.GetPartColorMap(0), Is.Not.Null);
        Assert.That(resource.GetPartColorMap(1), Is.Not.Null);

        extrusion.Children.Clear();
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        Assert.That(resource.GetPartColorMap(0), Is.Null);
        Assert.That(resource.GetPartColorMap(1), Is.Null);
    }

    [TestCase(nameof(Extrusion3D.ShowPaintOnFaces))]
    [TestCase(nameof(Extrusion3D.ShowPaintOnSides))]
    public void ThePaintOptions_AreSavedAndLoaded_AndAreOffInAFileWithoutThem(string name)
    {
        IExpressionProperty<bool> Option(Extrusion3D owner) =>
            name == nameof(Extrusion3D.ShowPaintOnFaces) ? owner.ShowPaintOnFaces : owner.ShowPaintOnSides;

        var extrusion = new Extrusion3D();
        Option(extrusion).Value = true;

        JsonObject saved = CoreSerializer.SerializeToJsonObject(extrusion);
        var loaded = (Extrusion3D)CoreSerializer.DeserializeFromJsonObject(saved, typeof(Extrusion3D));
        JsonObject older = CoreSerializer.SerializeToJsonObject(extrusion);
        bool removed = older.Remove(name);
        var fromOlder = (Extrusion3D)CoreSerializer.DeserializeFromJsonObject(older, typeof(Extrusion3D));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved[name]?.GetValue<bool>(), Is.True);
            Assert.That(Option(loaded).Value, Is.True);
            Assert.That(
                loaded.ShowPaintOnFaces.Value && loaded.ShowPaintOnSides.Value,
                Is.False,
                "Only one of the two is on."
            );
            Assert.That(removed, Is.True);
            Assert.That(Option(fromOlder).Value, Is.False);
        }
    }

    // A red part 200 x 300 on the left and a blue part 200 x 150 on the right, around the canvas's center. Turned half
    // a turn about Y, the solid shows its back face where the front face was, and the taller part on the right. The
    // paint stays with the shape: the taller part is still the red one.
    [TestCase(false)]
    [TestCase(true)]
    public void ThePaint_SitsWhereTheDrawablesPaint_AndTurnsWithTheShape(bool turned)
    {
        Object3DPartTests.RequireRenderer();
        Extrusion3D extrusion = CreatePaintedExtrusion(
            new UnlitMaterial(),
            CreateRect(-100, 0, 200, 300, Colors.Red),
            CreateRect(100, 0, 200, 150, Colors.Blue)
        );
        if (turned)
            extrusion.Rotation.Value = new Vector3(0, 180, 0);

        byte[] frame = RenderAtHalfDensity(extrusion);

        // The canvas's center is (320, 540).
        float taller = turned ? 420 : 220;
        float shorter = turned ? 220 : 420;
        using (Assert.EnterMultipleScope())
        {
            AssertPixel(frame, taller, 540, (255, 0, 0, 255), "the taller part");
            AssertPixel(frame, taller, 420, (255, 0, 0, 255), "the taller part above the shorter one's top");
            AssertPixel(frame, shorter, 540, (0, 0, 255, 255), "the shorter part");
            AssertPixel(frame, shorter, 420, (0, 0, 0, 0), "above the shorter part");
        }
    }

    // The solid stands left of the view's center and is 200 deep, so its right wall shows beside the front face.
    [TestCase(false)]
    [TestCase(true)]
    public void TheWalls_ShowTheirMaterialsColor_AndNoPaint(bool sideMaterial)
    {
        Object3DPartTests.RequireRenderer();
        // The rect covers x 50 to 170 of a canvas whose center is (320, 540).
        Extrusion3D extrusion = CreatePaintedExtrusion(new UnlitMaterial(), CreateRect(-210, 0, 120, 250, Colors.Red));
        extrusion.Depth.Value = 200;
        if (sideMaterial)
            extrusion.SideMaterial.Value = new UnlitMaterial { Color = { Value = Colors.Blue } };

        byte[] frame = RenderAtHalfDensity(extrusion);

        // Halfway along the right wall, which runs from the front face's edge at x = 170 back to z = 200.
        Vector2 wall = ProjectToCanvas(new Vector3(170 - 320, 0, 100), s_paintCanvas);
        Assert.That(wall.X, Is.GreaterThan(180), "The wall must show beside the front face.");
        using (Assert.EnterMultipleScope())
        {
            AssertPixel(frame, 110, 540, (255, 0, 0, 255), "the front face");
            AssertPixel(frame, wall.X, 540, sideMaterial ? (0, 0, 255, 255) : (255, 255, 255, 255), "the right wall");
        }
    }

    // The same solid with the paint on its sides: the wall shows the color at the edge beside it, which is the fill's
    // gradient all the way back or the stroke around it, times the color of its material. The faces' option is off, so
    // the front face keeps the plain material.
    [TestCase(0f, false)]
    [TestCase(0f, true)]
    [TestCase(1f, false)]
    [TestCase(8f, false)]
    public void TheSides_ShowTheColorAtTheEdge_AlongTheirDepth(float stroke, bool sideMaterial)
    {
        Object3DPartTests.RequireRenderer();
        // Red down to y = 540, the middle of the canvas, and green below it.
        var halves = new LinearGradientBrush
        {
            StartPoint = { Value = RelativePoint.TopLeft },
            EndPoint = { Value = new RelativePoint(0, 1, RelativeUnit.Relative) },
        };
        halves.GradientStops.AddRange([
            new(Colors.Red, 0),
            new(Colors.Red, 0.5f),
            new(Colors.Lime, 0.5f),
            new(Colors.Lime, 1),
        ]);
        RectShape rect = CreateRect(-210, 0, 120, 250, Colors.White);
        rect.Fill.Value = halves;
        if (stroke > 0)
        {
            rect.Pen.Value = new Pen
            {
                Brush = { Value = new SolidColorBrush(Colors.Blue) },
                Thickness = { Value = stroke },
                StrokeAlignment = { Value = StrokeAlignment.Outside },
            };
        }

        Extrusion3D extrusion = CreatePaintedExtrusion(new UnlitMaterial(), rect);
        extrusion.ShowPaintOnFaces.Value = false;
        extrusion.ShowPaintOnSides.Value = true;
        extrusion.Depth.Value = 200;
        if (sideMaterial)
            extrusion.SideMaterial.Value = new UnlitMaterial { Color = { Value = Colors.Yellow } };

        byte[] frame = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var scene = (Scene3D.Resource)CreateScene(s_paintCanvas, extrusion).ToResource(CreateContext());
            return RenderScene(scene);
        });

        (int R, int G, int B, int A) upper = stroke > 0 ? (0, 0, 255, 255) : (255, 0, 0, 255);
        (int R, int G, int B, int A) lower = stroke > 0 ? (0, 0, 255, 255) : (0, 255, 0, 255);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PixelAt(frame, new Vector2(110, 500)), Is.EqualTo((255, 255, 255, 255)), "the front face");
            // The right wall runs from the front face's edge at x = 170, or the stroke's, back to z = 200.
            foreach (float z in new[] { 40f, 100f, 160f })
            {
                foreach (float y in new[] { -100f, -20f, 20f, 100f })
                {
                    Vector2 wall = ProjectToCanvas(new Vector3(170 + stroke - 320, y, z), s_paintCanvas);
                    Assert.That(
                        PixelAt(frame, wall),
                        Is.EqualTo(y < 0 ? upper : lower),
                        $"the right wall at y = {y}, z = {z}"
                    );
                }
            }
        }
    }

    // The glyphs' curves, tips and holes: wherever a wall of the text shows, it is the thin stroke's green. It must miss
    // neither outward, where nothing is painted and the white of the material would show, nor inward, at the magenta
    // fill. That holds for the pixels along the walls' edges too, whose centers can lie beside the wall. The faces are
    // black, so red is wrong anywhere in the frame.
    [TestCase("Unlit")]
    [TestCase("PBR")]
    [TestCase("Basic")]
    [TestCase("Transparent")]
    public void TheSidesOfText_ShowItsThinStroke(string kind)
    {
        Object3DPartTests.RequireRenderer();
        TextBlock text = CreateText("永Beuk&\nAW@龍", 0, 0);
        text.Size.Value = 120;
        text.FontWeight.Value = FontWeight.Bold;
        text.Fill.Value = new SolidColorBrush(Colors.Magenta);
        text.Pen.Value = new Pen { Brush = { Value = new SolidColorBrush(Colors.Lime) }, Thickness = { Value = 2 } };
        Extrusion3D extrusion = CreatePaintedExtrusion(new UnlitMaterial { Color = { Value = Colors.Black } }, text);
        extrusion.ShowPaintOnFaces.Value = false;
        extrusion.ShowPaintOnSides.Value = true;
        extrusion.SideMaterial.Value = kind switch
        {
            "PBR" => new PBRMaterial(),
            "Basic" => new BasicMaterial(),
            "Transparent" => new TransparentMaterial { Color = { Value = Colors.White }, Opacity = { Value = 1 } },
            _ => new UnlitMaterial(),
        };
        extrusion.Depth.Value = 60;
        extrusion.Rotation.Value = new Vector3(60, 10, 0);

        byte[] frame = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var scene = (Scene3D.Resource)CreateScene(s_paintCanvas, extrusion).ToResource(CreateContext());
            return RenderScene(scene);
        });

        int green = 0;
        int red = 0;
        for (int i = 0; i < frame.Length; i += 4)
        {
            green += frame[i + 1] > 192 && frame[i + 2] < 64 ? 1 : 0;
            red += frame[i + 2] >= 64 ? 1 : 0;
        }

        TestContext.Out.WriteLine($"green {green}, red {red}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(green, Is.GreaterThan(10_000), "The walls must cover enough of the frame.");
            Assert.That(red, Is.Zero, "The walls show the stroke alone.");
        }
    }

    // The same text with the paint on its faces alone, all of it green: seen from the side, where a pixel
    // spans several units of the face, no pixel along its edges shows the white of its material.
    [Test]
    public void TheEdgesOfTheFaces_ShowThePaint()
    {
        Object3DPartTests.RequireRenderer();
        TextBlock text = CreateText("永Beuk&\nAW@龍", 0, 0);
        text.Size.Value = 120;
        text.FontWeight.Value = FontWeight.Bold;
        text.Fill.Value = new SolidColorBrush(Colors.Lime);
        Extrusion3D extrusion = CreatePaintedExtrusion(new UnlitMaterial(), text);
        extrusion.SideMaterial.Value = new UnlitMaterial { Color = { Value = Colors.Black } };
        extrusion.Depth.Value = 60;
        extrusion.Rotation.Value = new Vector3(10, 70, 0);

        byte[] frame = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var scene = (Scene3D.Resource)CreateScene(s_paintCanvas, extrusion).ToResource(CreateContext());
            return RenderScene(scene);
        });

        int green = 0;
        int red = 0;
        for (int i = 0; i < frame.Length; i += 4)
        {
            green += frame[i + 1] > 192 && frame[i + 2] < 64 ? 1 : 0;
            red += frame[i + 2] >= 32 ? 1 : 0;
        }

        TestContext.Out.WriteLine($"green {green}, red {red}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(green, Is.GreaterThan(5_000), "The faces must cover enough of the frame.");
            Assert.That(red, Is.Zero, "The faces show the paint alone.");
        }
    }

    // White ambient light alone shows a lit material's albedo as it is: the paint's yellow, or the red that a
    // magenta material color leaves of it.
    [TestCase("PBR", false)]
    [TestCase("PBR", true)]
    [TestCase("Basic", false)]
    [TestCase("Basic", true)]
    public void ALitMaterial_ShowsThePaint_MultipliedByItsColor(string kind, bool magenta)
    {
        Object3DPartTests.RequireRenderer();
        Color color = magenta ? Colors.Magenta : Colors.White;
        Material3D material =
            kind == "PBR"
                ? new PBRMaterial { Albedo = { Value = color } }
                : new BasicMaterial { DiffuseColor = { Value = color } };

        byte[] frame = RenderAtHalfDensity(CreatePaintedExtrusion(material, CreateRect(0, 0, 400, 250, Colors.Yellow)));

        AssertPixel(frame, 320, 540, magenta ? (255, 0, 0, 255) : (255, 255, 0, 255), "the front face");
    }

    // The solid stays opaque: paint at half opacity shows at full strength, where a 2D render shows it at half.
    [Test]
    public void ThePaintsOpacity_IsNotCarriedToTheFace()
    {
        Object3DPartTests.RequireRenderer();
        Drawable[] CreateDrawables() => [CreateRect(0, 0, 400, 250, new Color(128, 255, 0, 0))];

        byte[] frame = RenderAtHalfDensity(CreatePaintedExtrusion(new UnlitMaterial(), CreateDrawables()));
        byte[] twoDimensional = VulkanTestEnvironment.InvokeOnRenderThread(() =>
            RenderDrawables(CreateDrawables(), s_paintCanvas, CreateContext(), HalfDensity)
        );

        using (Assert.EnterMultipleScope())
        {
            AssertPixel(twoDimensional, 320, 540, (128, 0, 0, 128), "the 2D render");
            AssertPixel(frame, 320, 540, (255, 0, 0, 255), "the front face");
        }
    }

    // An animated fill color changes the paint on every frame and the outline on none.
    [Test]
    public void ANewFillColor_ShowsOnTheFace_AndKeepsTheMeshes()
    {
        Object3DPartTests.RequireRenderer();
        var brush = new SolidColorBrush(Colors.Red);
        RectShape rect = CreateRect(0, 0);
        rect.Fill.Value = brush;
        Extrusion3D extrusion = CreatePaintedExtrusion(new UnlitMaterial(), rect);
        Scene3D scene = CreateScene(s_paintCanvas, extrusion);

        (byte[] before, byte[] after) = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CreateContext();
            using var resource = (Scene3D.Resource)scene.ToResource(context);
            byte[] red = RenderScene(resource, HalfDensity);
            Object3D.Resource solid = resource.Objects.Single();
            MeshState faces = MeshState.Of(solid, 0);
            MeshState walls = MeshState.Of(solid, 1);

            brush.Color.Value = Colors.Blue;
            bool versionBumped = false;
            resource.Reconcile(scene, context, ref versionBumped);
            byte[] blue = RenderScene(resource, HalfDensity);

            Assert.That(
                resource.Objects.Single(),
                Is.SameAs(solid),
                "The frames must share the resource for the meshes to carry over."
            );
            faces.AssertUnchanged(solid, 0);
            walls.AssertUnchanged(solid, 1);
            return (red, blue);
        });

        using (Assert.EnterMultipleScope())
        {
            AssertPixel(before, 320, 540, (255, 0, 0, 255), "the front face before");
            AssertPixel(after, 320, 540, (0, 0, 255, 255), "the front face after");
        }
    }

    private static Extrusion3D CreateBevelled(float size, float bevelDepth, params Drawable[] children)
    {
        var extrusion = new Extrusion3D { BevelSize = { Value = size }, BevelDepth = { Value = bevelDepth } };
        foreach (Drawable child in children)
            extrusion.Children.Add(child);
        return extrusion;
    }

    private static void AssertMeshes(
        Extrusion3D.Resource resource,
        ExtrusionMeshPart faces,
        ExtrusionMeshPart walls,
        string what
    )
    {
        Assert.That(MeshState.Of(resource, 0).Vertices, Is.EqualTo(faces.Vertices), $"{what}: the faces' vertices");
        Assert.That(MeshState.Of(resource, 0).Indices, Is.EqualTo(faces.Indices), $"{what}: the faces' indices");
        Assert.That(MeshState.Of(resource, 1).Vertices, Is.EqualTo(walls.Vertices), $"{what}: the walls' vertices");
        Assert.That(MeshState.Of(resource, 1).Indices, Is.EqualTo(walls.Indices), $"{what}: the walls' indices");
    }

    // A size of zero is no bevel, so a project saved before bevels existed builds the solid it built then.
    [Test]
    public void TheBevel_IsOffByDefault_AndTheSolidIsThenBuiltWithoutOne()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateText("Beutl"));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = OutlineOf(resource, s_canvas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(extrusion.BevelSize.Value, Is.Zero);
            Assert.That(extrusion.BevelDepth.Value, Is.EqualTo(4));
            Assert.That(extrusion.BevelProfile.Value, Is.EqualTo(ExtrusionBevelProfile.Chamfer));
            Assert.That(resource.BevelOutlines, Is.Null);
            AssertMeshes(
                resource,
                ExtrusionMeshBuilder.BuildFaces(outline),
                ExtrusionMeshBuilder.BuildWalls(outline),
                "By default"
            );
        }
    }

    // The meshes hold the bevel's depth as a share of the solid's, so either depth rewrites them. The outlines do
    // not depend on a depth and are the slow part, so they stay.
    [TestCase(false)]
    [TestCase(true)]
    public void WithABevel_TheDepthAndTheBevelsDepth_RewriteTheMeshes_FromTheOutlinesTheResourceKeeps(bool showsPaint)
    {
        Extrusion3D extrusion = CreateBevelled(6, 4, CreateText("Beutl"));
        extrusion.ShowPaintOnFaces.Value = showsPaint;
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = resource.Outline!;
        ExtrusionBevel bevel = resource.BevelOutlines!;
        Rect? paintBounds = showsPaint ? ((DrawableContentTexture)resource.GetPartColorMap(0)!).TextureDomain : null;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bevel.Size, Is.EqualTo(6));
            Assert.That(bevel.Inner, Is.Not.Null, "The text must keep a flat face for its bevel to slope.");
            AssertMeshes(
                resource,
                ExtrusionMeshBuilder.BuildFaces(outline, bevel, 4f / 40, paintBounds),
                ExtrusionMeshBuilder.BuildWalls(outline, 4f / 40),
                "A bevel 4 deep on a solid 40 deep"
            );
        }

        foreach ((float depth, float bevelDepth) in new[] { (100f, 4f), (100f, 10f) })
        {
            MeshState faces = MeshState.Of(resource, 0);
            MeshState walls = MeshState.Of(resource, 1);
            extrusion.Depth.Value = depth;
            extrusion.BevelDepth.Value = bevelDepth;
            Reconcile(extrusion, resource);
            resource.UpdateLayout(s_canvas, density: 1);

            string what = $"A bevel {bevelDepth} deep on a solid {depth} deep";
            using (Assert.EnterMultipleScope())
            {
                faces.AssertRebuilt(resource, 0);
                walls.AssertRebuilt(resource, 1);
                Assert.That(resource.Outline, Is.SameAs(outline), $"{what}: the outline");
                Assert.That(resource.BevelOutlines, Is.SameAs(bevel), $"{what}: the bevel's outlines");
                AssertMeshes(
                    resource,
                    ExtrusionMeshBuilder.BuildFaces(outline, bevel, bevelDepth / depth, paintBounds),
                    ExtrusionMeshBuilder.BuildWalls(outline, bevelDepth / depth),
                    what
                );
            }
        }
    }

    // Where the strokes are narrower than twice the size the bevels meet in ridges, and the points of those ridges
    // belong to the outlines too: a depth moves them and builds none of them again.
    [Test]
    public void WithABevelWiderThanTheStrokes_TheDepthAndTheBevelsDepth_StillRewriteOnlyTheMeshes()
    {
        Extrusion3D extrusion = CreateBevelled(12, 4, CreateText("Beutl"));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = resource.Outline!;
        ExtrusionBevel bevel = resource.BevelOutlines!;
        ExtrusionOutline band = bevel.Band;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                bevel.BandHeights,
                Is.Not.Null,
                "The strokes must be narrower than twice the size for their bevels to meet."
            );
            Assert.That(
                band.Points,
                Has.Length.GreaterThan(bevel.BandCorners.RingPoints),
                "The band has points where they meet."
            );
            AssertMeshes(
                resource,
                ExtrusionMeshBuilder.BuildFaces(outline, bevel, 4f / 40),
                ExtrusionMeshBuilder.BuildWalls(outline, 4f / 40),
                "A bevel 4 deep on a solid 40 deep"
            );
        }

        foreach ((float depth, float bevelDepth) in new[] { (100f, 4f), (100f, 10f) })
        {
            MeshState faces = MeshState.Of(resource, 0);
            MeshState walls = MeshState.Of(resource, 1);
            extrusion.Depth.Value = depth;
            extrusion.BevelDepth.Value = bevelDepth;
            Reconcile(extrusion, resource);
            resource.UpdateLayout(s_canvas, density: 1);

            string what = $"A bevel {bevelDepth} deep on a solid {depth} deep";
            using (Assert.EnterMultipleScope())
            {
                faces.AssertRebuilt(resource, 0);
                walls.AssertRebuilt(resource, 1);
                Assert.That(resource.Outline, Is.SameAs(outline), $"{what}: the outline");
                Assert.That(resource.BevelOutlines, Is.SameAs(bevel), $"{what}: the bevel's outlines");
                Assert.That(bevel.Band, Is.SameAs(band), $"{what}: the band and its points");
                AssertMeshes(
                    resource,
                    ExtrusionMeshBuilder.BuildFaces(outline, bevel, bevelDepth / depth),
                    ExtrusionMeshBuilder.BuildWalls(outline, bevelDepth / depth),
                    what
                );
            }
        }
    }

    // The steps of a rounded bevel lie where the size puts them, so they too are kept when a depth changes.
    [Test]
    public void WithARoundBevel_TheDepthAndTheBevelsDepth_StillRewriteOnlyTheMeshes()
    {
        Extrusion3D extrusion = CreateBevelled(12, 4, CreateText("Beutl"));
        extrusion.BevelProfile.Value = ExtrusionBevelProfile.Round;
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = resource.Outline!;
        ExtrusionBevel bevel = resource.BevelOutlines!;
        ExtrusionBandSteps steps = bevel.BandSteps;

        foreach ((float depth, float bevelDepth) in new[] { (40f, 4f), (100f, 4f), (100f, 10f) })
        {
            extrusion.Depth.Value = depth;
            extrusion.BevelDepth.Value = bevelDepth;
            Reconcile(extrusion, resource);
            resource.UpdateLayout(s_canvas, density: 1);

            string what = $"A bevel {bevelDepth} deep on a solid {depth} deep";
            using (Assert.EnterMultipleScope())
            {
                Assert.That(resource.Outline, Is.SameAs(outline), $"{what}: the outline");
                Assert.That(resource.BevelOutlines, Is.SameAs(bevel), $"{what}: the bevel's outlines");
                Assert.That(bevel.BandSteps, Is.SameAs(steps), $"{what}: the steps");
                AssertMeshes(
                    resource,
                    ExtrusionMeshBuilder.BuildFaces(
                        outline,
                        bevel,
                        bevelDepth / depth,
                        profile: ExtrusionBevelProfile.Round
                    ),
                    ExtrusionMeshBuilder.BuildWalls(outline, bevelDepth / depth),
                    what
                );
            }
        }
    }

    [Test]
    public void ChangingTheBevelsProfile_RewritesTheMeshes_FromTheOutlinesTheResourceKeeps()
    {
        Extrusion3D extrusion = CreateBevelled(6, 4, CreateText("Beutl"));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = resource.Outline!;
        ExtrusionBevel bevel = resource.BevelOutlines!;

        foreach (ExtrusionBevelProfile profile in new[] { ExtrusionBevelProfile.Round, ExtrusionBevelProfile.Chamfer })
        {
            MeshState faces = MeshState.Of(resource, 0);
            extrusion.BevelProfile.Value = profile;
            Reconcile(extrusion, resource);
            resource.UpdateLayout(s_canvas, density: 1);

            using (Assert.EnterMultipleScope())
            {
                faces.AssertRebuilt(resource, 0);
                Assert.That(resource.Outline, Is.SameAs(outline), $"{profile}: the outline");
                Assert.That(resource.BevelOutlines, Is.SameAs(bevel), $"{profile}: the bevel's outlines");
                AssertMeshes(
                    resource,
                    ExtrusionMeshBuilder.BuildFaces(outline, bevel, 4f / 40, profile: profile),
                    ExtrusionMeshBuilder.BuildWalls(outline, 4f / 40),
                    $"{profile}"
                );
            }
        }
    }

    [Test]
    public void WithoutABevel_ChangingItsProfile_BuildsNothingAgain()
    {
        Extrusion3D extrusion = CreateBevelled(0, 4, CreateText("Beutl"));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        int laidOut = resource.Version;

        extrusion.BevelProfile.Value = ExtrusionBevelProfile.Round;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Version, Is.Not.EqualTo(laidOut), "The profile must reach the resource.");
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
        }
    }

    // A fill paints the same paths in any color, and a bevel does not change that.
    [Test]
    public void WithABevel_ChangingOnlyTheFill_BuildsNothingAgain()
    {
        var brush = new SolidColorBrush(Colors.Red);
        RectShape rect = CreateRect(100, 50);
        rect.Fill.Value = brush;
        Extrusion3D extrusion = CreateBevelled(6, 4, rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = resource.Outline!;
        ExtrusionBevel bevel = resource.BevelOutlines!;
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        int laidOut = resource.Version;

        brush.Color.Value = Colors.Blue;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Version, Is.Not.EqualTo(laidOut), "The new color must reach the resource.");
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
            Assert.That(resource.Outline, Is.SameAs(outline));
            Assert.That(resource.BevelOutlines, Is.SameAs(bevel));
        }
    }

    // The size decides the bevel's outlines, which are built on the outline the resource keeps.
    [Test]
    public void ChangingTheBevelsSize_BuildsTheBevelsOutlinesAndTheMeshesAgain_OnTheOutlineTheResourceKeeps()
    {
        Extrusion3D extrusion = CreateBevelled(6, 4, CreateText("Beutl"));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = resource.Outline!;
        ExtrusionBevel bevel = resource.BevelOutlines!;
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);

        extrusion.BevelSize.Value = 8;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        ExtrusionBevel? larger = resource.BevelOutlines;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Outline, Is.SameAs(outline));
            Assert.That(larger, Is.Not.Null.And.Not.SameAs(bevel));
            Assert.That(larger?.Size, Is.EqualTo(8));
            faces.AssertRebuilt(resource, 0);
            walls.AssertRebuilt(resource, 1);
            AssertMeshes(
                resource,
                ExtrusionMeshBuilder.BuildFaces(outline, larger, 4f / 40),
                ExtrusionMeshBuilder.BuildWalls(outline, 4f / 40),
                "A size of 8"
            );
        }

        extrusion.BevelSize.Value = 0;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Outline, Is.SameAs(outline));
            Assert.That(resource.BevelOutlines, Is.Null);
            AssertMeshes(
                resource,
                ExtrusionMeshBuilder.BuildFaces(outline),
                ExtrusionMeshBuilder.BuildWalls(outline),
                "A size of 0"
            );
        }
    }

    // There is a bevel only when its size and its depth are both above zero. A value an expression can give and
    // the editor cannot, negative or not a number, counts as zero. Without a bevel the solid is the plain one,
    // which a change of depth never rebuilds.
    [TestCase(0f, 4f)]
    [TestCase(0.04f, 4f)]
    [TestCase(-6f, 4f)]
    [TestCase(float.NaN, 4f)]
    [TestCase(float.PositiveInfinity, 4f)]
    [TestCase(6f, 0f)]
    [TestCase(6f, -4f)]
    [TestCase(6f, float.NaN)]
    [TestCase(6f, float.PositiveInfinity)]
    public void WithoutABevel_TheSolidIsThePlainOne_AndChangingTheDepthKeepsItsMeshes(float size, float bevelDepth)
    {
        Extrusion3D extrusion = CreateBevelled(size, bevelDepth, CreateRect(100, 50));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        // The values as they reach the resource, whatever the properties make of them.
        resource.BevelSize = size;
        resource.BevelDepth = bevelDepth;
        resource.UpdateLayout(s_canvas, density: 1);
        ExtrusionOutline outline = resource.Outline!;
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.BevelOutlines, Is.Null);
            AssertMeshes(
                resource,
                ExtrusionMeshBuilder.BuildFaces(outline),
                ExtrusionMeshBuilder.BuildWalls(outline),
                "Without a bevel"
            );
        }

        resource.Depth = 100;
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
        }
    }

    // Each bevel is half of the depth at most. There the two meet along the outline, halfway through the solid,
    // and no wall is left. Past that the meshes do not depend on either depth.
    [Test]
    public void ABevelDeeperThanHalfTheDepth_IsHalfOfIt_AndLeavesNoWalls()
    {
        Extrusion3D extrusion = CreateBevelled(6, 30, CreateRect(400, 150));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = resource.Outline!;
        ExtrusionBevel bevel = resource.BevelOutlines!;

        // The rect covers (200, 25) to (600, 275) around the canvas's center, and its flat faces 6 inside that.
        (Vector3 edgeMin, Vector3 edgeMax) = WorldBounds(resource, 0);
        (Vector3 frontMin, Vector3 frontMax) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        (Vector3 backMin, Vector3 backMax) = WorldBounds(resource, ExtrusionMeshBuilder.BackZ);
        using (Assert.EnterMultipleScope())
        {
            AssertMeshes(
                resource,
                ExtrusionMeshBuilder.BuildFaces(outline, bevel, 0.5f),
                ExtrusionMeshPart.Empty,
                "At half the depth"
            );
            Assert.That(resource.GetPartMesh(1)!.VertexCount, Is.Zero);
            AssertVector(edgeMin, new Vector3(200, 25, 20), "the outline's least corner");
            AssertVector(edgeMax, new Vector3(600, 275, 20), "the outline's greatest corner");
            AssertVector(frontMin, new Vector3(206, 31, 0), "the front face's least corner");
            AssertVector(frontMax, new Vector3(594, 269, 0), "the front face's greatest corner");
            AssertVector(backMin, new Vector3(206, 31, 40), "the back face's least corner");
            AssertVector(backMax, new Vector3(594, 269, 40), "the back face's greatest corner");
        }

        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        extrusion.Depth.Value = 50;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
        }
    }

    // At the deepest bevel the walls part is a mesh without a vertex. The solid still draws, and still takes a hit.
    [Test]
    public void ASolidWhoseBevelsLeaveNoWalls_IsDrawnAndHit()
    {
        Object3DPartTests.RequireRenderer();
        Extrusion3D CreateExtrusion() => CreateBevelled(20, 30, CreateRect(0, 0, 400, 250, Colors.Red));

        byte[] frame = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var scene = (Scene3D.Resource)
                CreateScene(s_paintCanvas, CreateExtrusion()).ToResource(CreateContext());
            byte[] rendered = RenderScene(scene);
            Assert.That(scene.Objects.Single().GetPartMesh(1)!.VertexCount, Is.Zero, "The solid must have no walls.");
            return rendered;
        });

        // The rect covers x from 120 to 520 around the canvas's center (320, 540), and the solid is 40 deep, so each
        // bevel is 20 deep. The middle of the left bevel lies 10 inside the outline and 10 behind the front face.
        var center = new Vector2(s_paintCanvas.Width / 2, s_paintCanvas.Height / 2);
        Vector2 onTheBevel = ProjectToCanvas(new Vector3(-190, 0, 10), s_paintCanvas);
        using Extrusion3D.Resource resource = LayOut(CreateExtrusion(), s_paintCanvas);
        using Camera3D.Resource camera = Object3DPartTests.CreateDefaultCamera();
        Object3D.Resource? Hit(Vector2 point) =>
            HitTester3D.HitTest(
                new Point(point.X, point.Y),
                (int)s_paintCanvas.Width,
                (int)s_paintCanvas.Height,
                camera,
                [resource]
            );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PixelAt(frame, center).A, Is.EqualTo(255), "The front face is drawn.");
            Assert.That(PixelAt(frame, onTheBevel).A, Is.EqualTo(255), "The bevel is drawn.");
            Assert.That(PixelAt(frame, new Vector2(60, 540)).A, Is.Zero, "Nothing is drawn beside the solid.");
            Assert.That(Hit(center), Is.SameAs(resource), "the front face");
            Assert.That(Hit(onTheBevel), Is.SameAs(resource), "the bevel");
            Assert.That(Hit(new Vector2(60, 540)), Is.Null, "beside the solid");
        }
    }

    // The bevel is cut inward: the solid's center, its placement and the rectangle of the paint are those of the
    // solid without one, and the faces still show the paint and the walls none.
    [Test]
    public void TheBevel_MovesNeitherTheSolidNorThePaint()
    {
        Extrusion3D CreateExtrusion(float size)
        {
            Extrusion3D extrusion = CreateBevelled(size, 4, CreateRect(100.4f, 50.3f));
            extrusion.ShowPaintOnFaces.Value = true;
            return extrusion;
        }

        using Extrusion3D.Resource plain = LayOut(CreateExtrusion(0), s_canvas);
        using Extrusion3D.Resource bevelled = LayOut(CreateExtrusion(6), s_canvas);

        Vertex3D[] faces = MeshState.Of(bevelled, 0).Vertices;
        Vertex3D[] plainFaces = MeshState.Of(plain, 0).Vertices;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bevelled.BevelOutlines, Is.Not.Null);
            Assert.That(bevelled.ContentOffset, Is.EqualTo(plain.ContentOffset));
            Assert.That(bevelled.ContentMatrix, Is.EqualTo(plain.ContentMatrix));
            Assert.That(
                ((DrawableContentTexture)bevelled.GetPartColorMap(0)!).TextureDomain,
                Is.EqualTo(((DrawableContentTexture)plain.GetPartColorMap(0)!).TextureDomain)
            );
            Assert.That(bevelled.GetPartColorMap(1), Is.Null);
            Assert.That(faces.Min(v => v.Position.X), Is.EqualTo(plainFaces.Min(v => v.Position.X)));
            Assert.That(faces.Max(v => v.Position.X), Is.EqualTo(plainFaces.Max(v => v.Position.X)));
            Assert.That(faces.Min(v => v.Position.Y), Is.EqualTo(plainFaces.Min(v => v.Position.Y)));
            Assert.That(faces.Max(v => v.Position.Y), Is.EqualTo(plainFaces.Max(v => v.Position.Y)));
        }
    }

    [Test]
    public void TheBevel_IsSavedAndLoaded_AndIsOffInAFileWithoutIt()
    {
        var extrusion = new Extrusion3D
        {
            BevelSize = { Value = 6.5f },
            BevelDepth = { Value = 2.5f },
            BevelProfile = { Value = ExtrusionBevelProfile.Round },
        };

        JsonObject saved = CoreSerializer.SerializeToJsonObject(extrusion);
        var loaded = (Extrusion3D)CoreSerializer.DeserializeFromJsonObject(saved, typeof(Extrusion3D));
        JsonObject older = CoreSerializer.SerializeToJsonObject(extrusion);
        bool removed =
            older.Remove(nameof(Extrusion3D.BevelSize))
            & older.Remove(nameof(Extrusion3D.BevelDepth))
            & older.Remove(nameof(Extrusion3D.BevelProfile));
        var fromOlder = (Extrusion3D)CoreSerializer.DeserializeFromJsonObject(older, typeof(Extrusion3D));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved[nameof(Extrusion3D.BevelSize)]?.GetValue<float>(), Is.EqualTo(6.5f));
            Assert.That(saved[nameof(Extrusion3D.BevelDepth)]?.GetValue<float>(), Is.EqualTo(2.5f));
            Assert.That(loaded.BevelSize.Value, Is.EqualTo(6.5f));
            Assert.That(loaded.BevelDepth.Value, Is.EqualTo(2.5f));
            Assert.That(loaded.BevelProfile.Value, Is.EqualTo(ExtrusionBevelProfile.Round));
            Assert.That(removed, Is.True);
            Assert.That(fromOlder.BevelSize.Value, Is.Zero);
            Assert.That(fromOlder.BevelDepth.Value, Is.EqualTo(4));
            Assert.That(fromOlder.BevelProfile.Value, Is.EqualTo(ExtrusionBevelProfile.Chamfer));
        }
    }

    // Light that travels straight away from the viewer falls along the walls and straight onto the face. A chamfer
    // is as bright across its whole width, and a rounded bevel brightens all the way from the wall to the face.
    [TestCase(ExtrusionBevelProfile.Chamfer)]
    [TestCase(ExtrusionBevelProfile.Round)]
    public void TheBevel_IsLitAsItsProfileTurns(ExtrusionBevelProfile profile)
    {
        Object3DPartTests.RequireRenderer();
        Extrusion3D extrusion = CreateBevelled(60, 60, CreateRect(0, 0, 400, 250, Colors.Red));
        extrusion.BevelProfile.Value = profile;
        extrusion.Depth.Value = 150;
        extrusion.Material.Value = new BasicMaterial { SpecularColor = { Value = Colors.Black } };
        var scene = new Scene3D
        {
            RenderWidth = { Value = s_paintCanvas.Width },
            RenderHeight = { Value = s_paintCanvas.Height },
            AmbientIntensity = { Value = 0f },
        };
        scene.Lights.Add(new DirectionalLight3D { Direction = { Value = Vector3.UnitZ } });
        scene.Objects.Add(extrusion);

        byte[] frame = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var resource = (Scene3D.Resource)scene.ToResource(CreateContext());
            return RenderScene(resource);
        });

        // 12, 24, 36 and 48 inside the left edge, on the bevel's surface.
        int[] across =
        [
            .. new[] { 0.2f, 0.4f, 0.6f, 0.8f }.Select(share =>
            {
                float lacks = 1 - share;
                float behind = profile == ExtrusionBevelProfile.Round ? 1 - MathF.Sqrt(1 - (lacks * lacks)) : lacks;
                return PixelAt(
                    frame,
                    ProjectToCanvas(new Vector3(-200 + (60 * share), 0, 60 * behind), s_paintCanvas)
                ).G;
            }),
        ];
        int face = PixelAt(frame, new Vector2(320, 540)).G;
        TestContext.Out.WriteLine($"across the bevel {string.Join(", ", across)}; face {face}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(face, Is.GreaterThan(across[0] + 16), "The face is brighter than the bevel beside the wall.");
            if (profile == ExtrusionBevelProfile.Chamfer)
            {
                Assert.That(across.Max() - across.Min(), Is.LessThanOrEqualTo(3), "One slope has one brightness.");
            }
            else
            {
                for (int i = 1; i < across.Length; i++)
                    Assert.That(across[i], Is.GreaterThan(across[i - 1] + 3), $"Step {i} toward the face");
            }
        }
    }

    // A bevel as deep as it is wide slopes at 45 degrees. Light that travels to the right, down and away from the
    // viewer falls straight onto the left bevel and along the right one, with the flat face between the two.
    [TestCase("PBR")]
    [TestCase("Basic")]
    public void TheBevel_IsLitAsASlope(string kind)
    {
        Object3DPartTests.RequireRenderer();
        Extrusion3D extrusion = CreateBevelled(20, 20, CreateRect(0, 0, 400, 250, Colors.Red));
        extrusion.Depth.Value = 60;
        extrusion.Material.Value = kind == "PBR" ? new PBRMaterial() : new BasicMaterial();
        var scene = new Scene3D
        {
            RenderWidth = { Value = s_paintCanvas.Width },
            RenderHeight = { Value = s_paintCanvas.Height },
            AmbientIntensity = { Value = 0.1f },
        };
        scene.Lights.Add(new DirectionalLight3D { Direction = { Value = new Vector3(1, 1, 1) } });
        scene.Objects.Add(extrusion);

        byte[] frame = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var resource = (Scene3D.Resource)scene.ToResource(CreateContext());
            return RenderScene(resource);
        });

        // The rect covers x from 120 to 520 around the canvas's center (320, 540). The middle of a bevel lies 10
        // inside the outline and 10 behind the front face.
        (int R, int G, int B, int A) left = PixelAt(frame, ProjectToCanvas(new Vector3(-190, 0, 10), s_paintCanvas));
        (int R, int G, int B, int A) right = PixelAt(frame, ProjectToCanvas(new Vector3(190, 0, 10), s_paintCanvas));
        (int R, int G, int B, int A) face = PixelAt(frame, new Vector2(320, 540));
        TestContext.Out.WriteLine($"left {left}, face {face}, right {right}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(new[] { left.A, face.A, right.A }, Has.All.EqualTo(255), "The three pixels lie on the solid.");
            Assert.That(
                left.G,
                Is.GreaterThan(face.G + 16),
                "The bevel that faces the light is brighter than the flat face"
            );
            Assert.That(face.G, Is.GreaterThan(right.G + 16), "and the bevel that faces away from it darker.");
        }
    }

    // The stroke is 24 wide and the bevel 8, so the bevel lies on the stroke: it shows the stroke's color, and the
    // flat face, which stays where the face of a plain solid is, shows what 2D draws.
    [Test]
    public void ThePaint_ReachesTheBevel_AndTheFlatFaceShowsWhatTwoDimensionsDrawThere()
    {
        Object3DPartTests.RequireRenderer();
        const float size = 8;
        Drawable[] CreateDrawables()
        {
            var gradient = new LinearGradientBrush();
            gradient.GradientStops.Add(new GradientStop(Colors.Red, 0));
            gradient.GradientStops.Add(new GradientStop(Colors.Yellow, 1));
            return
            [
                new RectShape
                {
                    Width = { Value = 420 },
                    Height = { Value = 300 },
                    Fill = { Value = gradient },
                    Pen =
                    {
                        Value = new Pen
                        {
                            Brush = { Value = new SolidColorBrush(Colors.Blue) },
                            Thickness = { Value = 24 },
                        },
                    },
                    Transform = { Value = new TranslateTransform(20.4f, -150.3f) },
                },
            ];
        }

        (byte[] frame, byte[] twoDimensional, Rect outline) = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CreateContext();
            Extrusion3D extrusion = CreatePaintedExtrusion(new UnlitMaterial(), CreateDrawables());
            extrusion.BevelSize.Value = size;
            extrusion.BevelDepth.Value = size;
            using var scene = (Scene3D.Resource)CreateScene(s_paintCanvas, extrusion).ToResource(context);
            byte[] rendered = RenderScene(scene);
            var solid = (Extrusion3D.Resource)scene.Objects.Single();
            Assert.That(solid.BevelOutlines?.Inner, Is.Not.Null, "The solid must be bevelled around a flat face.");
            return (rendered, RenderDrawables(CreateDrawables(), s_paintCanvas, context), solid.Outline!.Bounds);
        });

        // Halfway across the left bevel: half the size inside the outline and half the bevel's depth behind the face.
        var onTheBevel = new Vector3(
            outline.Left + (size / 2) - (s_paintCanvas.Width / 2),
            outline.Center.Y - (s_paintCanvas.Height / 2),
            size / 2
        );
        (int R, int G, int B, int A) bevel = PixelAt(frame, ProjectToCanvas(onTheBevel, s_paintCanvas));
        FrameDifference difference = CompareInside(
            frame,
            twoDimensional,
            s_paintCanvas,
            margin: (int)MathF.Ceiling(size + 1.5f)
        );
        TestContext.Out.WriteLine($"bevel {bevel}; {difference}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outline.Width, Is.EqualTo(444).Within(0.01), "The outline is the stroke's outer edge.");
            Assert.That(bevel, Is.EqualTo((0, 0, 255, 255)), "The bevel shows the stroke painted there.");
            Assert.That(
                difference.Compared,
                Is.GreaterThan(100_000),
                "The flat face must cover enough of the frame to compare."
            );
            Assert.That(difference.Largest, Is.LessThanOrEqualTo(2), difference.ToString());
        }
    }

    // A red part on the left and a blue part on the right. Turned half a turn about Y, the solid shows its back
    // face and the red part on the right, and the bevel along that part's outer edge is still red: the back bevel
    // shows what is painted at its points, as the back face does.
    [TestCase(false)]
    [TestCase(true)]
    public void ThePaint_OnTheBevel_TurnsWithTheShape(bool turned)
    {
        Object3DPartTests.RequireRenderer();
        Extrusion3D extrusion = CreatePaintedExtrusion(
            new UnlitMaterial(),
            CreateRect(-100, 0, 200, 300, Colors.Red),
            CreateRect(100, 0, 200, 150, Colors.Blue)
        );
        extrusion.BevelSize.Value = 20;
        extrusion.BevelDepth.Value = 20;
        if (turned)
            extrusion.Rotation.Value = new Vector3(0, 180, 0);

        byte[] frame = RenderAtHalfDensity(extrusion);

        // The parts cover x from 120 to 520, so the middle of each outer bevel lies 190 from the canvas's center and
        // 10 behind the face that shows.
        Vector2 left = ProjectToCanvas(new Vector3(-190, 0, 10), s_paintCanvas);
        Vector2 right = ProjectToCanvas(new Vector3(190, 0, 10), s_paintCanvas);
        using (Assert.EnterMultipleScope())
        {
            AssertPixel(frame, left.X, left.Y, turned ? (0, 0, 255, 255) : (255, 0, 0, 255), "the left bevel");
            AssertPixel(frame, right.X, right.Y, turned ? (255, 0, 0, 255) : (0, 0, 255, 255), "the right bevel");
        }
    }

    // The pixel of a frame at one pixel per canvas unit that shows the point, as (R, G, B, A) of premultiplied
    // linear bytes.
    private static (int R, int G, int B, int A) PixelAt(byte[] frame, Vector2 point)
    {
        (int width, _) = FrameSize(s_paintCanvas, 1);
        int i = (((int)point.Y * width) + (int)point.X) * 4;
        return (frame[i + 2], frame[i + 1], frame[i], frame[i + 3]);
    }

    private const float HalfDensity = 0.5f;

    private static RectShape CreateRect(float x, float y, float width, float height, Color fill) =>
        new()
        {
            Width = { Value = width },
            Height = { Value = height },
            Fill = { Value = new SolidColorBrush(fill) },
            Transform = { Value = new TranslateTransform(x, y) },
        };

    // An extrusion that shows the paint of its own children.
    private static Extrusion3D CreatePaintedExtrusion(Material3D material, params Drawable[] children)
    {
        var extrusion = new Extrusion3D { Material = { Value = material }, ShowPaintOnFaces = { Value = true } };
        foreach (Drawable child in children)
            extrusion.Children.Add(child);
        return extrusion;
    }

    // The extrusion alone in a scene of s_paintCanvas, at half the pixels: enough to tell colors apart well inside
    // the shapes.
    private static byte[] RenderAtHalfDensity(Extrusion3D extrusion)
    {
        return VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var scene = (Scene3D.Resource)CreateScene(s_paintCanvas, extrusion).ToResource(CreateContext());
            return RenderScene(scene, HalfDensity);
        });
    }

    // Where a point of the world shows on the canvas under the default camera, whose view's center is the canvas's.
    private static Vector2 ProjectToCanvas(Vector3 world, Size canvas)
    {
        using Camera3D.Resource camera = Object3DPartTests.CreateDefaultCamera();
        Matrix4x4 viewProjection = camera.GetViewMatrix() * camera.GetProjectionMatrix(canvas.Width / canvas.Height);
        Vector4 clip = Vector4.Transform(new Vector4(world, 1), viewProjection);
        // As hit testing maps the frame to normalized device coordinates.
        return new Vector2((clip.X / clip.W + 1) / 2 * canvas.Width, (1 - clip.Y / clip.W) / 2 * canvas.Height);
    }

    // Asserts the pixel that shows the point (x, y) of s_paintCanvas in a frame at half density, as (R, G, B, A) of
    // premultiplied linear bytes.
    private static void AssertPixel(byte[] frame, float x, float y, (int R, int G, int B, int A) expected, string what)
    {
        (int width, _) = FrameSize(s_paintCanvas, HalfDensity);
        int i = (((int)(y * HalfDensity) * width) + (int)(x * HalfDensity)) * 4;
        (int R, int G, int B, int A) actual = (frame[i + 2], frame[i + 1], frame[i], frame[i + 3]);
        int difference = Math.Max(
            Math.Max(Math.Abs(actual.R - expected.R), Math.Abs(actual.G - expected.G)),
            Math.Max(Math.Abs(actual.B - expected.B), Math.Abs(actual.A - expected.A))
        );
        Assert.That(
            difference,
            Is.LessThanOrEqualTo(8),
            $"{what} at ({x}, {y}) is (R, G, B, A) {actual}, not {expected}."
        );
    }

    // The outline a layout on the canvas builds the resource's solid from.
    private static ExtrusionOutline OutlineOf(Extrusion3D.Resource resource, Size canvas)
    {
        using PaintedPaths painted = PaintedArea.CollectPaths(resource.Children, canvas);
        return ExtrusionOutline.Create(painted.Paths)!;
    }

    private static Scene3D CreateScene(Size canvas, params Object3D[] objects)
    {
        // White ambient light at full strength and no other light show a lit material's color as it is.
        var scene = new Scene3D
        {
            RenderWidth = { Value = canvas.Width },
            RenderHeight = { Value = canvas.Height },
            AmbientIntensity = { Value = 1 },
        };
        foreach (Object3D obj in objects)
            scene.Objects.Add(obj);
        return scene;
    }

    // The scene as a scene recording renders it, which is where a part's recorded color map gets its texture. A new
    // node and an uncached request for every frame, so no frame shows anything of an earlier one.
    private static byte[] RenderScene(Scene3D.Resource scene, float density = 1)
    {
        using var node = new Scene3DRenderNode(scene);
        return Rasterize(node, new Size(scene.RenderWidth, scene.RenderHeight), density);
    }

    // What a 2D scene of the canvas size draws of the drawables.
    private static byte[] RenderDrawables(
        Drawable[] drawables,
        Size canvas,
        CompositionContext context,
        float density = 1
    )
    {
        Drawable.Resource[] resources = [.. drawables.Select(drawable => drawable.ToResource(context))];
        try
        {
            using var root = new ContainerRenderNode();
            using (var graphics = new GraphicsContext2D(root, canvas, density))
            {
                foreach (Drawable.Resource resource in resources)
                    graphics.DrawDrawable(resource);
            }

            return Rasterize(root, canvas, density);
        }
        finally
        {
            foreach (Drawable.Resource resource in resources)
                resource.Dispose();
        }
    }

    // The canvas at density pixels per unit, as premultiplied linear BGRA bytes row after row.
    private static byte[] Rasterize(RenderNode root, Size canvas, float density)
    {
        (int width, int height) = FrameSize(canvas, density);
        var frame = new byte[width * height * 4];
        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = new Rect(canvas),
                OutputScale = density,
                MaxWorkingScale = density,
                CacheOptions = RenderCacheOptions.Disabled,
            }
        );
        using RenderNodeRasterization raster = renderer.Rasterize();
        if (raster.Bitmap is null)
            return frame;

        // The rasterization covers what was drawn, which need not start at the canvas's corner.
        using Bitmap bitmap = raster.Bitmap.Convert(
            BitmapColorType.Bgra8888,
            BitmapAlphaType.Premul,
            BitmapColorSpace.LinearSrgb
        );
        int left = (int)MathF.Round(raster.Bounds.X * density);
        int top = (int)MathF.Round(raster.Bounds.Y * density);
        for (int y = Math.Max(0, -top); y < bitmap.Height && top + y < height; y++)
        {
            Span<byte> row = bitmap.GetRow(y);
            int from = Math.Max(0, -left);
            int count = Math.Min(bitmap.Width, width - left) - from;
            if (count > 0)
                row.Slice(from * 4, count * 4).CopyTo(frame.AsSpan((((top + y) * width) + left + from) * 4));
        }

        return frame;
    }

    private static (int Width, int Height) FrameSize(Size canvas, float density) =>
        ((int)MathF.Ceiling(canvas.Width * density), (int)MathF.Ceiling(canvas.Height * density));

    private readonly record struct FrameDifference(int Largest, int X, int Y, int Channel, int Compared, string Pixels)
    {
        public override string ToString() =>
            $"The largest difference is {Largest} at pixel ({X}, {Y}), channel {Channel}, {Pixels}, over {Compared} pixels.";
    }

    // Compares the pixels that lie farther than 1.5 px inside what 2D covers: those the 2D render covers fully
    // together with all eight around them. Nearer the outline the face's edge is the mesh's, not the paint's. A
    // larger margin takes the pixels that many around a pixel in place of the eight.
    private static FrameDifference CompareInside(
        byte[] frame,
        byte[] twoDimensional,
        Size canvas,
        float density = 1,
        int margin = 1
    )
    {
        (int width, int height) = FrameSize(canvas, density);
        int largest = 0,
            atX = 0,
            atY = 0,
            atChannel = 0,
            compared = 0;
        for (int y = margin; y < height - margin; y++)
        {
            for (int x = margin; x < width - margin; x++)
            {
                if (!IsCoveredWithItsNeighbours(x, y))
                    continue;

                compared++;
                int i = ((y * width) + x) * 4;
                for (int channel = 0; channel < 4; channel++)
                {
                    int difference = Math.Abs(frame[i + channel] - twoDimensional[i + channel]);
                    if (difference > largest)
                        (largest, atX, atY, atChannel) = (difference, x, y, channel);
                }
            }
        }

        int at = ((atY * width) + atX) * 4;
        return new FrameDifference(
            largest,
            atX,
            atY,
            atChannel,
            compared,
            $"(B, G, R, A) ({string.Join(", ", frame[at..(at + 4)])}) against ({string.Join(", ", twoDimensional[at..(at + 4)])})"
        );

        bool IsCoveredWithItsNeighbours(int x, int y)
        {
            for (int dy = -margin; dy <= margin; dy++)
            {
                for (int dx = -margin; dx <= margin; dx++)
                {
                    if (twoDimensional[((((y + dy) * width) + x + dx) * 4) + 3] != 255)
                        return false;
                }
            }

            return true;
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

        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = new Rect(canvas),
                CacheOptions = RenderCacheOptions.Disabled,
            }
        );
        using RenderNodeRasterization raster = renderer.Rasterize();
        using Bitmap bitmap = raster.Bitmap!.Convert(
            BitmapColorType.Bgra8888,
            BitmapAlphaType.Unpremul,
            BitmapColorSpace.Srgb
        );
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

        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest { Intent = RenderIntent.Preview, TargetDomain = new Rect(canvas) }
        );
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
                outline.Points[outline.Triangles[i + 2]]
            );
        }

        return area;
    }

    private static double TriangleArea(Vector2 a, Vector2 b, Vector2 c) =>
        Math.Abs((((double)b.X - a.X) * ((double)c.Y - a.Y)) - (((double)b.Y - a.Y) * ((double)c.X - a.X))) / 2;

    private static int CountHoles(ExtrusionOutline outline) => outline.Rings.Count(ring => ring.IsHole);

    // The area inside the outline's holes, whatever stands in them.
    private static double HoleArea(ExtrusionOutline outline)
    {
        double area = 0;
        foreach (ExtrusionRing ring in outline.Rings)
        {
            if (!ring.IsHole)
                continue;

            double sum = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                Vector2 p = outline.Points[ring.Start + i];
                Vector2 q = outline.Points[ring.Start + ((i + 1) % ring.Count)];
                sum += ((double)p.X * q.Y) - ((double)q.X * p.Y);
            }

            area += Math.Abs(sum) / 2;
        }

        return area;
    }

    // The one path the drawable paints, on the canvas.
    private static SKPath PaintedPath(Drawable.Resource drawable)
    {
        using PaintedPaths painted = PaintedArea.CollectPaths([drawable], s_canvas);
        Assert.That(painted.Paths, Has.Count.EqualTo(1), "The drawable must paint a single path.");
        return new SKPath(painted.Paths[0]);
    }

    // Fills the paths, each by its own rule, and the united path, without antialiasing at four pixels per unit, and
    // counts the pixels they disagree on whose eight neighbours they disagree on too: an edge the union moved by a
    // pixel counts nothing, and a hole it filled counts all but its rim. Covered is what the paths fill.
    private static (int Different, int Covered) ComparePainted(IReadOnlyList<SKPath> paths, SKPath united)
    {
        const int Scale = 4;
        SKRect bounds = paths[0].Bounds;
        foreach (SKPath path in paths)
            bounds = SKRect.Union(bounds, path.Bounds);
        if (!united.IsEmpty)
            bounds = SKRect.Union(bounds, united.Bounds);

        int width = (int)MathF.Ceiling(bounds.Width * Scale) + 4;
        int height = (int)MathF.Ceiling(bounds.Height * Scale) + 4;
        using SKBitmap expected = Fill(paths);
        using SKBitmap actual = Fill([united]);
        ReadOnlySpan<byte> expectedPixels = expected.GetPixelSpan();
        ReadOnlySpan<byte> actualPixels = actual.GetPixelSpan();
        int stride = expected.RowBytes;
        var differs = new bool[width * height];
        int covered = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool filled = expectedPixels[(y * stride) + x] != 0;
                if (filled)
                    covered++;
                differs[(y * width) + x] = filled != (actualPixels[(y * stride) + x] != 0);
            }
        }

        int different = 0;
        for (int y = 1; y < height - 1; y++)
        {
            for (int x = 1; x < width - 1; x++)
            {
                bool all = true;
                for (int dy = -1; dy <= 1 && all; dy++)
                {
                    for (int dx = -1; dx <= 1 && all; dx++)
                        all = differs[((y + dy) * width) + x + dx];
                }

                if (all)
                    different++;
            }
        }

        return (different, covered);

        SKBitmap Fill(IReadOnlyList<SKPath> filled)
        {
            var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Alpha8));
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Empty);
            canvas.Translate(2, 2);
            canvas.Scale(Scale);
            canvas.Translate(-bounds.Left, -bounds.Top);
            using var paint = new SKPaint { IsAntialias = false, Color = SKColors.Black };
            foreach (SKPath path in filled)
                canvas.DrawPath(path, paint);
            return bitmap;
        }
    }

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
                ImmutableCollectionsMarshal.AsArray(mesh.Indices)!
            );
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

// A white rect that counts how often it is drawn, so a test can tell whether a layout traced the drawables again. Top-level
// and partial because the resource generator does not support nested types.
internal sealed partial class DrawCountingRect : Drawable
{
    public int Draws { get; set; }

    public new partial class Resource
    {
        protected override Size MeasureCore(Size availableSize) => new(200, 100);

        protected override void OnDraw(GraphicsContext2D context)
        {
            RequireOriginal().Draws++;
            context.DrawRectangle(new Rect(0, 0, 200, 100), Brushes.Resource.White, null);
        }
    }
}
