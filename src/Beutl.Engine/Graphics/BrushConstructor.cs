using Beutl.Animation;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics;

/// <remarks>
/// <paramref name="intent"/> and <paramref name="drawableBrushMaterializer"/> are stated rather than defaulted,
/// because either one left implicit turns a failure into transparent missing pixels.
/// </remarks>
public readonly struct BrushConstructor(
    Rect bounds, Brush.Resource? brush, BlendMode blendMode, RenderIntent intent,
    DrawableBrushMaterializer? drawableBrushMaterializer, float scale = 1f,
    float maxWorkingScale = float.PositiveInfinity)
{
    private static readonly ILogger s_logger = Log.CreateLogger("BrushConstructor");
    private readonly DrawableBrushMaterializer? _drawableBrushMaterializer = drawableBrushMaterializer;
    private readonly RenderTargetLeaseSession? _renderTargetLeaseSession;
    private readonly float _svgCanvasDensity = scale;
    private readonly SKMatrix? _canvasTotalMatrix;
    private readonly GRRecordingContext? _destinationContext;

    /// <summary>
    /// Binds the constructor to the render pass's lease session so a tile-brush intermediate is allocated
    /// through the caller's <see cref="IRenderTargetFactory"/> rather than the global allocator.
    /// </summary>
    internal BrushConstructor(
        Rect bounds,
        Brush.Resource? brush,
        BlendMode blendMode,
        float scale,
        float maxWorkingScale,
        RenderIntent intent,
        DrawableBrushMaterializer? drawableBrushMaterializer,
        RenderTargetLeaseSession? renderTargetLeaseSession,
        float? svgCanvasDensity = null,
        SKMatrix? canvasTotalMatrix = null,
        GRRecordingContext? destinationContext = null)
        : this(bounds, brush, blendMode, intent, drawableBrushMaterializer, scale, maxWorkingScale)
    {
        _renderTargetLeaseSession = renderTargetLeaseSession;
        _svgCanvasDensity = svgCanvasDensity ?? scale;
        _canvasTotalMatrix = canvasTotalMatrix;
        _destinationContext = destinationContext;
    }

    public Rect Bounds { get; } = bounds;

    public Brush.Resource? Brush { get; } = brush;

    public BlendMode BlendMode { get; } = blendMode;

    /// <summary>
    /// Render density (device px per logical unit) of the canvas this brush fills into.
    /// Tile/image brushes rasterize intermediates at <c>ceil(size * Scale)</c> and compensate the shader matrix.
    /// </summary>
    public float Scale { get; } = scale;

    /// <summary>Working-scale ceiling applied to brush-owned intermediates and scoped effect-item nested pulls.</summary>
    public float MaxWorkingScale { get; } = RenderScaleUtilities.SanitizeMaxWorkingScale(maxWorkingScale);

    /// <summary>
    /// Preview or delivery classification of the render this brush paints into (see <see cref="RenderIntent"/>).
    /// </summary>
    public RenderIntent Intent { get; } = Enum.IsDefined(intent)
        ? intent
        : throw new ArgumentOutOfRangeException(nameof(intent), intent, "Unknown render intent.");

    public void ConfigurePaint(SKPaint paint)
    {
        Brush.Resource? brush = ResolvePresentedBrush();
        float opacity = (brush?.Opacity ?? 0) / 100f;
        paint.IsAntialias = true;
        paint.BlendMode = (SKBlendMode)BlendMode;

        paint.Color = new SKColor(255, 255, 255, (byte)(255 * opacity));

        if (brush is SolidColorBrush.Resource solid)
        {
            paint.Color = new SKColor(solid.Color.R, solid.Color.G, solid.Color.B, (byte)(solid.Color.A * opacity));
        }
        else if (brush is GradientBrush.Resource gradient)
        {
            ConfigureGradientBrush(paint, gradient);
        }
        else if (brush is TileBrush.Resource tileBrush)
        {
            ConfigureTileBrush(paint, tileBrush);
        }
        else if (brush is PerlinNoiseBrush.Resource perlinNoiseBrush)
        {
            ConfigurePerlinNoiseBrush(paint, perlinNoiseBrush);
        }
        else
        {
            paint.Color = new SKColor(255, 255, 255, 0);
        }
    }

    internal static bool TrySamplePaintColor(Brush.Resource brush, Rect bounds, Point point, out Color color)
    {
        color = default;
        using var surface = SKSurface.Create(new SKImageInfo(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null) return false;

        surface.Canvas.Translate(0.5f - point.X, 0.5f - point.Y);
        using var paint = new SKPaint();
        new BrushConstructor(bounds, brush, BlendMode.SrcOver, RenderIntent.Preview, drawableBrushMaterializer: null)
            .ConfigurePaint(paint);
        surface.Canvas.DrawPaint(paint);

        using SKPixmap pixels = surface.PeekPixels();
        SKColor sample = pixels.GetPixelColor(0, 0);
        color = Color.FromArgb(sample.Alpha, sample.Red, sample.Green, sample.Blue);
        return true;
    }

    public SKShader? CreateShader()
    {
        Brush.Resource? brush = ResolvePresentedBrush();
        float opacity = (brush?.Opacity ?? 0) / 100f;
        if (brush is SolidColorBrush.Resource solid)
        {
            return SKShader.CreateColor(new SKColor(solid.Color.R, solid.Color.G, solid.Color.B,
                (byte)(solid.Color.A * opacity)));
        }
        else if (brush is GradientBrush.Resource gradient)
        {
            return WithOpacity(CreateGradientShader(gradient), opacity);
        }
        else if (brush is TileBrush.Resource tileBrush)
        {
            return WithOpacity(CreateTileShader(tileBrush), opacity);
        }
        else if (brush is PerlinNoiseBrush.Resource perlinNoiseBrush)
        {
            return WithOpacity(CreatePerlinNoiseShader(perlinNoiseBrush), opacity);
        }

        return null;
    }

    // ConfigurePaint scales these shaders by the paint's alpha; a bare shader is scaled by that same alpha here.
    private static SKShader? WithOpacity(SKShader? shader, float opacity)
    {
        var alpha = (byte)(255 * opacity);
        if (shader is null || alpha == 255)
            return shader;

        using (shader)
        using (var filter = SKColorFilter.CreateBlendMode(new SKColor(255, 255, 255, alpha), SKBlendMode.DstIn))
        {
            return shader.WithColorFilter(filter);
        }
    }

    private Brush.Resource? ResolvePresentedBrush()
        => BrushPresenter.Resource.ResolveTarget(Brush, "A BrushPresenter target cycle was detected.");

    private SKShader? CreateGradientShader(GradientBrush.Resource gradientBrush)
    {
        var tileMode = gradientBrush.SpreadMethod.ToSKShaderTileMode();
        (SKColor[] stopColors, float[] stopOffsets) = GradientStopInterpolation.Expand(
            gradientBrush.GradientStops.Select(s => s.Color.ToSKColor()).ToArray(),
            gradientBrush.GradientStops.Select(s => s.Offset).ToArray(),
            gradientBrush.InterpolationSpace,
            gradientBrush.InterpolatePremultiplied);

        switch (gradientBrush)
        {
            case LinearGradientBrush.Resource linearGradient:
                return CreateLinearGradientShader(linearGradient, stopColors, stopOffsets, tileMode);
            case RadialGradientBrush.Resource radialGradient:
                return CreateRadialGradientShader(radialGradient, stopColors, stopOffsets, tileMode);
            case ConicGradientBrush.Resource conicGradient:
                return CreateConicGradientShader(conicGradient, stopColors, stopOffsets);
        }

        return null;
    }

    private SKShader CreateLinearGradientShader(
        LinearGradientBrush.Resource linearGradient,
        SKColor[] stopColors,
        float[] stopOffsets,
        SKShaderTileMode tileMode)
    {
        var start = linearGradient.StartPoint.ToPixels(Bounds.Size).ToSKPoint();
        var end = linearGradient.EndPoint.ToPixels(Bounds.Size).ToSKPoint();
        start.Offset(Bounds.X, Bounds.Y);
        end.Offset(Bounds.X, Bounds.Y);

        if (linearGradient.Transform is null)
        {
            return SKShader.CreateLinearGradient(start, end, stopColors, stopOffsets, tileMode);
        }
        else
        {
            Matrix transform = CreateBrushTransform(linearGradient.TransformOrigin, linearGradient.Transform);

            return SKShader.CreateLinearGradient(
                start, end, stopColors, stopOffsets, tileMode, transform.ToSKMatrix());
        }
    }

    private SKShader CreateRadialGradientShader(
        RadialGradientBrush.Resource radialGradient,
        SKColor[] stopColors,
        float[] stopOffsets,
        SKShaderTileMode tileMode)
    {
        float radius = (radialGradient.Radius / 100) * Bounds.Width;
        var center = radialGradient.Center.ToPixels(Bounds.Size).ToSKPoint();
        var origin = radialGradient.GradientOrigin.ToPixels(Bounds.Size).ToSKPoint();
        center.Offset(Bounds.X, Bounds.Y);
        origin.Offset(Bounds.X, Bounds.Y);

        if (origin.Equals(center))
        {
            // when the origin is the same as the center the Skia RadialGradient acts the same as D2D
            if (radialGradient.Transform is null)
            {
                return SKShader.CreateRadialGradient(center, radius, stopColors, stopOffsets, tileMode);
            }
            else
            {
                Matrix transform = CreateBrushTransform(radialGradient.TransformOrigin, radialGradient.Transform);

                return SKShader.CreateRadialGradient(
                    center, radius, stopColors, stopOffsets, tileMode, transform.ToSKMatrix());
            }
        }
        else
        {
            // when the origin is different to the center use a two point ConicalGradient to match the behaviour of D2D
            ReverseStopsForConical(stopColors, stopOffsets, out SKColor[] reversedColors, out float[] reversedStops);

            SKShader gradient = radialGradient.Transform is null
                ? SKShader.CreateTwoPointConicalGradient(
                    center, radius, origin, 0, reversedColors, reversedStops, tileMode)
                : SKShader.CreateTwoPointConicalGradient(
                    center, radius, origin, 0, reversedColors, reversedStops, tileMode,
                    CreateBrushTransform(radialGradient.TransformOrigin, radialGradient.Transform).ToSKMatrix());

            // From an origin inside the circle the gradient covers everything, and a fill below it would show through
            // translucent stops.
            if (gradient is not null && SKPoint.Distance(center, origin) < radius)
                return gradient;

            // compose with a background colour of the final stop to match D2D's behaviour of filling with the final color
            return SKShader.CreateCompose(SKShader.CreateColor(reversedColors[0]), gradient);
        }
    }

    /// <summary>
    /// Reverses the stops for the two-point conical gradient that stands in for a radial gradient whose origin
    /// left its centre: their order, and each offset measured from the other end.
    /// </summary>
    private static void ReverseStopsForConical(
        SKColor[] stopColors,
        float[] stopOffsets,
        out SKColor[] reversedColors,
        out float[] reversedStops)
    {
        // reverse the order of the stops to match D2D
        reversedColors = new SKColor[stopColors.Length];
        Array.Copy(stopColors, reversedColors, stopColors.Length);
        Array.Reverse(reversedColors);

        // and then reverse the reference point of the stops
        reversedStops = new float[stopOffsets.Length];
        for (int i = 0; i < stopOffsets.Length; i++)
        {
            reversedStops[i] = 1 - stopOffsets[stopOffsets.Length - 1 - i];
        }
    }

    private SKShader CreateConicGradientShader(
        ConicGradientBrush.Resource conicGradient,
        SKColor[] stopColors,
        float[] stopOffsets)
    {
        var center = conicGradient.Center.ToPixels(Bounds.Size).ToSKPoint();
        center.Offset(Bounds.X, Bounds.Y);

        // Skia's default is that angle 0 is from the right hand side of the center point
        // but we are matching CSS where the vertical point above the center is 0.
        float angle = conicGradient.Angle - 90;
        var rotation = SKMatrix.CreateRotationDegrees(angle, center.X, center.Y);

        if (conicGradient.Transform is not null)
        {
            Matrix transform = CreateBrushTransform(conicGradient.TransformOrigin, conicGradient.Transform);

            // After the rotation, which belongs to the gradient itself and must not turn the transform.
            rotation = rotation.PostConcat(transform.ToSKMatrix());
        }

        return SKShader.CreateSweepGradient(center, stopColors, stopOffsets, rotation);
    }

    /// <summary>
    /// Builds a brush's local matrix: <paramref name="transform"/> applied about <paramref name="transformOrigin"/>,
    /// resolved within <see cref="Bounds"/>.
    /// </summary>
    private Matrix CreateBrushTransform(RelativePoint transformOrigin, Transformation.Transform.Resource transform)
    {
        Point origin = transformOrigin.ToPixels(Bounds.Size);
        var offset = Matrix.CreateTranslation(origin + Bounds.Position);
        return (-offset) * transform.Matrix * offset;
    }

    private void ConfigureGradientBrush(SKPaint paint, GradientBrush.Resource gradientBrush)
    {
        using var shader = CreateGradientShader(gradientBrush);
        if (shader != null)
        {
            paint.Shader = shader;
        }
    }

    private SKShader? CreateTileShader(TileBrush.Resource tileBrush)
    {
        float s = Scale;
        if (!TryResolveTileSource(
                tileBrush,
                s,
                out SKImage? skImage,
                out bool ownsImage,
                out SKPicture? skPicture,
                out Size contentSize,
                out float contentDensity))
            return null;

        RenderTarget? intermediate = null;
        RenderTargetLease? intermediateLease = null;
        try
        {
            if (skImage == null && skPicture == null) return null;

            var calc = new TileBrushCalculator(tileBrush, contentSize, Bounds.Size);

            SKMatrix tileTransform = tileBrush.TileMode != TileMode.None
                ? SKMatrix.CreateTranslation(-calc.DestinationRect.X, -calc.DestinationRect.Y)
                : SKMatrix.CreateIdentity();

            // The intermediate is zero-origin; place it in the painted geometry's local bounds
            // before applying a brush transform about those bounds.
            tileTransform = tileTransform.PostConcat(SKMatrix.CreateTranslation(Bounds.X, Bounds.Y));

            SKShaderTileMode tileX = ToShaderTileMode(tileBrush.TileMode, TileMode.FlipX);
            SKShaderTileMode tileY = ToShaderTileMode(tileBrush.TileMode, TileMode.FlipY);

            if (tileBrush.Transform is not null)
            {
                Matrix transform = CreateBrushTransform(tileBrush.TransformOrigin, tileBrush.Transform);

                tileTransform = tileTransform.PostConcat(transform.ToSKMatrix());
            }

            // Fast path for immutable ImageBrush cached images and materialized DrawableBrush images
            // when no cropping/tiling-padding intermediate is needed: build the SKShader directly
            // over the SKImage, avoiding intermediate target allocation, a second rasterization pass,
            // and GPU->CPU ToRasterImage() readbacks.
            bool canUseImageDirectly = tileBrush is DrawableBrush.Resource || !ownsImage;
            if (skImage is not null
                && canUseImageDirectly
                && _renderTargetLeaseSession is not { HasTargetFactory: true }
                && CanUseDirectImageShader(tileBrush, in calc, contentSize, skImage, contentDensity, s))
            {
                SKImage shaderImage = skImage;
                SKImage? rasterFallback = null;
                try
                {
                    if (skImage.IsTextureBacked && !CanReturnGpuShader())
                    {
                        rasterFallback = skImage.ToRasterImage()
                            ?? throw new InvalidOperationException(
                                "The GPU brush image could not be converted to a raster image for the target canvas.");
                        shaderImage = rasterFallback;
                    }

                    SKMatrix directTransform = tileTransform
                        .PreConcat(calc.IntermediateTransform.ToSKMatrix())
                        .PreConcat(SKMatrix.CreateScale(1f / contentDensity, 1f / contentDensity));
                    bool useDefaultSampling = false;
                    if (_canvasTotalMatrix is { } canvasTotalMatrix)
                    {
                        SKMatrix imageToDevice = canvasTotalMatrix.PreConcat(directTransform);
                        if (tileBrush is DrawableBrush.Resource)
                        {
                            // Match the intermediate path's nearest shader sampling when the brush-local
                            // mapping is already pixel-aligned; applying cubic/linear resampling across a
                            // sub-pixel canvas translation would blend the Decal border with geometry AA.
                            SKMatrix imageToIntermediate = SKMatrix.CreateScale(s, s)
                                .PreConcat(calc.IntermediateTransform.ToSKMatrix())
                                .PreConcat(SKMatrix.CreateScale(1f / contentDensity, 1f / contentDensity));
                            useDefaultSampling = IsUnscaledAxisAligned(imageToDevice)
                                && IsUnscaledAxisAligned(imageToIntermediate)
                                && HasWholePixelTranslation(imageToIntermediate);
                        }
                        else
                        {
                            // An image keeps its filter at a sub-pixel position, or it would snap from pixel to
                            // pixel during a slow pan.
                            useDefaultSampling = IsUnscaledAxisAligned(imageToDevice)
                                && HasWholePixelTranslation(imageToDevice);
                        }
                    }

                    return useDefaultSampling
                        ? shaderImage.ToShader(tileX, tileY, directTransform)
                        : shaderImage.ToShader(
                            tileX,
                            tileY,
                            tileBrush.BitmapInterpolationMode.ToSKSamplingOptions(),
                            directTransform);
                }
                finally
                {
                    rasterFallback?.Dispose();
                }
            }

            if (skPicture != null)
            {
                s = ResolveSvgTileDensity(tileBrush, calc.IntermediateSize, s);
            }

            int iw = Math.Max(1, (int)MathF.Ceiling((float)calc.IntermediateSize.Width * s));
            int ih = Math.Max(1, (int)MathF.Ceiling((float)calc.IntermediateSize.Height * s));

            intermediate = AcquireTileIntermediate(iw, ih, out intermediateLease);

            if (intermediate == null)
            {
                s_logger.LogWarning(
                    "Tile-brush intermediate allocation failed ({Width}x{Height} px, density {Scale}); preview fill degrades to transparent, delivery render fails fast.",
                    iw, ih, s);
                ThrowIfDeliveryContentLoss(
                    $"Tile-brush intermediate allocation failed ({iw}x{ih} px, density {s}).");
                _renderTargetLeaseSession?.MarkContentDropped();
                return null;
            }

            RasterizeTileContent(intermediate, tileBrush, in calc, skImage, skPicture, contentSize, s, contentDensity);

            // Compensate the dense intermediate: Scale(1/s) un-densifies texture coords to logical.
            tileTransform = tileTransform.PreConcat(SKMatrix.CreateScale(1f / s, 1f / s));

            if (intermediateLease is not null
                && _renderTargetLeaseSession is { } leaseSession
                && CanUseGpuShaderFromTarget(intermediate))
            {
                intermediate.PrepareBackendForSkiaSampling();
                using SKImage gpuSnapshot = intermediate.Value.Snapshot();
                SKShader? gpuShader = gpuSnapshot.ToShader(tileX, tileY, tileTransform);
                if (gpuShader is not null)
                {
                    leaseSession.RetainForSessionGpuSampling(intermediateLease);
                    intermediateLease = null;
                    intermediate = null;
                    return gpuShader;
                }
            }

            using (SKImage snapshot = intermediate.Value.Snapshot())
            using (SKImage raster = snapshot.ToRasterImage())
            {
                return raster.ToShader(tileX, tileY, tileTransform);
            }
        }
        finally
        {
            if (ownsImage)
                skImage?.Dispose();
            // A leased target belongs to the pool: release the lease, never the target behind it.
            if (intermediateLease is not null)
                intermediateLease.Dispose();
            else
                intermediate?.Dispose();
        }
    }

    private bool CanReturnGpuShader()
        => _destinationContext is GRContext destContext
           && RenderThread.Dispatcher.CheckAccess()
           && GraphicsContextFactory.SharedContext is { } shared
           && ReferenceEquals(destContext, shared.SkiaContext);

    private bool CanUseGpuShaderFromTarget(RenderTarget intermediate)
        => intermediate.RawValue.Context is GRContext intermediateContext
           && _destinationContext is GRContext destContext
           && destContext.Handle == intermediateContext.Handle
           && RenderThread.Dispatcher.CheckAccess()
           && GraphicsContextFactory.SharedContext is { } shared
           && ReferenceEquals(intermediateContext, shared.SkiaContext);

    private static bool IsUnscaledAxisAligned(in SKMatrix matrix)
        => MathF.Abs(matrix.ScaleX - 1f) < 1e-4f
           && MathF.Abs(matrix.ScaleY - 1f) < 1e-4f
           && MathF.Abs(matrix.SkewX) < 1e-4f
           && MathF.Abs(matrix.SkewY) < 1e-4f
           && matrix.Persp0 == 0f
           && matrix.Persp1 == 0f
           && matrix.Persp2 == 1f;

    private static bool HasWholePixelTranslation(in SKMatrix matrix)
        => MathF.Abs(matrix.TransX - MathF.Round(matrix.TransX)) < 1e-4f
           && MathF.Abs(matrix.TransY - MathF.Round(matrix.TransY)) < 1e-4f;

    private static bool CanUseDirectImageShader(
        TileBrush.Resource tileBrush,
        in TileBrushCalculator calc,
        Size contentSize,
        SKImage skImage,
        float contentDensity,
        float canvasDensity)
    {
        if (tileBrush is not (ImageBrush.Resource or DrawableBrush.Resource))
            return false;

        if (!float.IsFinite(contentDensity) || contentDensity <= 0f)
            return false;

        const float eps = 1e-3f;
        if (skImage.Width + eps < contentSize.Width * contentDensity
            || skImage.Height + eps < contentSize.Height * contentDensity)
        {
            return false;
        }

        Rect source = tileBrush.SourceRect.ToPixels(contentSize);
        if (MathF.Abs(source.X) > eps
            || MathF.Abs(source.Y) > eps
            || MathF.Abs(source.Width - contentSize.Width) > eps
            || MathF.Abs(source.Height - contentSize.Height) > eps)
        {
            return false;
        }

        var imageLogicalSize = new Size(skImage.Width / contentDensity, skImage.Height / contentDensity);
        Rect transformed = new Rect(contentSize).TransformToAABB(calc.IntermediateTransform);
        Rect imageTransformed = new Rect(imageLogicalSize).TransformToAABB(calc.IntermediateTransform);
        Rect intermediateRect = new Rect(calc.IntermediateSize);
        if (tileBrush.TileMode == TileMode.None)
        {
            if (!FitsWithinClipAndBounds(transformed, calc.IntermediateClip, intermediateRect, eps)
                || !FitsWithinClipAndBounds(imageTransformed, calc.IntermediateClip, intermediateRect, eps))
            {
                return false;
            }

            // SKShaderTileMode.Decal with cubic/linear resampling bleeds filter taps past the image quad
            // when upscaling into a letterboxed margin, whereas DrawImage clamps within the quad.
            bool fillsIntermediate = MathF.Abs(transformed.X) <= eps
                && MathF.Abs(transformed.Y) <= eps
                && MathF.Abs(transformed.Width - intermediateRect.Width) <= eps
                && MathF.Abs(transformed.Height - intermediateRect.Height) <= eps;
            if (!fillsIntermediate)
            {
                float scaleX = MathF.Abs(calc.IntermediateTransform.M11) * canvasDensity / contentDensity;
                float scaleY = MathF.Abs(calc.IntermediateTransform.M22) * canvasDensity / contentDensity;
                if (scaleX > 1f + eps || scaleY > 1f + eps)
                    return false;
            }

            return true;
        }

        return MathF.Abs(imageLogicalSize.Width - contentSize.Width) <= eps
            && MathF.Abs(imageLogicalSize.Height - contentSize.Height) <= eps
            && MathF.Abs(transformed.X) <= eps
            && MathF.Abs(transformed.Y) <= eps
            && MathF.Abs(transformed.Width - intermediateRect.Width) <= eps
            && MathF.Abs(transformed.Height - intermediateRect.Height) <= eps
            && calc.IntermediateClip.X <= eps
            && calc.IntermediateClip.Y <= eps
            && calc.IntermediateClip.Right >= intermediateRect.Width - eps
            && calc.IntermediateClip.Bottom >= intermediateRect.Height - eps;

        static bool FitsWithinClipAndBounds(Rect rect, Rect clip, Rect bounds, float tolerance)
            => clip.X <= rect.X + tolerance
               && clip.Y <= rect.Y + tolerance
               && clip.Right >= rect.Right - tolerance
               && clip.Bottom >= rect.Bottom - tolerance
               && rect.X >= -tolerance
               && rect.Y >= -tolerance
               && rect.Right <= bounds.Width + tolerance
               && rect.Bottom <= bounds.Height + tolerance;
    }

    /// <summary>
    /// Resolves the image or vector drawing a tile brush tiles at density <paramref name="s"/>, with the
    /// logical size and the device pixels per logical unit of its content. The caller disposes <paramref name="skImage"/>
    /// only when <paramref name="ownsImage"/> is <see langword="true"/> (never <paramref name="skPicture"/>, which belongs to the source).
    /// </summary>
    /// <returns><see langword="false"/> when the brush has no image to tile; the fill degrades to transparent.</returns>
    private bool TryResolveTileSource(
        TileBrush.Resource tileBrush,
        float s,
        out SKImage? skImage,
        out bool ownsImage,
        out SKPicture? skPicture,
        out Size contentSize,
        out float contentDensity)
    {
        skImage = null;
        ownsImage = false;
        skPicture = null;
        contentSize = default;
        contentDensity = 0;
        if (tileBrush is DrawableBrush.Resource drawableBrush)
        {
            if (_drawableBrushMaterializer is not { } materializer)
            {
                s_logger.LogWarning(
                    "DrawableBrush '{Brush}' cannot be materialized because no runtime materializer is available; preview fill degrades to transparent, delivery render fails fast.",
                    drawableBrush);
                ThrowIfDeliveryContentLoss(
                    $"DrawableBrush '{drawableBrush}' cannot be materialized because the host supplied no runtime materializer.");
                return false;
            }

            if (materializer(drawableBrush, Bounds, s) is not { } materialized)
            {
                s_logger.LogWarning(
                    "The drawable-brush materializer returned no image for '{Brush}'; the fill degrades to transparent.",
                    drawableBrush);
                return false;
            }

            skImage = materialized.Image;
            ownsImage = true;
            contentSize = materialized.ContentBounds.Size;
            contentDensity = s;
            return true;
        }

        if (tileBrush is ImageBrush.Resource imageBrush)
        {
            if (imageBrush.Source?.Picture is { } picture
                && imageBrush.Source.FrameSize.Width > 0
                && imageBrush.Source.FrameSize.Height > 0)
            {
                skPicture = picture;
                contentSize = imageBrush.Source.FrameSize.ToSize(1);
                contentDensity = 1f;
                return true;
            }

            if (imageBrush.Source?.Bitmap is not { } bitmap)
            {
                s_logger.LogWarning(
                    "Image brush '{Brush}' has no pixels to tile; the fill degrades to transparent.",
                    imageBrush);
                ThrowIfDeliveryContentLoss($"Image brush '{imageBrush}' has no pixels to tile.");
                return false;
            }

            if (imageBrush.Source.CachedImage is { } cachedImage)
            {
                skImage = cachedImage;
                ownsImage = false;
            }
            else
            {
                skImage = bitmap.CreateImageWithoutCopy();
                ownsImage = true;
            }
            contentSize = new Size(bitmap.Width, bitmap.Height);
            contentDensity = 1f; // the bitmap's native pixels ARE the logical content (1:1)
            return true;
        }

        throw new InvalidOperationException($"'{tileBrush.GetType().Name}' not supported.");
    }

    private float ResolveSvgTileDensity(TileBrush.Resource tileBrush, Size intermediateSize, float baseScale)
    {
        float desired = _svgCanvasDensity;
        if (tileBrush.Transform is not null && float.IsFinite(desired) && desired > 0f)
        {
            desired = TransformRenderNode.RescaleDemand(
                EffectiveScale.At(desired), CreateBrushTransform(tileBrush.TransformOrigin, tileBrush.Transform)).Value;
        }

        if (!float.IsFinite(desired))
            return baseScale;

        desired = MathF.Min(desired, MaxWorkingScale);
        if (desired <= baseScale)
            return baseScale;

        float clamped = BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation)
            .ClampWorkingScale(new Rect(intermediateSize), desired);
        return MathF.Max(baseScale, clamped);
    }

    /// <summary>
    /// Allocates the tile intermediate through the caller's <see cref="IRenderTargetFactory"/> when the lease session
    /// has one, and directly otherwise; <paramref name="lease"/> is the lease to release instead of the target.
    /// </summary>
    private RenderTarget? AcquireTileIntermediate(int width, int height, out RenderTargetLease? lease)
    {
        var size = new PixelSize(width, height);
        if (_renderTargetLeaseSession is { } leaseSession)
        {
            lease = leaseSession.TryAcquire(size);
            return lease?.Target;
        }

        lease = null;
        return RenderTarget.CreateUnpooled(size, _renderTargetLeaseSession);
    }

    private void RasterizeTileContent(
        RenderTarget intermediate,
        TileBrush.Resource tileBrush,
        in TileBrushCalculator calc,
        SKImage? skImage,
        SKPicture? skPicture,
        Size contentSize,
        float s,
        float contentDensity)
    {
        // Density 1: the SetMatrix below builds an absolute device matrix with Scale(s) folded in.
        // Use an executor-managed canvas so disposal does not force a synchronous Flush(true, true).
        ImmediateCanvas canvas = ImmediateCanvas.CreateExecutorManaged(
            intermediate,
            1f,
            MaxWorkingScale,
            new Size(intermediate.Width, intermediate.Height),
            Intent);
        try
        {
            canvas.DrawableBrushMaterializer = _drawableBrushMaterializer;
            if (!intermediate.HasTransparentContents)
                canvas.Canvas.Clear();
            canvas.Canvas.Save();
            Rect clip = calc.IntermediateClip;
            canvas.Canvas.ClipRect(new SKRect(
                (float)clip.Left * s, (float)clip.Top * s, (float)clip.Right * s, (float)clip.Bottom * s));
            SKMatrix draw = SKMatrix.CreateScale(s, s)
                .PreConcat(calc.IntermediateTransform.ToSKMatrix());

            if (skPicture is not null)
            {
                canvas.Canvas.SetMatrix(draw);
                canvas.Canvas.ClipRect(SKRect.Create(contentSize.Width, contentSize.Height));
                canvas.Canvas.DrawPicture(skPicture);
            }
            else
            {
                draw = draw.PreConcat(SKMatrix.CreateScale(1f / contentDensity, 1f / contentDensity));
                canvas.Canvas.SetMatrix(draw);
                using var paintTmp = new SKPaint();
                SKSamplingOptions sampling = tileBrush.BitmapInterpolationMode.ToSKSamplingOptions();
                if (skImage!.IsTextureBacked && intermediate.RawValue.Context is null)
                {
                    using SKImage raster = skImage.ToRasterImage()
                        ?? throw new InvalidOperationException(
                            "The GPU brush image could not be converted to a raster image for the CPU tile intermediate.");
                    canvas.Canvas.DrawImage(raster, 0, 0, sampling, paintTmp);
                }
                else
                {
                    canvas.Canvas.DrawImage(skImage, 0, 0, sampling, paintTmp);
                }
            }

            canvas.Canvas.Restore();
        }
        finally
        {
            canvas.CloseWithoutFlush();
        }
    }

    private static SKShaderTileMode ToShaderTileMode(TileMode mode, TileMode flipAxis)
        => mode == TileMode.None
            ? SKShaderTileMode.Decal
            : mode == flipAxis || mode == TileMode.FlipXY
                ? SKShaderTileMode.Mirror
                : SKShaderTileMode.Repeat;

    /// <summary>Fails the render when <see cref="Intent"/> is <see cref="RenderIntent.Delivery"/>.</summary>
    private void ThrowIfDeliveryContentLoss(string message)
    {
        if (Intent == RenderIntent.Delivery)
        {
            throw new InvalidOperationException(message);
        }
    }

    private void ConfigureTileBrush(SKPaint paint, TileBrush.Resource tileBrush)
    {
        using var shader = CreateTileShader(tileBrush);
        if (shader != null)
        {
            paint.Shader = shader;
        }
        else
        {
            paint.Color = SKColors.Transparent;
        }
    }

    private SKShader? CreatePerlinNoiseShader(PerlinNoiseBrush.Resource perlinNoiseBrush)
    {
        SKShader? shader = perlinNoiseBrush.PerlinNoiseType switch
        {
            PerlinNoiseType.Turbulence => SKShader.CreatePerlinNoiseTurbulence(
                perlinNoiseBrush.BaseFrequencyX / 100f,
                perlinNoiseBrush.BaseFrequencyY / 100f,
                perlinNoiseBrush.Octaves,
                perlinNoiseBrush.Seed),
            PerlinNoiseType.Fractal => SKShader.CreatePerlinNoiseFractalNoise(
                perlinNoiseBrush.BaseFrequencyX / 100f,
                perlinNoiseBrush.BaseFrequencyY / 100f,
                perlinNoiseBrush.Octaves,
                perlinNoiseBrush.Seed),
            _ => null
        };

        if (shader == null) return null;

        if (perlinNoiseBrush.Transform == null) return shader;

        Matrix transform = CreateBrushTransform(perlinNoiseBrush.TransformOrigin, perlinNoiseBrush.Transform);

        if (!transform.IsIdentity)
        {
            SKShader tmp = shader;
            shader = shader.WithLocalMatrix(transform.ToSKMatrix());
            tmp.Dispose();
        }

        return shader;
    }

    private void ConfigurePerlinNoiseBrush(SKPaint paint, PerlinNoiseBrush.Resource perlinNoiseBrush)
    {
        using SKShader? shader = CreatePerlinNoiseShader(perlinNoiseBrush);
        if (shader != null)
        {
            paint.Shader = shader;
        }
    }

}
