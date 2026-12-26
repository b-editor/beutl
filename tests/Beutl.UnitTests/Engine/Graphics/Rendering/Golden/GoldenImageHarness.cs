using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

// Vulkan-gated golden harness: renders drawables at a given scale for golden comparisons.
internal static class GoldenImageHarness
{
    /// <summary>
    /// Renders <paramref name="resource"/> into a <c>ceil(logicalSize × scale)</c> device surface with one
    /// root <c>CreateScale(scale)</c> CTM, exactly as <see cref="Renderer.Render"/>. <c>scale == 1</c> is byte-identical.
    /// When <paramref name="requestedRegion"/> is provided, only that logical region is requested and committed.
    /// The surface is black by default; <paramref name="clearColor"/> can select another control background.
    /// </summary>
    public static Bitmap RenderAtScale(
        Drawable.Resource resource,
        PixelSize logicalSize,
        float scale,
        Rect? requestedRegion = null,
        Color? clearColor = null,
        FusionMode fusionMode = FusionMode.Enabled,
        float? maxWorkingScale = null,
        RenderRequestPurpose purpose = RenderRequestPurpose.Auxiliary
    )
    {
        int dw = (int)MathF.Ceiling(logicalSize.Width * scale);
        int dh = (int)MathF.Ceiling(logicalSize.Height * scale);
        using RenderTarget target = RenderTarget.Create(dw, dh)
            ?? throw new InvalidOperationException("RenderTarget.Create returned null.");
        // The canvas bakes CreateScale(scale) at construction.
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, scale, logicalSize: logicalSize.ToSize(1));
        canvas.Clear(clearColor ?? Colors.Black);

        // Layout uses logical frame size; canvas base CTM maps to device surface.
        using var node = new DrawableRenderNode(resource);
        using (var ctx = new GraphicsContext2D(node, logicalSize.ToSize(1), scale))
        {
            resource.Render(ctx);
        }

        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Delivery,
                TargetDomain = new Rect(default, logicalSize.ToSize(1)),
                RequestedRegion = requestedRegion,
                OutputScale = scale,
                MaxWorkingScale = maxWorkingScale ?? float.PositiveInfinity,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                Purpose = purpose,
                FusionMode = fusionMode,
            }
        );
        renderer.Render(canvas);

        return target.Snapshot();
    }

    /// <summary>Mitchell-resamples an RgbaF16 bitmap to <paramref name="size"/>.</summary>
    public static Bitmap MitchellResampleTo(Bitmap src, PixelSize size)
    {
        var info = new SKImageInfo(
            size.Width,
            size.Height,
            SKColorType.RgbaF16,
            SKAlphaType.Premul,
            src.SKBitmap.ColorSpace
        );
        var dst = new SKBitmap(info);
        using (var canvas = new SKCanvas(dst))
        using (SKImage img = SKImage.FromBitmap(src.SKBitmap))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(
                img,
                new SKRect(0, 0, size.Width, size.Height),
                new SKSamplingOptions(SKCubicResampler.Mitchell)
            );
        }

        return new Bitmap(dst);
    }

    /// <summary>
    /// Asserts two bitmaps are exactly equal byte-for-byte, reporting how many channels of
    /// <paramref name="scenario"/> differ and by how much. <paramref name="requireVisibleContent"/> also rejects
    /// a match between two invisible renders.
    /// </summary>
    public static void AssertByteIdentical(
        Bitmap expected,
        Bitmap actual,
        string scenario = "pixel bytes",
        bool requireVisibleContent = false
    )
    {
        ReadOnlySpan<ushort> a = expected.GetPixelSpan<ushort>();
        ReadOnlySpan<ushort> b = actual.GetPixelSpan<ushort>();
        int length = Math.Min(a.Length, b.Length);
        int differing = Math.Abs(a.Length - b.Length);
        double maximum = 0;
        for (int index = 0; index < length; index++)
        {
            if (a[index] == b[index])
                continue;

            differing++;
            double left = (double)BitConverter.UInt16BitsToHalf(a[index]);
            double right = (double)BitConverter.UInt16BitsToHalf(b[index]);
            maximum = Math.Max(maximum, Math.Abs(left - right));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.Width, Is.EqualTo(expected.Width), $"{scenario}: width");
            Assert.That(actual.Height, Is.EqualTo(expected.Height), $"{scenario}: height");
            Assert.That(differing, Is.Zero, $"{scenario}: {differing} channels differ, maximum delta {maximum:F6}.");
            if (requireVisibleContent)
            {
                Assert.That(
                    ImageMetrics.HasFiniteVisibleContent(expected),
                    Is.True,
                    $"{scenario} must render finite visible content."
                );
            }
        }
    }

    /// <summary>
    /// A centred 140x90 rectangle rotated by 21 degrees, white unless <paramref name="fill"/> is given.
    /// </summary>
    public static Drawable.Resource RotatedRect(Func<FilterEffect> makeEffect, Brush? fill = null)
    {
        var shape = new RectShape();
        shape.AlignmentX.Value = AlignmentX.Center;
        shape.AlignmentY.Value = AlignmentY.Center;
        shape.TransformOrigin.Value = RelativePoint.Center;
        shape.Width.Value = 140;
        shape.Height.Value = 90;
        shape.Fill.Value = fill ?? Brushes.White;
        var rotation = new RotationTransform();
        rotation.Rotation.Value = 21f;
        shape.Transform.Value = rotation;
        shape.FilterEffect.Value = makeEffect();
        return shape.ToResource(CompositionContext.Default);
    }

    /// <summary>
    /// Asserts a reduced-scale render, upscaled back to the reference size, structurally matches the
    /// full-scale reference (SSIM ≥ <see cref="GoldenThresholds.ExactSsimMin"/>, MAE ≤ ExactMaeMax).
    /// </summary>
    public static void AssertReducedScaleExact(Bitmap fullScale, Bitmap reduced)
    {
        using Bitmap upscaled = MitchellResampleTo(reduced, new PixelSize(fullScale.Width, fullScale.Height));
        double ssim = ImageMetrics.Ssim(fullScale, upscaled);
        double mae = ImageMetrics.MeanAbsoluteError(fullScale, upscaled);
        TestContext.WriteLine($"reduced-scale SSIM={ssim:F4} MAE={mae:F4}");
        Assert.Multiple(() =>
        {
            Assert.That(ssim, Is.GreaterThanOrEqualTo(GoldenThresholds.ExactSsimMin), "SSIM");
            Assert.That(mae, Is.LessThanOrEqualTo(GoldenThresholds.ExactMaeMax), "MAE");
        });
    }
}
