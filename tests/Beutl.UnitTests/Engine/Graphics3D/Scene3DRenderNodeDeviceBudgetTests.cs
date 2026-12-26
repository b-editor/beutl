using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Nodes;
using Beutl.Language;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Moq;
using static Beutl.UnitTests.Engine.Graphics3D.Scene3DRenderNodeTestScenes;

namespace Beutl.UnitTests.Engine.Graphics3D;

// A preview replaces a 3D scene the device cannot allocate with a placeholder, so its recording still has
// bounds and answers hits. The scene is larger than the fixed shadow extents, so a refusal is about its size;
// the tiny-scene cases cover devices too small for any 3D.
[NonParallelizable]
[TestFixture]
public sealed class Scene3DRenderNodeDeviceBudgetTests
{
    private const int SceneWidth = 4096;
    private const int SceneHeight = 3072;
    private const int CubeFaceBudget = PointShadowPass.DefaultCubeFaceSize;
    private const int ShadowMapBudget = ShadowPass.DefaultShadowMapSize;

    private static readonly Rect s_sceneBounds = new(0, 0, SceneWidth, SceneHeight);
    private static readonly Point s_sceneCenter = new(SceneWidth / 2, SceneHeight / 2);
    private static readonly Rect s_tinySceneBounds = new(0, 0, 64, 48);

    [Test]
    public void HitTest_OverTheDeviceAttachmentBudget_HitsThePlaceholderInPreview()
    {
        RenderNodeRenderRequest overRequest = CreateRequest(Budget(attachment: SceneWidth / 2), s_sceneBounds);
        RenderNodeRenderRequest withinRequest = CreateRequest(Budget(attachment: SceneWidth), s_sceneBounds);
        string expected = string.Format(
            MessageStrings.Scene3DExtentLimitExceeded,
            SceneWidth,
            SceneHeight,
            SceneWidth / 2
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                HitTestSceneCenter(Budget(attachment: SceneWidth / 2)),
                Is.True,
                "the preview placeholder over a refused scene answers a hit over its bounds"
            );
            Assert.That(
                HitTestSceneCenter(Budget(attachment: SceneWidth)),
                Is.True,
                "the control: the same scene exactly within the budget still answers"
            );
            Assert.That(
                HitTestSceneCenter(Device3DExtentBudget.Unreported),
                Is.True,
                "the control: unreported limits refuse nothing, and the allocation still decides"
            );
            Assert.That(
                RenderFrameWarning(s_sceneBounds, overRequest),
                Is.EqualTo(expected),
                "the budget still refuses the frame with the extent message"
            );
            Assert.That(
                RenderFrameWarning(s_sceneBounds, withinRequest),
                Is.Not.EqualTo(expected),
                "the control: within the budget the frame reaches execution instead of the extent refusal"
            );
        });
    }

    [Test]
    public void Recording_OverTheDeviceAttachmentBudget_RecordsThePlaceholderBounds()
    {
        RenderNodeRenderRequest overRequest = CreateRequest(Budget(attachment: SceneWidth / 2), s_sceneBounds);
        RenderNodeRenderRequest withinRequest = CreateRequest(Budget(attachment: SceneWidth), s_sceneBounds);
        using RenderNodeMeasurementProbe over = MeasureScene(s_sceneBounds, overRequest);
        using RenderNodeMeasurementProbe within = MeasureScene(s_sceneBounds, withinRequest);
        string expected = string.Format(
            MessageStrings.Scene3DExtentLimitExceeded,
            SceneWidth,
            SceneHeight,
            SceneWidth / 2
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                over.Measurement.HasFragments,
                Is.True,
                "the preview placeholder records a fragment over the refused scene"
            );
            Assert.That(over.Measurement.OutputBounds, Is.EqualTo(s_sceneBounds));
            Assert.That(
                within.Measurement.HasFragments,
                Is.True,
                "the control: within the budget the scene records its value"
            );
            Assert.That(within.Measurement.OutputBounds, Is.EqualTo(s_sceneBounds));
            Assert.That(RenderFrameWarning(s_sceneBounds, overRequest), Is.EqualTo(expected));
            Assert.That(
                RenderFrameWarning(s_sceneBounds, withinRequest),
                Is.Not.EqualTo(expected),
                "the control: within the budget the frame is not refused as over the extent limit"
            );
        });
    }

    [Test]
    public void Recording_MeasuresTheBudgetInDevicePixelsAndRefusesOnlyOverTheLimit()
    {
        using RenderNodeMeasurementProbe atOne = MeasureScene(s_sceneBounds, AtScale(1f));
        using RenderNodeMeasurementProbe atTwo = MeasureScene(s_sceneBounds, AtScale(2f));
        string expected = string.Format(
            MessageStrings.Scene3DExtentLimitExceeded,
            SceneWidth * 2,
            SceneHeight * 2,
            SceneWidth
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                atOne.Measurement.HasFragments,
                Is.True,
                "4096x3072 logical units at one device pixel each fit a 4096 pixel attachment"
            );
            Assert.That(atOne.Measurement.OutputBounds, Is.EqualTo(s_sceneBounds));
            Assert.That(
                atTwo.Measurement.HasFragments,
                Is.True,
                "the preview placeholder covers the refused 8192x6144 scene"
            );
            Assert.That(atTwo.Measurement.OutputBounds, Is.EqualTo(s_sceneBounds));
            Assert.That(
                RenderFrameWarning(s_sceneBounds, AtScale(1f)),
                Is.Not.EqualTo(expected),
                "the control: at one device pixel per unit the extent limit is not reached"
            );
            Assert.That(
                RenderFrameWarning(s_sceneBounds, AtScale(2f)),
                Is.EqualTo(expected),
                "at two device pixels per unit the same scene is refused as over the limit"
            );
        });

        static RenderNodeRenderRequest AtScale(float outputScale) =>
            CreateRequest(Budget(attachment: SceneWidth), s_sceneBounds) with
            {
                OutputScale = outputScale,
                MaxWorkingScale = outputScale,
            };
    }

    [Test]
    public void Recording_ForDelivery_KeepsPublishingOverTheBudget()
    {
        RenderNodeRenderRequest request = CreateRequest(Budget(attachment: SceneWidth / 2), s_sceneBounds) with
        {
            Intent = RenderIntent.Delivery,
        };
        using RenderNodeMeasurementProbe delivery = MeasureScene(s_sceneBounds, request);

        Assert.That(
            delivery.Measurement.HasFragments,
            Is.True,
            "delivery reports a refused allocation instead of dropping it, so the value stays described"
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PreviewFrame_ReportsWhyThe3DValueWasDropped(bool supports3D)
    {
        using Scene3D.Resource scene = CreateScene(s_sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        RenderNodeRenderRequest request = CreateRequest(Budget(SceneWidth), s_sceneBounds) with
        {
            Purpose = RenderRequestPurpose.Frame,
            Supports3DRendering = supports3D,
            OutputScale = 2f,
            MaxWorkingScale = 2f,
        };
        using var renderer = new RenderNodeRenderer(node, request);
        using var target = new CpuRenderTarget(new PixelSize(128, 96));
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, 2f, 2f);

        string expected = supports3D
            ? string.Format(MessageStrings.Scene3DExtentLimitExceeded, SceneWidth * 2, SceneHeight * 2, SceneWidth)
            : MessageStrings.Scene3DBackendUnavailable;

        RenderNodeRenderRequest auxiliary = request with { Purpose = RenderRequestPurpose.Auxiliary };
        Assert.That(renderer.RenderWithDiagnostics(canvas, null, default).Warning, Is.EqualTo(expected));
        Assert.That(renderer.RenderWithDiagnostics(canvas, auxiliary, default).Warning, Is.Null);
        Assert.That(
            renderer.HitTest(s_sceneCenter),
            Is.True,
            "the preview placeholder over the refused scene answers a hit"
        );
        Assert.That(
            RenderFrameWarning(s_sceneBounds, request),
            Is.EqualTo(expected),
            "the frame request still carries the extent warning"
        );
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void PreviewFrame_DoesNotWarnWhenThe3DSceneIsCulled(bool supports3D, bool useParentClip)
    {
        Rect viewport = new(0, 0, 64, 48);
        using Scene3D.Resource scene = CreateScene(s_sceneBounds);
        using ContainerRenderNode root = useParentClip
            ? new RectClipRenderNode(new Rect(0, 0, 16, 48), ClipOperation.Intersect)
            : new ContainerRenderNode();
        var transform = new TransformRenderNode(
            Matrix.CreateTranslation(useParentClip ? 32 : 80, 0),
            TransformOperator.Prepend
        );
        transform.AddChild(new Scene3DRenderNode(scene));
        root.AddChild(transform);

        RenderNodeRenderRequest request = CreateRequest(Budget(SceneWidth / 2), viewport) with
        {
            Purpose = RenderRequestPurpose.Frame,
            Supports3DRendering = supports3D,
        };
        using var renderer = new RenderNodeRenderer(root, request);
        using var target = new CpuRenderTarget(new PixelSize(64, 48));
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview);

        Assert.That(renderer.RenderWithDiagnostics(canvas, null, default).Warning, Is.Null);
    }

    // The fixed shadow extents refuse every scene on a device too small for them, however small the scene is,
    // so a footprint check alone would leave exactly the same stale hit answer behind.
    [Test]
    public void HitTest_OnADeviceThatCannotAttachTheShadowMaps_HitsThePlaceholderForEvenATinyScene()
    {
        Device3DExtentBudget overBudget = new(ShadowMapBudget - 1, CubeFaceBudget);
        Device3DExtentBudget withinBudget = new(ShadowMapBudget, CubeFaceBudget);
        string expected = string.Format(
            MessageStrings.Scene3DExtentLimitExceeded,
            ShadowMapBudget,
            ShadowMapBudget,
            ShadowMapBudget - 1
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                HitTestTinySceneCenter(overBudget),
                Is.True,
                "the preview placeholder over the refused tiny scene answers over its bounds"
            );
            Assert.That(
                HitTestTinySceneCenter(withinBudget),
                Is.True,
                "the control: one pixel more and the same tiny scene is drawn, so it answers"
            );
            Assert.That(
                RenderFrameWarning(s_tinySceneBounds, CreateRequest(overBudget, s_tinySceneBounds)),
                Is.EqualTo(expected),
                "the shadow maps every scene allocates still refuse the frame"
            );
            Assert.That(
                RenderFrameWarning(s_tinySceneBounds, CreateRequest(withinBudget, s_tinySceneBounds)),
                Is.Not.EqualTo(expected),
                "the control: within the shadow budget the extent limit is not reached"
            );
        });
    }

    [Test]
    public void HitTest_OnADeviceThatCannotBuildTheShadowCube_HitsThePlaceholderForEvenATinyScene()
    {
        Device3DExtentBudget overBudget = new(ShadowMapBudget, CubeFaceBudget - 1);
        Device3DExtentBudget withinBudget = new(ShadowMapBudget, CubeFaceBudget);
        int cubeLimit = Math.Min(CubeFaceBudget - 1, ShadowMapBudget);
        string expected = string.Format(
            MessageStrings.Scene3DExtentLimitExceeded,
            CubeFaceBudget,
            CubeFaceBudget,
            cubeLimit
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                HitTestTinySceneCenter(overBudget),
                Is.True,
                "the preview placeholder over the refused tiny scene answers over its bounds"
            );
            Assert.That(
                HitTestTinySceneCenter(withinBudget),
                Is.True,
                "the control: one pixel more and the same tiny scene is drawn, so it answers"
            );
            Assert.That(
                RenderFrameWarning(s_tinySceneBounds, CreateRequest(overBudget, s_tinySceneBounds)),
                Is.EqualTo(expected),
                "the shadow cube faces still refuse the frame"
            );
            Assert.That(
                RenderFrameWarning(s_tinySceneBounds, CreateRequest(withinBudget, s_tinySceneBounds)),
                Is.Not.EqualTo(expected),
                "the control: within the cube face budget the extent limit is not reached"
            );
        });
    }

    [Test]
    public void HitTest_UnderADeviceThatCannotAttachTheScene_HitsThePlaceholder()
    {
        // The production path: no request value is stated, so the renderer predicts the budget from the
        // process-wide graphics state.
        bool overTheLimit = HitTestSceneCenterUnder(CreateDevice(attachment: SceneWidth / 2));
        bool withinTheLimit = HitTestSceneCenterUnder(CreateDevice(attachment: SceneWidth));
        string expected = string.Format(
            MessageStrings.Scene3DExtentLimitExceeded,
            SceneWidth,
            SceneHeight,
            SceneWidth / 2
        );
        RenderNodeRenderRequest overRequest = CreateRequest(Budget(attachment: SceneWidth / 2), s_sceneBounds);
        RenderNodeRenderRequest withinRequest = CreateRequest(Budget(attachment: SceneWidth), s_sceneBounds);

        Assert.Multiple(() =>
        {
            Assert.That(
                overTheLimit,
                Is.True,
                "an installed device that cannot attach the scene's surface previews a placeholder that answers"
            );
            Assert.That(withinTheLimit, Is.True, "the control: a device that can attach it draws it, so it answers");
            Assert.That(
                RenderFrameWarning(s_sceneBounds, overRequest),
                Is.EqualTo(expected),
                "an installed device that cannot attach the scene's surface still refuses the frame"
            );
            Assert.That(
                RenderFrameWarning(s_sceneBounds, withinRequest),
                Is.Not.EqualTo(expected),
                "the control: within the device's budget the frame is not refused as over the limit"
            );
        });
    }

    // A known gap: under a fractional device-grid phase the intermediate is one pixel wider, so a scene exactly
    // at the limit records and is then refused by the pool. See Scene3DRenderNode.Process.
    [Test]
    public void ASceneExactlyAtTheDeviceLimit_IsAKnownGap()
    {
        var bounds = new Rect(0, 0, 4096, 4096);
        (int width, int height) = Scene3DRenderNode.ResolveDeviceFootprint(bounds, 1f);
        int budget = width;
        var fractionalPhase = new Vector(0.5f, 0.5f);

        PixelRect integralPhase = PixelRect.FromRect(bounds, 1f);
        PixelRect shifted = PixelRect.FromRect(bounds.Translate(fractionalPhase), 1f);

        Assert.Multiple(() =>
        {
            Assert.That(
                Renderer3D.FindExceededExtentLimit(new Device3DExtentBudget(budget, CubeFaceBudget), width, height),
                Is.Null,
                "the 3D surface fits exactly, so the scene records"
            );
            Assert.That(
                BufferDimensionBudget.Named(budget).Fits(integralPhase.Size),
                Is.True,
                "on an integral phase the intermediate fits too, and the scene renders"
            );
            Assert.That(
                (shifted.Width, shifted.Height),
                Is.EqualTo((width + 1, height + 1)),
                "a fractional phase covers one more device pixel on each axis"
            );
            Assert.That(
                BufferDimensionBudget.Named(budget).Fits(shifted.Size),
                Is.False,
                "which the pool refuses, dropping the preview value while the hit answer stays behind"
            );
        });
    }

    [Test]
    public void TheDeviceFootprint_IsTheOneTheAllocationAsksFor()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Scene3DRenderNode.ResolveDeviceFootprint(s_tinySceneBounds, 1f), Is.EqualTo((64, 48)));
            Assert.That(Scene3DRenderNode.ResolveDeviceFootprint(s_tinySceneBounds, 2f), Is.EqualTo((128, 96)));
            Assert.That(Scene3DRenderNode.ResolveDeviceFootprint(s_tinySceneBounds, 0.5f), Is.EqualTo((32, 24)));
            Assert.That(
                Scene3DRenderNode.ResolveDeviceFootprint(new Rect(0, 0, 10.2f, 10.8f), 1f),
                Is.EqualTo((11, 11)),
                "a fractional extent rounds up, because the allocation asks for whole pixels"
            );
            Assert.That(
                Scene3DRenderNode.ResolveDeviceFootprint(new Rect(0, 0, 1e30f, 1e30f), 1e10f),
                Is.EqualTo((int.MaxValue, int.MaxValue)),
                "an extent past int range saturates rather than wrapping to one the device would accept"
            );
        });
    }

    private static bool HitTestSceneCenterUnder(IGraphicsContext device)
    {
        InstalledGraphics previous = GraphicsContextFactory.ExchangeInstalledGraphics(
            new InstalledGraphics(device, null, null, FailedToInitialize: false)
        );
        try
        {
            return HitTestSceneCenter(budget: null);
        }
        finally
        {
            GraphicsContextFactory.ExchangeInstalledGraphics(previous);
        }
    }

    private static IGraphicsContext CreateDevice(int attachment)
    {
        var device = new Mock<IGraphicsContext>();
        device.SetupGet(static c => c.Supports3DRendering).Returns(true);
        device.SetupGet(c => c.MaxAttachmentDimension).Returns(attachment);
        device.SetupGet(static c => c.MaxCubeFaceDimension).Returns(CubeFaceBudget);
        return device.Object;
    }

    private static bool HitTestSceneCenter(Device3DExtentBudget? budget) =>
        HitTest(s_sceneBounds, s_sceneCenter, budget);

    private static bool HitTestTinySceneCenter(Device3DExtentBudget budget) =>
        HitTest(s_tinySceneBounds, new Point(32, 24), budget);

    private static bool HitTest(Rect sceneBounds, Point point, Device3DExtentBudget? budget)
    {
        using var scene = CreateScene(sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        using var renderer = new RenderNodeRenderer(node, CreateRequest(budget, sceneBounds));
        return renderer.HitTest(point);
    }

    private static string? RenderFrameWarning(Rect sceneBounds, RenderNodeRenderRequest request)
    {
        // With no shared context, a request that passes the budget fails fast in execution instead of
        // allocating 3D, while a request refused by the budget still carries the extent warning.
        InstalledGraphics previous = GraphicsContextFactory.ExchangeInstalledGraphics(
            new InstalledGraphics(null, null, null, FailedToInitialize: false)
        );
        try
        {
            using Scene3D.Resource scene = CreateScene(sceneBounds);
            using var node = new Scene3DRenderNode(scene);
            using var renderer = new RenderNodeRenderer(node, request with { Purpose = RenderRequestPurpose.Frame });
            using var target = new CpuRenderTarget(new PixelSize(64, 48));
            float density =
                request.OutputScale is > 0 and var outputScale && float.IsFinite(outputScale) ? outputScale : 1f;
            float maxWorkingScale =
                float.IsFinite(request.MaxWorkingScale) && request.MaxWorkingScale > 0
                    ? request.MaxWorkingScale
                    : float.PositiveInfinity;
            using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, density, maxWorkingScale);
            return renderer.RenderWithDiagnostics(canvas, null, default).Warning;
        }
        finally
        {
            GraphicsContextFactory.ExchangeInstalledGraphics(previous);
        }
    }

    private static RenderNodeMeasurementProbe MeasureScene(Rect sceneBounds, RenderNodeRenderRequest request)
    {
        Scene3D.Resource scene = CreateScene(sceneBounds);
        var node = new Scene3DRenderNode(scene);
        var renderer = new RenderNodeRenderer(node, request);
        return new RenderNodeMeasurementProbe(scene, node, renderer, renderer.Measure());
    }

    // States the backend so these tests pin the extent budget rather than whether this process has one.
    private static RenderNodeRenderRequest CreateRequest(Device3DExtentBudget? budget, Rect targetDomain) =>
        Scene3DRenderNodeTestScenes.CreateRequest(targetDomain, supports3DRendering: true, budget);

    // A device large enough for the fixed shadow extents, so a scene-sized refusal is about the scene.
    private static Device3DExtentBudget Budget(int attachment) => new(attachment, CubeFaceBudget);
}
