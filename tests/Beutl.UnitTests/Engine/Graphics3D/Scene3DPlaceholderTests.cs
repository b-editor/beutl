using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Nodes;
using Beutl.Language;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Moq;
using SkiaSharp;
using static Beutl.UnitTests.Engine.Graphics3D.Scene3DRenderNodeTestScenes;

namespace Beutl.UnitTests.Engine.Graphics3D;

[NonParallelizable]
[TestFixture]
public sealed class Scene3DPlaceholderTests
{
    private static readonly Rect s_sceneBounds = new(0, 0, 160, 120);
    private static readonly Rect s_frameBounds = new(0, 0, 200, 150);

    [Test]
    public void UnsupportedBackend_PreviewFrame_DrawsPlaceholderInsideItsBounds()
    {
        using Scene3D.Resource scene = CreateScene(s_sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        using Bitmap bitmap = Render(node, s_frameBounds, supports3D: false);
        SKBitmap pixels = bitmap.SKBitmap;

        Assert.Multiple(() =>
        {
            Assert.That(pixels.GetPixel(1, 1).Alpha, Is.GreaterThan(0), "near top-left");
            Assert.That(pixels.GetPixel(158, 1).Alpha, Is.GreaterThan(0), "near top-right");
            Assert.That(pixels.GetPixel(1, 118).Alpha, Is.GreaterThan(0), "near bottom-left");
            Assert.That(pixels.GetPixel(158, 118).Alpha, Is.GreaterThan(0), "near bottom-right");
            Assert.That(pixels.GetPixel(80, 60).Alpha, Is.GreaterThan(0), "at the cube icon");
            Assert.That(pixels.GetPixel(180, 140).Alpha, Is.Zero, "outside the scene bounds");
            Assert.That(pixels.GetPixel(190, 10).Alpha, Is.Zero, "outside the scene bounds");
        });
    }

    [Test]
    public void OverTheDeviceLimit_PreviewFrame_DrawsPlaceholderInsideItsBounds()
    {
        using Scene3D.Resource scene = CreateScene(s_sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        using Bitmap bitmap = Render(node, s_frameBounds, supports3D: true, Budget(100));
        SKBitmap pixels = bitmap.SKBitmap;

        Assert.Multiple(() =>
        {
            Assert.That(pixels.GetPixel(1, 1).Alpha, Is.GreaterThan(0), "near top-left");
            Assert.That(pixels.GetPixel(158, 1).Alpha, Is.GreaterThan(0), "near top-right");
            Assert.That(pixels.GetPixel(1, 118).Alpha, Is.GreaterThan(0), "near bottom-left");
            Assert.That(pixels.GetPixel(158, 118).Alpha, Is.GreaterThan(0), "near bottom-right");
            Assert.That(pixels.GetPixel(80, 60).Alpha, Is.GreaterThan(0), "at the cube icon");
            Assert.That(pixels.GetPixel(180, 140).Alpha, Is.Zero, "outside the scene bounds");
            Assert.That(pixels.GetPixel(190, 10).Alpha, Is.Zero, "outside the scene bounds");
        });
    }

    [Test]
    public void OverTheDeviceLimit_AnOversizedScene_KeepsThePlaceholderWithin2048DevicePixels()
    {
        var sceneBounds = new Rect(0, 0, 8192, 8192);
        var frameBounds = new Rect(0, 0, 64, 64);
        var factory = new RecordingTargetFactory();
        using Scene3D.Resource scene = CreateScene(sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        using Bitmap bitmap = Render(node, frameBounds, supports3D: true, Budget(4096), targetFactory: factory);

        Assert.Multiple(() =>
        {
            Assert.That(bitmap.Width, Is.EqualTo(64));
            Assert.That(
                factory.Allocations,
                Has.Some.EqualTo(new PixelSize(2048, 2048)),
                "the placeholder output is allocated at the density that fits 2048 pixels"
            );
            Assert.That(
                factory.Allocations.All(size => Math.Max(size.Width, size.Height) <= 2048),
                Is.True,
                "no placeholder output may exceed 2048 device pixels on either side"
            );
            Assert.That(bitmap.SKBitmap.GetPixel(32, 32).Alpha, Is.GreaterThan(0));
        });
    }

    [Test]
    public void AVeryThinScene_DrawsThePlaceholder()
    {
        using Scene3D.Resource scene = CreateScene(new Rect(0, 0, 8192, 0.001f));
        using var node = new Scene3DRenderNode(scene);

        Assert.DoesNotThrow(() => Render(node, s_frameBounds, supports3D: false).Dispose());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Auxiliary_DrawsNothing(bool supports3D)
    {
        using Scene3D.Resource scene = CreateScene(s_sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        using Bitmap bitmap = Render(
            node,
            s_frameBounds,
            supports3D,
            supports3D ? Budget(100) : null,
            purpose: RenderRequestPurpose.Auxiliary
        );

        Assert.That(CountNonTransparentPixels(bitmap.SKBitmap), Is.Zero);
    }

    [Test]
    public void Delivery_WithoutA3DCapableBackend_ThrowsTheReasonAndDrawsNothing()
    {
        using Scene3D.Resource scene = CreateScene(s_sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        InvalidOperationException? failure = RenderDeliveryFailing(
            node,
            supports3D: false,
            budget: null,
            out Bitmap bitmap
        );
        using (bitmap)
        {
            Assert.Multiple(() =>
            {
                Assert.That(failure, Is.Not.Null);
                Assert.That(failure!.Message, Is.EqualTo(MessageStrings.Scene3DBackendUnavailable));
                Assert.That(CountNonTransparentPixels(bitmap.SKBitmap), Is.Zero);
            });
        }
    }

    [Test]
    public void Delivery_OverTheDeviceLimit_StillFailsInExecutionAsBefore()
    {
        var device = new Mock<IGraphicsContext>();
        device.SetupGet(static context => context.Supports3DRendering).Returns(true);
        device.SetupGet(static context => context.MaxAttachmentDimension).Returns(128);
        InstalledGraphics previous = GraphicsContextFactory.ExchangeInstalledGraphics(
            new InstalledGraphics(device.Object, null, null, FailedToInitialize: false)
        );
        try
        {
            using Scene3D.Resource scene = CreateScene(s_sceneBounds);
            using var node = new Scene3DRenderNode(scene);
            InvalidOperationException? failure = RenderDeliveryFailing(
                node,
                supports3D: true,
                budget: Budget(128),
                out Bitmap bitmap
            );
            using (bitmap)
            {
                string expected = string.Format(MessageStrings.Scene3DExtentLimitExceeded, 160, 120, 128);
                Assert.Multiple(() =>
                {
                    Assert.That(failure, Is.Not.Null);
                    Assert.That(
                        failure!.Message,
                        Is.EqualTo(expected),
                        "delivery still reaches the execution extent check instead of drawing a placeholder"
                    );
                    Assert.That(CountNonTransparentPixels(bitmap.SKBitmap), Is.Zero);
                });
            }
        }
        finally
        {
            GraphicsContextFactory.ExchangeInstalledGraphics(previous);
        }
    }

    [Test]
    public void ParentTranslationAndOpacity_ApplyToThePlaceholder()
    {
        var sceneBounds = new Rect(0, 0, 100, 80);
        var translation = Matrix.CreateTranslation(30, 20);
        using Bitmap full = RenderTranslated(sceneBounds, translation, 1f);
        using Bitmap half = RenderTranslated(sceneBounds, translation, 0.5f);

        SKColor fullInside = full.SKBitmap.GetPixel(90, 70);
        SKColor halfInside = half.SKBitmap.GetPixel(90, 70);
        Assert.Multiple(() =>
        {
            Assert.That(
                full.SKBitmap.GetPixel(10, 10).Alpha,
                Is.Zero,
                "the placeholder must not stay at the original position"
            );
            Assert.That(fullInside.Alpha, Is.GreaterThan(0), "inside the translated placeholder");
            Assert.That(
                halfInside.Alpha,
                Is.InRange(fullInside.Alpha / 2 - 2, fullInside.Alpha / 2 + 2),
                "50% opacity halves the placeholder's alpha"
            );
            Assert.That(half.SKBitmap.GetPixel(160, 130).Alpha, Is.Zero, "outside the translated placeholder");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BoundsAndHitTest_InPreview_AnswerWithTheSceneRectangle(bool overTheDeviceLimit)
    {
        using Scene3D.Resource scene = CreateScene(s_sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        RenderNodeRenderRequest request = CreatePlaceholderRequest(
            s_frameBounds,
            supports3D: overTheDeviceLimit,
            overTheDeviceLimit ? Budget(100) : null
        );
        using var renderer = new RenderNodeRenderer(node, request);

        RenderNodeMeasurement measurement = renderer.Measure();
        Assert.Multiple(() =>
        {
            Assert.That(measurement.HasFragments, Is.True);
            Assert.That(measurement.OutputBounds, Is.EqualTo(s_sceneBounds));
            Assert.That(renderer.HitTest(new Point(1, 1)), Is.True, "top-left inside");
            Assert.That(renderer.HitTest(new Point(80, 60)), Is.True, "center");
            Assert.That(renderer.HitTest(new Point(159, 119)), Is.True, "bottom-right inside");
            Assert.That(renderer.HitTest(new Point(170, 130)), Is.False, "outside");
        });
    }

    [Test]
    public void BoundsAndHitTest_WithoutA3DCapableBackend_InDelivery_StayEmpty()
    {
        using Scene3D.Resource scene = CreateScene(s_sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        RenderNodeRenderRequest request = CreatePlaceholderRequest(s_frameBounds, supports3D: false, budget: null) with
        {
            Intent = RenderIntent.Delivery,
        };
        using var renderer = new RenderNodeRenderer(node, request);

        RenderNodeMeasurement measurement = renderer.Measure();
        Assert.Multiple(() =>
        {
            Assert.That(measurement.HasFragments, Is.False);
            Assert.That(measurement.OutputBounds.IsEmpty, Is.True);
            Assert.That(renderer.HitTest(new Point(80, 60)), Is.False);
        });
    }

    [Test]
    public void BoundsAndHitTest_OverTheDeviceLimit_InDelivery_KeepNormalSceneMetadata()
    {
        using Scene3D.Resource scene = CreateScene(s_sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        RenderNodeRenderRequest request = CreatePlaceholderRequest(
            s_frameBounds,
            supports3D: true,
            budget: Budget(100)
        ) with
        {
            Intent = RenderIntent.Delivery,
        };
        using var renderer = new RenderNodeRenderer(node, request);

        RenderNodeMeasurement measurement = renderer.Measure();
        Assert.Multiple(() =>
        {
            Assert.That(measurement.HasFragments, Is.True);
            Assert.That(measurement.OutputBounds, Is.EqualTo(s_sceneBounds));
            Assert.That(renderer.HitTest(new Point(80, 60)), Is.True);
            Assert.That(renderer.HitTest(new Point(170, 130)), Is.False);
        });
    }

    private static Device3DExtentBudget Budget(int attachment) => new(attachment, PointShadowPass.DefaultCubeFaceSize);

    private static RenderNodeRenderRequest CreatePlaceholderRequest(
        Rect targetDomain,
        bool supports3D,
        Device3DExtentBudget? budget
    ) =>
        new()
        {
            Intent = RenderIntent.Preview,
            Purpose = RenderRequestPurpose.Frame,
            TargetDomain = targetDomain,
            CacheOptions = RenderCacheOptions.Disabled,
            Supports3DRendering = supports3D,
            Device3DExtentBudget = budget,
        };

    private static Bitmap Render(
        RenderNode root,
        Rect targetDomain,
        bool supports3D,
        Device3DExtentBudget? budget = null,
        RenderIntent intent = RenderIntent.Preview,
        RenderRequestPurpose purpose = RenderRequestPurpose.Frame,
        IRenderTargetFactory? targetFactory = null
    )
    {
        RenderNodeRenderRequest request = CreatePlaceholderRequest(targetDomain, supports3D, budget) with
        {
            Intent = intent,
            Purpose = purpose,
        };
        using var renderer = new RenderNodeRenderer(root, request, targetFactory);
        var width = (int)MathF.Ceiling(targetDomain.Width);
        var height = (int)MathF.Ceiling(targetDomain.Height);
        using var target = new CpuRenderTarget(new PixelSize(width, height));
        using (var canvas = new ImmediateCanvas(target, intent, 1f, 1f, targetDomain.Size))
        {
            renderer.RenderWithDiagnostics(canvas, null, default);
        }

        using Bitmap snapshot = target.Snapshot();
        return snapshot.Clone();
    }

    private static InvalidOperationException? RenderDeliveryFailing(
        Scene3DRenderNode node,
        bool supports3D,
        Device3DExtentBudget? budget,
        out Bitmap bitmap
    )
    {
        RenderNodeRenderRequest request = CreatePlaceholderRequest(s_frameBounds, supports3D, budget) with
        {
            Intent = RenderIntent.Delivery,
        };
        using var renderer = new RenderNodeRenderer(node, request);
        using var target = new CpuRenderTarget(new PixelSize(200, 150));
        InvalidOperationException? failure;
        using (var canvas = new ImmediateCanvas(target, RenderIntent.Delivery, 1f, 1f, s_frameBounds.Size))
        {
            failure = Assert.Throws<InvalidOperationException>(() =>
                renderer.RenderWithDiagnostics(canvas, null, default)
            );
        }

        using Bitmap snapshot = target.Snapshot();
        bitmap = snapshot.Clone();
        return failure;
    }

    private static Bitmap RenderTranslated(Rect sceneBounds, Matrix translation, float opacity)
    {
        using Scene3D.Resource scene = CreateScene(sceneBounds);
        using var node = new Scene3DRenderNode(scene);
        using var opacityNode = new OpacityRenderNode(opacity);
        opacityNode.AddChild(node);
        using var transform = new TransformRenderNode(translation, TransformOperator.Prepend);
        transform.AddChild(opacityNode);
        return Render(transform, s_frameBounds, supports3D: false);
    }

    private static int CountNonTransparentPixels(SKBitmap bitmap)
    {
        int count = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha != 0)
                    count++;
            }
        }

        return count;
    }

    private sealed class RecordingTargetFactory : IRenderTargetFactory
    {
        public List<PixelSize> Allocations { get; } = [];

        public RenderTarget? Create(RenderTargetAllocationDescriptor allocation)
        {
            Allocations.Add(allocation.DeviceSize);
            return new CpuRenderTarget(allocation.DeviceSize);
        }
    }
}
