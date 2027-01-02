using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using Beutl.UnitTests.TestInfrastructure;
using Beutl.Utilities;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

// Particles that fell out of the frame, or an object that grows past it, make the input of an effect far larger than the
// frame. An export must neither allocate all of it for a clipping nor fail over the frames that do not fit in memory (#6927).
[NonParallelizable]
[TestFixture]
public sealed class LargeEffectInputTests
{
    private static readonly PixelSize s_frame = new(160, 120);

    // The renderer's own small buffers are up to 256 pixels wide, as is the frame at the largest scale below.
    private const int MaximumExtent = 260;

    // Large enough to hold all of the content, so that the clipping gets it whole.
    private static readonly PixelSize s_whole = new(1400, 900);

    [Test]
    public void AClippingOfAPart_DrawsWhatTheClippingOfTheWholeDraws(
        [Values(0f, 30f, 30.4f, 61.5f)] float margin,
        [Values(0f, 0.3f)] float phase,
        [Values(1f, 1.5f)] float scale,
        [Values] bool chained)
    {
        // Each window shows another edge of the content, the middle of it, or only what the margins cut off.
        Point[] windows = [new(60, 40), new(620, 380), new(1180, 720), new(1180, 40), new(60, 720)];
        using Bitmap whole = Render(Create(default), s_whole, scale, []);

        foreach (Point window in windows)
        {
            var sizes = new List<PixelSize>();
            using Bitmap part = Render(Create(window), s_frame, scale, sizes);
            using Bitmap expected = Crop(whole, window, scale);

            Assert.Multiple(() =>
            {
                // Antialiased edges come out a last place apart when the content is drawn at another offset.
                Assert.That(MaxDifference(part, expected), Is.LessThan(0.002f), $"at {window}");
                Assert.That(sizes.Select(static size => Math.Max(size.Width, size.Height)),
                    Is.All.LessThanOrEqualTo(MaximumExtent), $"at {window}");
            });
        }

        RenderNode Create(Point window)
        {
            var content = new LayerRenderNode(new Rect(100 + phase, 80 + phase, 1200, 740));
            // Skia antialiases a path differently where a buffer cuts it, so the content is rectangles between pixels.
            for (int i = 0; i < 12; i++)
            {
                content.AddChild(new RectangleRenderNode(
                    new Rect(100 + phase + (i * 100), 80 + phase + (i * 60), 100.5f, 80.25f), Brushes.Resource.White, null));
                content.AddChild(new RectangleRenderNode(
                    new Rect(1200 + phase - (i * 100), 80 + phase + (i * 60), 100, 61), Brushes.Resource.Red, null));
            }

            var effects = new FilterEffectGroup();
            for (int i = 0; i < (chained ? 2 : 1); i++)
            {
                var clipping = new Clipping();
                clipping.Left.Value = margin;
                clipping.Top.Value = margin / 2;
                clipping.Right.Value = margin;
                clipping.Bottom.Value = margin + i;
                effects.Children.Add(clipping);
            }

            var root = new FilterEffectRenderNode(effects.ToResource(CompositionContext.Default));
            root.AddChild(content);
            var move = new TransformRenderNode(
                Matrix.CreateTranslation(-window.X, -window.Y), TransformOperator.Prepend);
            move.AddChild(root);
            return move;
        }
    }

    [Test]
    public void ADeliveryOverItsMemoryLimit_IsDrawnAgainWithCoarserIntermediates()
    {
        // Clipping to the content needs all of it, three times 1000 x 1000 pixels at once.
        const long limit = 12L * 1024 * 1024;
        (Bitmap bitmap, long peak) = RenderGrownShape(RenderIntent.Delivery, limit);
        using (bitmap)
        {
            Assert.Multiple(() =>
            {
                Assert.That(peak, Is.LessThanOrEqualTo(limit));
                Assert.That(ImageMetrics.ReadPixel(bitmap, 80, 60).Alpha, Is.EqualTo(1).Within(0.01));
                Assert.That(ImageMetrics.ReadPixel(bitmap, 1, 1).Alpha, Is.EqualTo(1).Within(0.01));
            });
        }
    }

    [Test]
    public void TheFramesAfterADeliveryOverItsMemoryLimit_StartAtTheDensityThatFitted()
    {
        // The first target that does not fit ends an attempt, so only the attempts that fail are told from the others.
        var shape = new RectShape
        {
            Width = { Value = 1000 },
            Height = { Value = 1000 },
            Fill = { Value = Brushes.White },
            FilterEffect = { Value = new Clipping { AutoClip = { Value = true } } },
        };
        int[] attempts = RenderThread.Dispatcher.Invoke(() =>
        {
            using var renderer = new Renderer(
                s_frame.Width, s_frame.Height, RenderIntent.Delivery, renderScale: 1, maxWorkingScale: float.PositiveInfinity,
                surface: new CpuRenderTarget(s_frame), cacheOptions: RenderCacheOptions.Disabled,
                frameTargetPoolOptions: new RenderTargetPoolOptions { MaximumLiveBytes = 12L * 1024 * 1024 });
            return new[] { 1000f, 1000f, 1001f, 100f, 1000f }.Select(size =>
            {
                shape.Width.Value = shape.Height.Value = size;
                int before = renderer.FrameAttempts;
                renderer.Render(RendererTestSupport.CreateFrame(s_frame, shape));
                return renderer.FrameAttempts - before;
            }).ToArray();
        });

        Assert.Multiple(() =>
        {
            Assert.That(attempts[0], Is.GreaterThan(1));
            Assert.That(attempts[1..4], Is.All.EqualTo(1));
            Assert.That(attempts[4], Is.EqualTo(attempts[0]), "a small frame is drawn in full, which forgets the failures");
        });
    }

    [Test]
    public void ADeliveryThatFitsAtNoDensity_StillFails()
    {
        Exception? failure = Assert.Catch(
            () => RenderGrownShape(RenderIntent.Delivery, maximumLiveBytes: 1024).Bitmap.Dispose());
        Assert.That(ExceptionHelpers.Find<RenderTargetAllocationException>(failure!), Is.Not.Null);
    }

    private static float MaxDifference(Bitmap actual, Bitmap expected)
    {
        ReadOnlySpan<Half> a = actual.GetPixelSpan<Half>();
        ReadOnlySpan<Half> b = expected.GetPixelSpan<Half>();
        Assert.That(a.Length, Is.EqualTo(b.Length));
        float maximum = 0;
        for (int i = 0; i < a.Length; i++)
            maximum = MathF.Max(maximum, MathF.Abs((float)a[i] - (float)b[i]));
        return maximum;
    }

    private static (Bitmap Bitmap, long Peak) RenderGrownShape(RenderIntent intent, long maximumLiveBytes)
    {
        var shape = new RectShape
        {
            Width = { Value = 1000 },
            Height = { Value = 1000 },
            Fill = { Value = Brushes.White },
            FilterEffect = { Value = new Clipping { AutoClip = { Value = true } } },
        };
        return RenderThread.Dispatcher.Invoke(() =>
        {
            using var renderer = new Renderer(
                s_frame.Width, s_frame.Height, intent, renderScale: 1, maxWorkingScale: float.PositiveInfinity,
                surface: new CpuRenderTarget(s_frame), cacheOptions: RenderCacheOptions.Disabled,
                frameTargetPoolOptions: new RenderTargetPoolOptions { MaximumLiveBytes = maximumLiveBytes });
            renderer.Render(RendererTestSupport.CreateFrame(s_frame, shape));
            return (renderer.Snapshot(), renderer.FrameTargetPoolStatistics.PeakLiveBytes);
        });
    }

    [Test]
    public void ClippedParticlesFarBelowTheFrame_AllocateNoMoreThanTheFrame()
    {
        var emitter = new ParticleEmitter
        {
            Lifetime = { Value = 20 },
            EndOpacityMultiplier = { Value = 1 },
            FilterEffect = { Value = new Clipping { Left = { Value = 10 }, Bottom = { Value = 10 } } },
        };
        var resource = (ParticleEmitter.Resource)emitter.ToResource(new CompositionContext(MediaTime.FromSeconds(10)));
        var root = new DrawableRenderNode(resource);
        using (var context = new GraphicsContext2D(root, s_frame.ToSize(1), outputScale: 1))
            resource.Render(context);

        var sizes = new List<PixelSize>();
        using (resource)
        using (Render(root, s_frame, 1, sizes))
        {
            Assert.That(sizes, Is.Not.Empty);
            Assert.That(sizes.Select(static size => Math.Max(size.Width, size.Height)), Is.All.LessThanOrEqualTo(MaximumExtent));
        }
    }

    [Test]
    public void ARasterCoversItsBounds_ThoughTheirEdgesRoundApart([Values(1.4f, 0.7f, 2f)] float density)
    {
        Rect raster = new PixelRect(-3001, 12007, 4003, 5009).ToRect(density);
        var rounded = new Rect(
            new Point(MathF.BitDecrement(raster.X), MathF.BitDecrement(raster.Y)),
            new Point(MathF.BitIncrement(raster.Right), MathF.BitIncrement(raster.Bottom)));

        Assert.Multiple(() =>
        {
            Assert.That(DeviceBoundsValidation.Covers(raster, rounded, density), Is.True);
            Assert.That(DeviceBoundsValidation.Covers(raster, raster.Translate(new Vector(0.5f / density, 0)), density), Is.False);
            Assert.That(DeviceBoundsValidation.Covers(raster, raster.Translate(new Vector(0, -0.5f / density)), density), Is.False);
        });
    }

    private static Bitmap Crop(Bitmap whole, Point window, float scale)
    {
        using var target = new CpuRenderTarget((int)(s_frame.Width * scale), (int)(s_frame.Height * scale));
        using (var image = SkiaSharp.SKImage.FromBitmap(whole.SKBitmap))
            target.Value.Canvas.DrawImage(image, -window.X * scale, -window.Y * scale);
        return target.Snapshot();
    }

    private static Bitmap Render(RenderNode root, PixelSize size, float scale, List<PixelSize> requestedSizes)
    {
        using RenderNode ownedRoot = root;
        using var destination = new CpuRenderTarget((int)(size.Width * scale), (int)(size.Height * scale));
        using var canvas = new ImmediateCanvas(
            destination, RenderIntent.Delivery, density: scale, logicalSize: size.ToSize(1));
        using var renderer = new RenderNodeRenderer(ownedRoot, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Delivery,
            TargetDomain = new Rect(default, size.ToSize(1)),
            OutputScale = scale,
            MaxWorkingScale = scale,
            CacheOptions = RenderCacheOptions.Disabled,
            Purpose = RenderRequestPurpose.Frame,
        }, new RecordingTargetFactory(requestedSizes));
        renderer.Render(canvas);
        return destination.Snapshot();
    }

    private sealed class RecordingTargetFactory(List<PixelSize> requestedSizes) : IRenderTargetFactory
    {
        public RenderTarget? Create(RenderTargetAllocationDescriptor allocation)
        {
            requestedSizes.Add(allocation.DeviceSize);
            return new CpuRenderTarget(allocation.DeviceSize);
        }
    }
}
