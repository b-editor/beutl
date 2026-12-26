using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
public class GeometryRenderNodeTest
{
    [Test]
    public void Update_ShouldReturnFalse_WhenAllPropertiesMatch()
    {
        var (geometryResource, fillResource, penResource) = CreateOutlinedEllipse();

        var node = new GeometryRenderNode(geometryResource, fillResource, penResource);

        Assert.That(node.Update(geometryResource, fillResource, penResource), Is.False);
    }

    [Test]
    public void Update_ShouldReturnTrue_WhenPropertiesDoNotMatch()
    {
        var geometry1 = new EllipseGeometry { Width = { Value = 100 }, Height = { Value = 100 } };
        var geometry2 = new EllipseGeometry { Width = { Value = 100 }, Height = { Value = 100 } };
        Brush fill1 = new SolidColorBrush(Colors.Red);
        Brush fill2 = new SolidColorBrush(Colors.Blue);
        Pen pen1 = new Pen { Brush = { Value = Brushes.Black }, Thickness = { Value = 1 } };
        Pen pen2 = new Pen { Brush = { Value = Brushes.Black }, Thickness = { Value = 2 } };
        var geometryResource1 = geometry1.ToResource(CompositionContext.Default);
        var geometryResource2 = geometry2.ToResource(CompositionContext.Default);
        var fillResource1 = fill1.ToResource(CompositionContext.Default);
        var fillResource2 = fill2.ToResource(CompositionContext.Default);
        var penResource1 = pen1.ToResource(CompositionContext.Default);
        var penResource2 = pen2.ToResource(CompositionContext.Default);

        var node = new GeometryRenderNode(geometryResource1, fillResource1, penResource1);

        Assert.That(node.Update(geometryResource2, fillResource1, penResource1), Is.True);
        Assert.That(node.Update(geometryResource1, fillResource2, penResource1), Is.True);
        Assert.That(node.Update(geometryResource1, fillResource1, penResource2), Is.True);
    }

    [Test]
    public void Measure_ShouldReportRecordedFragment()
    {
        var (geometryResource, fillResource, penResource) = CreateOutlinedEllipse();
        using var node = new GeometryRenderNode(geometryResource, fillResource, penResource);
        using var renderer = CreateRenderer(node);
        RenderNodeMeasurement measurement = renderer.Measure();

        Assert.Multiple(() =>
        {
            Assert.That(measurement.HasFragments, Is.True);
            Assert.That(measurement.HasContributingValues, Is.True);
            Assert.That(measurement.ValueCardinality, Is.EqualTo(RenderValueCardinality.Single));
        });
    }

    [Test]
    public void Measure_ShouldCoverTheFill_WhenANegativeOffsetErodesTheStroke()
    {
        var geometry = new EllipseGeometry { Width = { Value = 140 }, Height = { Value = 95 } };
        Brush fill = new SolidColorBrush(Colors.Gold);
        Pen pen = new Pen
        {
            Brush = { Value = Brushes.Blue },
            Thickness = { Value = 5 },
            Offset = { Value = -12 },
        };
        var geometryResource = geometry.ToResource(CompositionContext.Default);
        var fillResource = fill.ToResource(CompositionContext.Default);
        var penResource = pen.ToResource(CompositionContext.Default);
        Rect fillBounds = geometryResource.Bounds;
        Rect strokeBounds = geometryResource.GetRenderBounds(penResource);
        using var node = new GeometryRenderNode(geometryResource, fillResource, penResource);
        using var renderer = CreateRenderer(node);

        RenderNodeMeasurement measurement = renderer.Measure();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                strokeBounds.Contains(fillBounds),
                Is.False,
                "the negative offset must pull the stroke off the fill's extremes for this case to be meaningful"
            );
            Assert.That(
                measurement.OutputBounds.Contains(fillBounds),
                Is.True,
                "the declared output must cover the fill the draw callback paints, not just the eroded stroke"
            );
        }
    }

    [Test]
    public void Measure_ShouldCoverTheFill_WhenATrimmedPenStrokesOnlyAnArc()
    {
        var geometry = new EllipseGeometry { Width = { Value = 140 }, Height = { Value = 95 } };
        Brush fill = new SolidColorBrush(Colors.Gold);
        Pen pen = new Pen
        {
            Brush = { Value = Brushes.Blue },
            Thickness = { Value = 5 },
            TrimStart = { Value = 40 },
            TrimEnd = { Value = 60 },
        };
        var geometryResource = geometry.ToResource(CompositionContext.Default);
        var fillResource = fill.ToResource(CompositionContext.Default);
        var penResource = pen.ToResource(CompositionContext.Default);
        Rect fillBounds = geometryResource.Bounds;
        Rect strokeBounds = geometryResource.GetRenderBounds(penResource);
        using var node = new GeometryRenderNode(geometryResource, fillResource, penResource);
        using var renderer = CreateRenderer(node);

        RenderNodeMeasurement measurement = renderer.Measure();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                strokeBounds.Contains(fillBounds),
                Is.False,
                "the trim must pull the stroke off the fill's extremes for this case to be meaningful"
            );
            Assert.That(
                measurement.OutputBounds.Contains(fillBounds),
                Is.True,
                "the declared output must cover the fill the draw callback paints, not just the trimmed arc"
            );
        }
    }

    [Test]
    public void Measure_ShouldStayStrokeOnly_WhenThereIsNoFillToCover()
    {
        var geometry = new EllipseGeometry { Width = { Value = 140 }, Height = { Value = 95 } };
        Pen pen = new Pen
        {
            Brush = { Value = Brushes.Blue },
            Thickness = { Value = 5 },
            Offset = { Value = -12 },
        };
        var geometryResource = geometry.ToResource(CompositionContext.Default);
        var penResource = pen.ToResource(CompositionContext.Default);
        Rect fillBounds = geometryResource.Bounds;
        Rect strokeBounds = geometryResource.GetRenderBounds(penResource);
        using var node = new GeometryRenderNode(geometryResource, null, penResource);
        using var renderer = CreateRenderer(node);

        RenderNodeMeasurement measurement = renderer.Measure();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                measurement.OutputBounds,
                Is.EqualTo(strokeBounds),
                "without a fill there is nothing outside the stroke to cover, so the bound must stay stroke-only"
            );
            Assert.That(
                measurement.OutputBounds.Contains(fillBounds),
                Is.False,
                "growing a fill-less stroke to the fill would waste the intermediate it allocates"
            );
        }
    }

    [TestCase(50f, 50f, true, TestName = "HitTest_ShouldReturnTrue_WhenPointIsInsideGeometry")]
    [TestCase(150f, 150f, false, TestName = "HitTest_ShouldReturnFalse_WhenPointIsOutsideGeometry")]
    public void HitTest_ShouldMatchTheFilledGeometry(float x, float y, bool expected)
    {
        var (geometryResource, fillResource, penResource) = CreateOutlinedEllipse();
        using var node = new GeometryRenderNode(geometryResource, fillResource, penResource);
        using var renderer = CreateRenderer(node);

        Assert.That(renderer.HitTest(new Point(x, y)), Is.EqualTo(expected));
    }

    [Test]
    public void HitTest_ShouldReturnTrue_WhenPointIsInsideGeometryStroke()
    {
        var geometry = new EllipseGeometry { Width = { Value = 100 }, Height = { Value = 100 } };
        Pen pen = new Pen { Brush = { Value = Brushes.Black }, Thickness = { Value = 50 } };
        var geometryResource = geometry.ToResource(CompositionContext.Default);
        var penResource = pen.ToResource(CompositionContext.Default);
        using var node = new GeometryRenderNode(geometryResource, null, penResource);
        using var renderer = CreateRenderer(node);
        var point = new Point(0, 50);

        Assert.That(renderer.HitTest(point), Is.True);
    }

    [Test]
    public void HitTest_UsesTheUpdatedPenWithoutRecompilingThePlan()
    {
        var geometry = new EllipseGeometry { Width = { Value = 100 }, Height = { Value = 100 } };
        Brush.Resource fill = Brushes.Resource.White;
        var thinPen = new Pen { Brush = { Value = Brushes.Black }, Thickness = { Value = 1 } };
        var thickPen = new Pen { Brush = { Value = Brushes.Black }, Thickness = { Value = 30 } };
        Geometry.Resource geometryResource = geometry.ToResource(CompositionContext.Default);
        Pen.Resource thinPenResource = thinPen.ToResource(CompositionContext.Default);
        Pen.Resource thickPenResource = thickPen.ToResource(CompositionContext.Default);
        using var node = new GeometryRenderNode(geometryResource, fill, thinPenResource);
        using var renderer = CreateRenderer(node);
        var point = new Point(-10, 50);

        renderer.Rasterize().Dispose();
        long compilations = renderer.StructuralPlanCacheStatistics.Compilations;
        Assert.That(renderer.HitTest(point), Is.False);
        Assert.That(node.Update(geometryResource, fill, thickPenResource), Is.True);
        renderer.Rasterize().Dispose();
        Assert.That(renderer.HitTest(point), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(compilations, Is.GreaterThan(0));
            Assert.That(renderer.StructuralPlanCacheStatistics.Compilations, Is.EqualTo(compilations));
        });
    }

    // A red 100x100 ellipse outlined by a black pen one unit thick.
    private static (Geometry.Resource Geometry, Brush.Resource Fill, Pen.Resource Pen) CreateOutlinedEllipse()
    {
        var geometry = new EllipseGeometry { Width = { Value = 100 }, Height = { Value = 100 } };
        Brush fill = new SolidColorBrush(Colors.Red);
        Pen pen = new Pen { Brush = { Value = Brushes.Black }, Thickness = { Value = 1 } };
        return (
            geometry.ToResource(CompositionContext.Default),
            fill.ToResource(CompositionContext.Default),
            pen.ToResource(CompositionContext.Default)
        );
    }

    private static RenderNodeRenderer CreateRenderer(RenderNode node) =>
        new(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            }
        );
}
