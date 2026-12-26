using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D;
using Beutl.Media;
using Moq;
using static Beutl.UnitTests.Engine.Graphics3D.Scene3DRenderNodeTestScenes;

namespace Beutl.UnitTests.Engine.Graphics3D;

// A 3D scene exists only on the 3D backend, so without one the preview draws a placeholder over the scene's
// rectangle, which records its bounds and answers clicks for the whole scene.
[NonParallelizable]
[TestFixture]
public sealed class Scene3DRenderNodeBackendAvailabilityTests
{
    private static readonly Rect s_sceneBounds = new(0, 0, 32, 24);
    private static readonly Point s_sceneCenter = new(16, 12);

    [Test]
    public void HitTest_WithoutA3DCapableBackend_HitsThePlaceholderInPreview()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                HitTestSceneCenter(supports3DRendering: false),
                Is.True,
                "the preview placeholder answers a hit over the scene's bounds"
            );
            Assert.That(
                HitTestSceneCenter(supports3DRendering: true),
                Is.True,
                "the control: with a backend the same point over the same scene is hit"
            );
        });
    }

    [Test]
    public void Recording_WithoutA3DCapableBackend_RecordsThePlaceholderBounds()
    {
        using RenderNodeMeasurementProbe without = MeasureScene(supports3DRendering: false);
        using RenderNodeMeasurementProbe with = MeasureScene(supports3DRendering: true);

        Assert.Multiple(() =>
        {
            Assert.That(
                without.Measurement.HasFragments,
                Is.True,
                "the preview placeholder records a fragment over the scene's bounds"
            );
            Assert.That(without.Measurement.OutputBounds, Is.EqualTo(s_sceneBounds));
            Assert.That(
                with.Measurement.HasFragments,
                Is.True,
                "the control: with a backend the scene records its value"
            );
            Assert.That(with.Measurement.OutputBounds, Is.EqualTo(s_sceneBounds));
        });
    }

    [Test]
    public void HitTest_WithoutA3DCapableBackend_CoversItsAreaOverThe2DContent()
    {
        var rect = new Rect(0, 0, 8, 8);
        var insideRectOnly = new Point(4, 4);
        var insideSceneOnly = new Point(24, 16);
        var outsideBoth = new Point(48, 40);
        using var fill = new SolidColorBrush(Colors.Red).ToResource(CompositionContext.Default);
        using var root = new ContainerRenderNode();
        using var scene = CreateScene(s_sceneBounds);
        // Children draw in order, so the scene is on top of the rectangle.
        root.AddChild(new RectangleRenderNode(rect, fill, null));
        root.AddChild(new Scene3DRenderNode(scene));
        using var renderer = new RenderNodeRenderer(root, CreateRequest(s_sceneBounds, supports3DRendering: false));

        Assert.Multiple(() =>
        {
            Assert.That(
                renderer.HitTest(insideRectOnly),
                Is.True,
                "the 2D content beneath the placeholder still answers"
            );
            Assert.That(
                renderer.HitTest(insideSceneOnly),
                Is.True,
                "the placeholder covers the whole area of the scene"
            );
            Assert.That(renderer.HitTest(outsideBoth), Is.False, "a point outside both still hits nothing");
        });
    }

    [Test]
    public void HitTest_AfterTheSharedContextFailedToInitialize_HitsThePlaceholder()
    {
        // The production path: no request value is stated, so the renderer predicts from the process-wide
        // graphics state, which here records that building the shared context failed.
        bool afterFailure = HitTestSceneCenterUnder(
            new InstalledGraphics(null, null, null, FailedToInitialize: true),
            supports3DRendering: null
        );
        bool beforeAnyContext = HitTestSceneCenterUnder(
            new InstalledGraphics(null, null, null, FailedToInitialize: false),
            supports3DRendering: null
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                afterFailure,
                Is.True,
                "once the shared context is known to be unbuildable the preview draws a placeholder that answers"
            );
            Assert.That(
                beforeAnyContext,
                Is.True,
                "the control: before any context exists the first allocation builds one, so the scene records"
            );
        });
    }

    [Test]
    public void HitTest_UnderAContextWithout3DRendering_HitsThePlaceholder()
    {
        var context = new Mock<IGraphicsContext>();
        context.SetupGet(static c => c.Supports3DRendering).Returns(false);

        bool result = HitTestSceneCenterUnder(
            new InstalledGraphics(context.Object, null, null, FailedToInitialize: false),
            supports3DRendering: null
        );

        Assert.That(result, Is.True, "an installed context that cannot render 3D previews a placeholder that answers");
    }

    private static bool HitTestSceneCenterUnder(InstalledGraphics graphics, bool? supports3DRendering)
    {
        InstalledGraphics previous = GraphicsContextFactory.ExchangeInstalledGraphics(graphics);
        try
        {
            return HitTestSceneCenter(supports3DRendering);
        }
        finally
        {
            GraphicsContextFactory.ExchangeInstalledGraphics(previous);
        }
    }

    private static bool HitTestSceneCenter(bool? supports3DRendering)
    {
        using var scene = CreateScene(s_sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        using var renderer = new RenderNodeRenderer(node, CreateRequest(s_sceneBounds, supports3DRendering));
        return renderer.HitTest(s_sceneCenter);
    }

    private static RenderNodeMeasurementProbe MeasureScene(bool supports3DRendering)
    {
        Scene3D.Resource scene = CreateScene(s_sceneBounds);
        var node = new Scene3DRenderNode(scene);
        var renderer = new RenderNodeRenderer(node, CreateRequest(s_sceneBounds, supports3DRendering));
        return new RenderNodeMeasurementProbe(scene, node, renderer, renderer.Measure());
    }
}
