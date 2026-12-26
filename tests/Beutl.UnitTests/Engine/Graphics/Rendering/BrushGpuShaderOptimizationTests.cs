using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[NonParallelizable]
[TestFixture]
public sealed class BrushGpuShaderOptimizationTests
{
    private static readonly PixelSize s_size = new(128, 128);
    private static readonly Rect s_bounds = new(0, 0, 128, 128);

    [Test]
    public void DrawableBrush_DirectFullFill_RendersOnGpuWithoutFlushesOrRedundantIntermediate()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            using DrawableBrush.Resource brush = CreateColorDrawableBrush(Colors.Coral, 128, 128, Stretch.Fill, TileMode.None);
            using var node = new RectangleRenderNode(s_bounds, brush, null);
            using var renderer = CreateRenderer(node);
            using RenderTarget destination = RenderTarget.Create(s_size.Width, s_size.Height)
                ?? throw new InvalidOperationException("Could not create GPU destination target.");

            // Warm up pool
            RenderAndSync(renderer, destination);
            RenderTargetPoolStatistics afterWarmup = renderer.TargetPoolStatistics;

            var observedFlushes = new List<ImmediateCanvasFlushKind>();
            using (ImmediateCanvas.ObserveFlushes(observedFlushes.Add))
            {
                using var canvas = ImmediateCanvas.CreateExecutorManaged(
                    destination, 1f, 1f, s_bounds.Size, RenderIntent.Preview);
                canvas.Clear();
                renderer.Render(canvas);
                canvas.CloseWithoutFlush();
            }

            // Before syncing, the retained GPU brush lease is deferred in GpuResourceReclaimQueue.
            Assert.That(observedFlushes, Is.Empty,
                "GPU DrawableBrush rendering must not trigger synchronous flushes or submits during execution.");

            using Bitmap snapshot = destination.Snapshot();
            RenderTargetPoolStatistics afterSteadyFrame = renderer.TargetPoolStatistics;

            Assert.Multiple(() =>
            {
                AssertPixelColor(snapshot, 64, 64, Colors.Coral);
                Assert.That(afterSteadyFrame.Creates, Is.EqualTo(afterWarmup.Creates),
                    "Steady-state frames must reuse pooled GPU targets without reallocating.");
                Assert.That(afterSteadyFrame.LeasedTargets, Is.Zero,
                    "Snapshot sync must drain deferred GPU brush leases back into the pool.");
            });
        });
    }

    [Test]
    public void ImageBrush_CroppedTiled_ReusesPooledGpuIntermediateWithoutFlushes()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            Uri imageUri = CreateQuadrantImageUri(64);
            using ImageBrush.Resource gpuBrush = CreateCroppedTiledImageBrush(imageUri);
            using ImageBrush.Resource cpuBrush = CreateCroppedTiledImageBrush(imageUri);
            using var gpuNode = new RectangleRenderNode(s_bounds, gpuBrush, null);
            using var cpuNode = new RectangleRenderNode(s_bounds, cpuBrush, null);
            using var gpuRenderer = CreateRenderer(gpuNode);
            using var cpuRenderer = CreateRenderer(cpuNode, new CpuRenderTargetFactory());
            using RenderTarget destination = RenderTarget.Create(s_size.Width, s_size.Height)
                ?? throw new InvalidOperationException("Could not create GPU destination target.");

            RenderAndSync(gpuRenderer, destination);
            RenderTargetPoolStatistics afterWarmup = gpuRenderer.TargetPoolStatistics;

            var observedFlushes = new List<ImmediateCanvasFlushKind>();
            for (int frame = 0; frame < 3; frame++)
            {
                using (ImmediateCanvas.ObserveFlushes(observedFlushes.Add))
                {
                    using var canvas = ImmediateCanvas.CreateExecutorManaged(
                        destination, 1f, 1f, s_bounds.Size, RenderIntent.Preview);
                    canvas.Clear();
                    gpuRenderer.Render(canvas);
                    canvas.CloseWithoutFlush();
                }

                FlushAndDrain(destination);
            }

            RenderTargetPoolStatistics afterSteady = gpuRenderer.TargetPoolStatistics;
            using Bitmap gpuBitmap = destination.Snapshot();
            using RenderNodeRasterization cpuRaster = cpuRenderer.Rasterize();
            double ssim = ImageMetrics.Ssim(cpuRaster.Bitmap!, gpuBitmap);

            Assert.Multiple(() =>
            {
                Assert.That(observedFlushes, Is.Empty,
                    "Cropped/tiled ImageBrush intermediate must stay on GPU without flushes during Render.");
                Assert.That(afterSteady.Creates, Is.EqualTo(afterWarmup.Creates),
                    "Retained pooled tile intermediates must be reused across frames rather than disposed.");
                Assert.That(afterSteady.Reuses, Is.GreaterThanOrEqualTo(afterWarmup.Reuses + 3),
                    "Each warm frame must reuse the retained tile intermediate slot.");
                Assert.That(afterSteady.LeasedTargets, Is.Zero);
                Assert.That(ssim, Is.GreaterThan(GoldenThresholds.ExactSsimMin),
                    $"GPU cropped/tiled ImageBrush diverged from CPU reference: SSIM={ssim:F4}");
            });
        });
    }

    [TestCase(TileMode.None, Stretch.Fill, AlignmentX.Center, AlignmentY.Center, false)]
    [TestCase(TileMode.None, Stretch.Uniform, AlignmentX.Left, AlignmentY.Top, false)]
    [TestCase(TileMode.None, Stretch.Uniform, AlignmentX.Right, AlignmentY.Bottom, false)]
    [TestCase(TileMode.None, Stretch.UniformToFill, AlignmentX.Center, AlignmentY.Center, false)]
    [TestCase(TileMode.None, Stretch.None, AlignmentX.Center, AlignmentY.Center, false)]
    [TestCase(TileMode.Tile, Stretch.Fill, AlignmentX.Center, AlignmentY.Center, false)]
    [TestCase(TileMode.FlipX, Stretch.Fill, AlignmentX.Center, AlignmentY.Center, false)]
    [TestCase(TileMode.FlipY, Stretch.Uniform, AlignmentX.Center, AlignmentY.Center, false)]
    [TestCase(TileMode.FlipXY, Stretch.Fill, AlignmentX.Left, AlignmentY.Top, true)]
    [TestCase(TileMode.Tile, Stretch.Uniform, AlignmentX.Right, AlignmentY.Bottom, true)]
    public void DrawableBrush_TilingAlignmentStretchAndCrop_MatchesCpuReferenceWithoutFlushes(
        TileMode tileMode,
        Stretch stretch,
        AlignmentX alignmentX,
        AlignmentY alignmentY,
        bool cropped)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            using DrawableBrush.Resource gpuBrush = CreateAsymmetricDrawableBrush(
                tileMode, stretch, alignmentX, alignmentY, cropped);
            using DrawableBrush.Resource cpuBrush = CreateAsymmetricDrawableBrush(
                tileMode, stretch, alignmentX, alignmentY, cropped);
            using var gpuNode = new RectangleRenderNode(s_bounds, gpuBrush, null);
            using var cpuNode = new RectangleRenderNode(s_bounds, cpuBrush, null);
            using var gpuRenderer = CreateRenderer(gpuNode);
            using var cpuRenderer = CreateRenderer(cpuNode, new CpuRenderTargetFactory());
            using RenderTarget destination = RenderTarget.Create(s_size.Width, s_size.Height)
                ?? throw new InvalidOperationException("Could not create GPU destination target.");

            var observedFlushes = new List<ImmediateCanvasFlushKind>();
            using (ImmediateCanvas.ObserveFlushes(observedFlushes.Add))
            {
                using var canvas = ImmediateCanvas.CreateExecutorManaged(
                    destination, 1f, 1f, s_bounds.Size, RenderIntent.Preview);
                canvas.Clear();
                gpuRenderer.Render(canvas);
                canvas.CloseWithoutFlush();
            }

            using Bitmap gpuBitmap = destination.Snapshot();
            using RenderNodeRasterization cpuRaster = cpuRenderer.Rasterize();
            double ssim = ImageMetrics.Ssim(cpuRaster.Bitmap!, gpuBitmap);
            double mae = ImageMetrics.MeanAbsoluteError(cpuRaster.Bitmap!, gpuBitmap);

            Assert.Multiple(() =>
            {
                Assert.That(observedFlushes, Is.Empty,
                    $"DrawableBrush ({tileMode}, {stretch}, {alignmentX}, {alignmentY}, cropped={cropped}) triggered flushes.");
                Assert.That(gpuRenderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
                Assert.That(ssim, Is.GreaterThan(GoldenThresholds.ExactSsimMin),
                    $"GPU output diverged from CPU reference: SSIM={ssim:F4} MAE={mae:F4}");
            });
        });
    }

    [Test]
    public void DrawableBrush_LetterboxedAndUpscaledAtDensity2_DoesNotBleedPastItsEdge()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            // 64x32 becomes 96x48 in the middle of a 96x96 square.
            var bounds = new Rect(0, 0, 96, 96);
            using DrawableBrush.Resource gpuBrush = CreateColorDrawableBrush(Colors.White, 64, 32, Stretch.Uniform, TileMode.None);
            using DrawableBrush.Resource cpuBrush = CreateColorDrawableBrush(Colors.White, 64, 32, Stretch.Uniform, TileMode.None);
            using var gpuNode = new RectangleRenderNode(bounds, gpuBrush, null);
            using var cpuNode = new RectangleRenderNode(bounds, cpuBrush, null);
            using var gpuRenderer = CreateRenderer(gpuNode, domain: bounds, density: 2f);
            using var cpuRenderer = CreateRenderer(cpuNode, new CpuRenderTargetFactory(), bounds, density: 2f);

            using RenderNodeRasterization gpuRaster = gpuRenderer.Rasterize();
            using RenderNodeRasterization cpuRaster = cpuRenderer.Rasterize();

            for (int y = 40; y < 56; y++)
            {
                Assert.That(ReadAlpha(gpuRaster.Bitmap!, 96, y), Is.EqualTo(ReadAlpha(cpuRaster.Bitmap!, 96, y)).Within(0.01f),
                    $"Row {y} beside the top edge of the content");
            }
        });
    }

    [Test]
    public void ImageBrush_RepeatingAtNativeSize_BlendsNeighborsAtAHalfPixelTranslation()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            var source = new ImageSource();
            source.ReadFrom(CreateImageUri(16, static (x, _) => x % 2 == 0 ? Colors.Black : Colors.White));
            var brush = new ImageBrush(source);
            brush.Stretch.Value = Stretch.Fill;
            brush.TileMode.Value = TileMode.Tile;
            brush.BitmapInterpolationMode.Value = BitmapInterpolationMode.LowQuality;
            brush.DestinationRect.Value = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute);
            using ImageBrush.Resource resource = brush.ToResource(CompositionContext.Default);
            using RenderTarget destination = RenderTarget.Create(s_size.Width, s_size.Height)
                ?? throw new InvalidOperationException("Could not create GPU destination target.");

            using (var canvas = new ImmediateCanvas(destination, RenderIntent.Preview))
            {
                canvas.Clear();
                using (canvas.PushTransform(Matrix.CreateTranslation(0.5f, 0)))
                    canvas.DrawRectangle(s_bounds, resource, null);
            }

            using Bitmap snapshot = destination.Snapshot();
            ReadOnlySpan<ushort> row = snapshot.GetRow<ushort>(64);
            for (int x = 40; x < 60; x++)
            {
                Assert.That((float)BitConverter.UInt16BitsToHalf(row[x * 4]), Is.InRange(0.1f, 0.9f),
                    $"Pixel {x} lies halfway between a black and a white column.");
            }
        });
    }

    [Test]
    public void DrawableBrush_OnACpuDestination_IsCopiedOffTheGpu()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            using DrawableBrush.Resource brush = CreateColorDrawableBrush(Colors.Coral, 128, 128, Stretch.Fill, TileMode.None);
            using var node = new RectangleRenderNode(s_bounds, brush, null);
            using var renderer = CreateRenderer(node);
            using var destination = new CpuRenderTarget(s_size);

            using (var canvas = new ImmediateCanvas(destination, RenderIntent.Preview))
            {
                canvas.Clear();
                renderer.Render(canvas);
            }

            using Bitmap snapshot = destination.Snapshot();
            AssertPixelColor(snapshot, 64, 64, Colors.Coral);
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
        });
    }

    // An extension can build a paint itself. The constructor then does not know the canvas, which may be a CPU one.
    [TestCase(false)]
    [TestCase(true)]
    public void PublicBrushConstructor_WithAGpuImage_PaintsACpuCanvas(bool cropped)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            var bounds = new Rect(0, 0, 64, 64);
            using RenderTarget content = RenderTarget.Create(64, 64)
                ?? throw new InvalidOperationException("Could not create GPU content target.");
            using (var canvas = new ImmediateCanvas(content, RenderIntent.Preview))
                canvas.Clear(Colors.Coral);

            var brush = new DrawableBrush(new RectShape());
            brush.Stretch.Value = Stretch.Fill;
            if (cropped)
                brush.SourceRect.Value = new RelativeRect(0.25f, 0.25f, 0.5f, 0.5f, RelativeUnit.Relative);
            using DrawableBrush.Resource resource = brush.ToResource(CompositionContext.Default);
            bool textureBacked = false;
            using var destination = new CpuRenderTarget(64, 64);
            using var paint = new SKPaint();

            new BrushConstructor(bounds, resource, BlendMode.SrcOver, RenderIntent.Preview, (_, _, _) =>
            {
                SKImage image = content.Value.Snapshot();
                textureBacked = image.IsTextureBacked;
                return new MaterializedDrawableBrush(image, bounds);
            }).ConfigurePaint(paint);
            destination.Value.Canvas.DrawRect(bounds.ToSKRect(), paint);

            using Bitmap snapshot = destination.Snapshot();
            Assert.That(textureBacked, Is.True, "Otherwise this does not test the copy.");
            AssertPixelColor(snapshot, 32, 32, Colors.Coral);
        });
    }

    [Test]
    public void TwoSameSizedDrawableBrushesInOneFrame_DoNotOverwriteEachOther()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            using DrawableBrush.Resource redBrush = CreateColorDrawableBrush(Colors.Red, 64, 128, Stretch.Fill, TileMode.None);
            using DrawableBrush.Resource blueBrush = CreateColorDrawableBrush(Colors.Blue, 64, 128, Stretch.Fill, TileMode.None);
            using var root = new ContainerRenderNode();
            root.AddChild(new RectangleRenderNode(new Rect(0, 0, 64, 128), redBrush, null));
            root.AddChild(new RectangleRenderNode(new Rect(64, 0, 64, 128), blueBrush, null));
            using var renderer = CreateRenderer(root);
            using RenderTarget destination = RenderTarget.Create(s_size.Width, s_size.Height)
                ?? throw new InvalidOperationException("Could not create GPU destination target.");

            var observedFlushes = new List<ImmediateCanvasFlushKind>();
            using (ImmediateCanvas.ObserveFlushes(observedFlushes.Add))
            {
                using var canvas = ImmediateCanvas.CreateExecutorManaged(
                    destination, 1f, 1f, s_bounds.Size, RenderIntent.Preview);
                canvas.Clear();
                renderer.Render(canvas);
                canvas.CloseWithoutFlush();
            }

            using Bitmap snapshot = destination.Snapshot();
            Assert.Multiple(() =>
            {
                Assert.That(observedFlushes, Is.Empty);
                AssertPixelColor(snapshot, 32, 64, Colors.Red);
                AssertPixelColor(snapshot, 96, 64, Colors.Blue);
                Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            });
        });
    }

    [Test]
    public void BackToBackUnflushedRenders_KeepFirstFrameBrushTextureProtectedUntilFlush()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            using DrawableBrush.Resource redBrush = CreateColorDrawableBrush(Colors.Red, 64, 64, Stretch.Fill, TileMode.None);
            using DrawableBrush.Resource blueBrush = CreateColorDrawableBrush(Colors.Blue, 64, 64, Stretch.Fill, TileMode.None);
            using var firstNode = new RectangleRenderNode(new Rect(0, 0, 64, 64), redBrush, null);
            using var secondNode = new RectangleRenderNode(new Rect(64, 0, 64, 64), blueBrush, null);
            using var firstRenderer = CreateRenderer(firstNode);
            using var secondRenderer = CreateRenderer(secondNode);
            using RenderTarget destination = RenderTarget.Create(s_size.Width, s_size.Height)
                ?? throw new InvalidOperationException("Could not create GPU destination target.");

            using (var canvas = ImmediateCanvas.CreateExecutorManaged(
                destination, 1f, 1f, s_bounds.Size, RenderIntent.Preview))
            {
                canvas.Clear();
                firstRenderer.Render(canvas);
                secondRenderer.Render(canvas);
                canvas.CloseWithoutFlush();
            }

            using Bitmap snapshot = destination.Snapshot();
            Assert.Multiple(() =>
            {
                AssertPixelColor(snapshot, 32, 32, Colors.Red);
                AssertPixelColor(snapshot, 96, 32, Colors.Blue);
                Assert.That(firstRenderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
                Assert.That(secondRenderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            });
        });
    }

    [Test]
    public void DrawableBrushOpacityMaskAndNestedDrawableBrush_RenderCorrectlyOnGpu()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();

            // Inner DrawableBrush inside an outer DrawableBrush
            var innerRect = new RectShape();
            innerRect.Width.Value = 64;
            innerRect.Height.Value = 64;
            innerRect.Fill.Value = Brushes.Lime;

            var innerBrush = new DrawableBrush(innerRect);
            innerBrush.Stretch.Value = Stretch.Fill;

            var outerRect = new RectShape();
            outerRect.Width.Value = 128;
            outerRect.Height.Value = 128;
            outerRect.Fill.Value = innerBrush;

            var outerBrush = new DrawableBrush(outerRect);
            outerBrush.Stretch.Value = Stretch.Fill;

            var maskShape = new EllipseShape();
            maskShape.Width.Value = 128;
            maskShape.Height.Value = 128;
            maskShape.Fill.Value = Brushes.White;
            var maskBrush = new DrawableBrush(maskShape);
            maskBrush.Stretch.Value = Stretch.Fill;

            using DrawableBrush.Resource outerBrushResource = outerBrush.ToResource(CompositionContext.Default);
            using DrawableBrush.Resource maskBrushResource = maskBrush.ToResource(CompositionContext.Default);

            using var maskNode = new OpacityMaskRenderNode(maskBrushResource, s_bounds, invert: false);
            maskNode.AddChild(new RectangleRenderNode(s_bounds, outerBrushResource, null));

            using var renderer = CreateRenderer(maskNode);
            using RenderTarget destination = RenderTarget.Create(s_size.Width, s_size.Height)
                ?? throw new InvalidOperationException("Could not create GPU destination target.");

            var observedFlushes = new List<ImmediateCanvasFlushKind>();
            using (ImmediateCanvas.ObserveFlushes(observedFlushes.Add))
            {
                using var canvas = ImmediateCanvas.CreateExecutorManaged(
                    destination, 1f, 1f, s_bounds.Size, RenderIntent.Preview);
                canvas.Clear();
                renderer.Render(canvas);
                canvas.CloseWithoutFlush();
            }

            using Bitmap snapshot = destination.Snapshot();
            Assert.Multiple(() =>
            {
                Assert.That(observedFlushes, Is.Empty);
                AssertPixelColor(snapshot, 64, 64, Colors.Lime);
                AssertPixelAlpha(snapshot, 2, 2, 0f);
                Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            });
        });
    }

    [Test]
    public void Rasterize_ReleasesRetainedGpuBrushLeasesImmediatelyAfterSnapshotSync()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            using DrawableBrush.Resource brush = CreateColorDrawableBrush(Colors.DeepSkyBlue, 128, 128, Stretch.Fill, TileMode.None);
            using var node = new RectangleRenderNode(s_bounds, brush, null);
            using var renderer = CreateRenderer(node);

            using (RenderNodeRasterization warmup = renderer.Rasterize())
            {
                Assert.That(warmup.Bitmap, Is.Not.Null);
            }

            RenderTargetPoolStatistics afterWarmup = renderer.TargetPoolStatistics;
            var observedFlushes = new List<ImmediateCanvasFlushKind>();
            using (ImmediateCanvas.ObserveFlushes(observedFlushes.Add))
            using (RenderNodeRasterization raster = renderer.Rasterize())
            {
                AssertPixelColor(raster.Bitmap!, 64, 64, Colors.DeepSkyBlue);
            }

            RenderTargetPoolStatistics afterSecond = renderer.TargetPoolStatistics;
            Assert.Multiple(() =>
            {
                Assert.That(observedFlushes, Has.Count.EqualTo(1),
                    "Rasterize should flush only once for the final output Snapshot().");
                Assert.That(afterSecond.LeasedTargets, Is.Zero,
                    "Retained GPU brush leases must return to the pool immediately once Rasterize syncs.");
                Assert.That(afterSecond.Creates, Is.EqualTo(afterWarmup.Creates));
            });
        });
    }

    [Test]
    public void DisposingRendererBeforeGpuFlush_CompletesSafelyWithoutUseAfterFree()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            using DrawableBrush.Resource brush = CreateColorDrawableBrush(Colors.Gold, 128, 128, Stretch.Fill, TileMode.None);
            using var node = new RectangleRenderNode(s_bounds, brush, null);
            using RenderTarget destination = RenderTarget.Create(s_size.Width, s_size.Height)
                ?? throw new InvalidOperationException("Could not create GPU destination target.");

            using (var renderer = CreateRenderer(node))
            {
                using var canvas = ImmediateCanvas.CreateExecutorManaged(
                    destination, 1f, 1f, s_bounds.Size, RenderIntent.Preview);
                canvas.Clear();
                renderer.Render(canvas);
                canvas.CloseWithoutFlush();
            }

            // Renderer and its pool are now disposed while destination still holds unflushed GPU draws.
            using Bitmap snapshot = destination.Snapshot();
            GpuResourceReclaimQueue.FlushAndDrain();

            AssertPixelColor(snapshot, 64, 64, Colors.Gold);
        });
    }

    private static RenderNodeRenderer CreateRenderer(
        RenderNode root, IRenderTargetFactory? factory = null, Rect? domain = null, float density = 1f)
        => new(
            root,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = domain ?? s_bounds,
                OutputScale = density,
                MaxWorkingScale = density,
                CacheOptions = RenderCacheOptions.Disabled,
                Purpose = RenderRequestPurpose.Frame,
            },
            factory);

    private static void RenderAndSync(RenderNodeRenderer renderer, RenderTarget destination)
    {
        using var canvas = ImmediateCanvas.CreateExecutorManaged(
            destination, 1f, 1f, s_bounds.Size, RenderIntent.Preview);
        canvas.Clear();
        renderer.Render(canvas);
        canvas.CloseWithoutFlush();
        FlushAndDrain(destination);
    }

    private static void FlushAndDrain(RenderTarget destination)
    {
        if (destination.RawValue.Context is GRContext gpuContext)
            gpuContext.Flush(true, true);
        GpuResourceReclaimQueue.DrainAfterContextSync();
    }

    private static DrawableBrush.Resource CreateColorDrawableBrush(
        Color color,
        float width,
        float height,
        Stretch stretch,
        TileMode tileMode)
    {
        var rect = new RectShape();
        rect.Width.Value = width;
        rect.Height.Value = height;
        rect.Fill.Value = new SolidColorBrush(color);

        var brush = new DrawableBrush(rect);
        brush.Stretch.Value = stretch;
        brush.TileMode.Value = tileMode;
        brush.DestinationRect.Value = RelativeRect.Fill;
        return brush.ToResource(CompositionContext.Default);
    }

    private static DrawableBrush.Resource CreateAsymmetricDrawableBrush(
        TileMode tileMode,
        Stretch stretch,
        AlignmentX alignmentX,
        AlignmentY alignmentY,
        bool cropped)
    {
        var group = new DrawableGroup();

        var topLeft = new RectShape();
        topLeft.Width.Value = 32;
        topLeft.Height.Value = 24;
        topLeft.Fill.Value = Brushes.Red;

        var bottomRight = new EllipseShape();
        bottomRight.Width.Value = 32;
        bottomRight.Height.Value = 24;
        bottomRight.Fill.Value = Brushes.DodgerBlue;
        bottomRight.Transform.Value = new Beutl.Graphics.Transformation.TranslateTransform(32, 24);

        group.Children.Add(topLeft);
        group.Children.Add(bottomRight);

        var brush = new DrawableBrush(group);
        brush.TileMode.Value = tileMode;
        brush.Stretch.Value = stretch;
        brush.AlignmentX.Value = alignmentX;
        brush.AlignmentY.Value = alignmentY;
        brush.DestinationRect.Value = tileMode == TileMode.None
            ? RelativeRect.Fill
            : new RelativeRect(0.05f, 0.1f, 0.5f, 0.5f, RelativeUnit.Relative);
        if (cropped)
            brush.SourceRect.Value = new RelativeRect(0.15f, 0.15f, 0.7f, 0.7f, RelativeUnit.Relative);

        return brush.ToResource(CompositionContext.Default);
    }

    private static ImageBrush.Resource CreateCroppedTiledImageBrush(Uri imageUri)
    {
        var source = new ImageSource();
        source.ReadFrom(imageUri);
        var brush = new ImageBrush(source);
        brush.Stretch.Value = Stretch.Fill;
        brush.TileMode.Value = TileMode.Tile;
        brush.SourceRect.Value = new RelativeRect(0.1f, 0.1f, 0.8f, 0.8f, RelativeUnit.Relative);
        brush.DestinationRect.Value = new RelativeRect(0, 0, 0.5f, 0.5f, RelativeUnit.Relative);
        return brush.ToResource(CompositionContext.Default);
    }

    private static Uri CreateQuadrantImageUri(int size)
    {
        int half = size / 2;
        return CreateImageUri(size, (x, y) => (x < half, y < half) switch
        {
            (true, true) => Colors.Red,
            (false, true) => Colors.Lime,
            (true, false) => Colors.Blue,
            (false, false) => Colors.White,
        });
    }

    private static Uri CreateImageUri(int size, Func<int, int, Color> getColor)
    {
        using var bitmap = new Bitmap(size, size);
        Span<Bgra8888> px = bitmap.GetPixelSpan<Bgra8888>();
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                Color c = getColor(x, y);
                px[(y * size) + x] = new Bgra8888(c.R, c.G, c.B, c.A);
            }
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, EncodedImageFormat.Png);
        return UriHelper.CreateBase64DataUri("image/png", stream.ToArray());
    }

    private static void AssertPixelColor(Bitmap bitmap, int x, int y, Color expected)
    {
        ReadOnlySpan<ushort> row = bitmap.GetRow<ushort>(y);
        float r = (float)BitConverter.UInt16BitsToHalf(row[x * 4]);
        float g = (float)BitConverter.UInt16BitsToHalf(row[(x * 4) + 1]);
        float b = (float)BitConverter.UInt16BitsToHalf(row[(x * 4) + 2]);
        float a = (float)BitConverter.UInt16BitsToHalf(row[(x * 4) + 3]);

        // Linear sRGB conversion for expected sRGB channel
        static float ToLinear(byte channel)
        {
            float s = channel / 255f;
            return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }

        float expectedA = expected.A / 255f;
        Assert.Multiple(() =>
        {
            Assert.That(r, Is.EqualTo(ToLinear(expected.R) * expectedA).Within(0.03f));
            Assert.That(g, Is.EqualTo(ToLinear(expected.G) * expectedA).Within(0.03f));
            Assert.That(b, Is.EqualTo(ToLinear(expected.B) * expectedA).Within(0.03f));
            Assert.That(a, Is.EqualTo(expectedA).Within(0.03f));
        });
    }

    private static void AssertPixelAlpha(Bitmap bitmap, int x, int y, float expectedAlpha)
        => Assert.That(ReadAlpha(bitmap, x, y), Is.EqualTo(expectedAlpha).Within(0.03f));

    private static float ReadAlpha(Bitmap bitmap, int x, int y)
        => (float)BitConverter.UInt16BitsToHalf(bitmap.GetRow<ushort>(y)[(x * 4) + 3]);
}
