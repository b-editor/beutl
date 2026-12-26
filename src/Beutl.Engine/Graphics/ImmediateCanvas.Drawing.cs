using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.Graphics;

public partial class ImmediateCanvas
{
    public void DrawDrawable(Drawable.Resource drawable)
    {
        VerifyAccess();
        VerifyNestedExecutionOperation();
        using var node = new DrawableRenderNode(drawable);
        using var context = new GraphicsContext2D(node, LogicalSize, _currentDensity);
        drawable.Render(context);
        using var renderer = new RenderNodeRenderer(
            node,
            CreateNestedRenderRequest());
        renderer.Render(this);
    }

    public void DrawNode(RenderNode node)
    {
        VerifyAccess();
        VerifyNestedExecutionOperation();
        using var renderer = new RenderNodeRenderer(
            node,
            CreateNestedRenderRequest());
        renderer.Render(this);
    }

    /// <summary>The request a nested render is drawn with: this canvas's intent, density and working-scale ceiling.</summary>
    private RenderNodeRenderRequest CreateNestedRenderRequest()
        => new()
        {
            Intent = Intent,
            OutputScale = _currentDensity,
            MaxWorkingScale = MaxWorkingScale,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Enabled,
        };

    public void DrawBackdrop(IBackdrop backdrop)
    {
        VerifyAccess();
        VerifyNestedExecutionOperation();
        backdrop.Draw(this);
    }

    public IBackdrop Snapshot()
    {
        VerifyAccess();
        VerifyNestedExecutionOperation();
        // Use SurfaceDensity (not Density, which PushDeviceSpace lowers to 1) so the backdrop un-scales correctly.
        return new TmpBackdrop(_renderTarget.Snapshot(), SurfaceDensity);
    }

    public void DrawBitmap(Bitmap bmp, Brush.Resource? fill, Pen.Resource? pen)
        => DrawBitmapCore(bmp, fill, pen);

    // Draw a bitmap into a logical destination rect.
    public void DrawBitmapScaled(Bitmap bmp, Rect dest, Brush.Resource? fill)
        => DrawBitmapCore(bmp, fill, pen: null, dest);

    // Draws a frame of an HTML page into a logical destination rect, resampled as a bitmap is. A frame that is a texture of the GPU is
    // sampled where it is; it takes the place of the bitmap, so what the draw borrows is the bitmap of a frame in memory and the
    // frame itself for a texture.
    // A frame that goes back to the pixels it was made from is drawn with the sampling it is given, which keeps it exact where the two grids
    // are the same: the cubic one that bitmaps are drawn with softens an edge a little even then.
    internal void DrawHtmlFrameScaled(HtmlFrame frame, Rect dest, Brush.Resource? fill, SKSamplingOptions? sampling = null)
    {
        if (frame.Bitmap is { } bitmap)
        {
            DrawBitmapCore(bitmap, fill, pen: null, dest, samplingOverride: sampling ?? GetHtmlFrameSampling(bitmap.Width, bitmap.Height, dest));
            return;
        }

        if (frame.Texture is not { } texture || frame.ByteCount <= 0)
            return;

        VerifyPixelOperation();
        VerifyCallbackResource(frame, nameof(frame));
        VerifyCallbackResource(fill, nameof(fill));
        ConfigureFillPaint(new(dest.Size), fill);

        using SKImage? image = texture.CreateImage(Canvas.Context, out IDisposable? cleanup);
        try
        {
            if (image is null)
                return;

            var src = SKRect.Create(texture.Width, texture.Height);
            Canvas.DrawImage(image, src, dest.ToSKRect(), sampling ?? GetHtmlFrameSampling(texture.Width, texture.Height, dest), SharedFillPaint);
        }
        finally
        {
            SharedFillPaint.Shader = null;
            cleanup?.Dispose();
        }
    }

    // Mitchell blurs even at pixel centers. At unit device scale, linear sampling copies those
    // pixels exactly and interpolates continuously as a pan moves between whole pixel offsets.
    private SKSamplingOptions BitmapSampling(Size size, int width, int height)
        => IsAxisAlignedAffine(_currentTransform)
           && size.Width * MathF.Abs(_currentTransform.M11) == width
           && size.Height * MathF.Abs(_currentTransform.M22) == height
           // A source can be rasterized at 1:1 into a working surface that will be reduced
           // on replay. Preserve the first, antialiasing pass unless this is the output grid.
           && (RenderTargetLeaseSession?.OutputDensity is not { } outputDensity || outputDensity == SurfaceDensity)
            ? s_compositeSampling
            : s_bitmapSampling;

    // HTML frames are rasterized at the target density, so at 1:1 axis-aligned scale nearest/linear avoids a 16-tap cubic resample
    // and keeps crisp 1:1 text edges intact.
    private SKSamplingOptions GetHtmlFrameSampling(int pixelWidth, int pixelHeight, Rect dest)
    {
        Matrix transform = _currentTransform;
        if (IsAxisAlignedAffine(transform)
            && MathF.Abs((MathF.Abs(transform.M11) * dest.Width) - pixelWidth) <= 0.01f
            && MathF.Abs((MathF.Abs(transform.M22) * dest.Height) - pixelHeight) <= 0.01f)
        {
            float tx = (dest.X * transform.M11) + transform.M31;
            float ty = (dest.Y * transform.M22) + transform.M32;
            return MathF.Abs(tx - MathF.Round(tx)) <= 0.01f && MathF.Abs(ty - MathF.Round(ty)) <= 0.01f
                ? new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)
                : s_compositeSampling;
        }

        return s_bitmapSampling;
    }

    // cachedImage, when given, is the bitmap's own image and is borrowed, not disposed.
    private void DrawBitmapCore(Bitmap bmp, Brush.Resource? fill, Pen.Resource? pen,
        Rect? destination = null, BitmapColorSpace? colorSpaceOverride = null, SKImage? cachedImage = null,
        SKSamplingOptions? samplingOverride = null)
    {
        ObjectDisposedException.ThrowIf(bmp.IsDisposed, bmp);

        if (bmp.ByteCount <= 0)
            return;

        VerifyPixelOperation();
        VerifyCallbackResource(bmp, nameof(bmp));
        VerifyCallbackResource(fill, nameof(fill));
        VerifyCallbackResource(pen, nameof(pen));
        Size size = destination?.Size ?? new Size(bmp.Width, bmp.Height);
        ConfigureFillPaint(new(size), fill);

        using SKImage? ownedImage = cachedImage is null ? bmp.CreateImageWithoutCopy(colorSpaceOverride) : null;
        SKImage? img = cachedImage ?? ownedImage;
        if (img is null)
            return;

        try
        {
            if (destination is { } dest)
            {
                var src = SKRect.Create(bmp.Width, bmp.Height);
                Canvas.DrawImage(img, src, dest.ToSKRect(), samplingOverride ?? BitmapSampling(size, bmp.Width, bmp.Height), SharedFillPaint);
                return;
            }

            SKSamplingOptions sampling = RenderScaleUtilities.IsExactIntegerReduction(SurfaceDensity)
                ? s_compositeSampling
                : BitmapSampling(size, bmp.Width, bmp.Height);
            Canvas.DrawImage(img, 0, 0, sampling, SharedFillPaint);
        }
        finally
        {
            SharedFillPaint.Shader = null;
        }
    }

    /// <summary>
    /// Admits a media source: outside an execution scope drawing one is nested render work, inside one the
    /// source must be authorized for the scope.
    /// </summary>
    private void VerifySourceOperation(object source)
    {
        VerifyAccess();
        if (_executionToken is null)
            VerifyNestedExecutionOperation();
        else
            VerifyCallbackResource(source, nameof(source));
    }

    public void DrawImageSource(ImageSource.Resource source, Brush.Resource? fill, Pen.Resource? pen)
    {
        VerifySourceOperation(source);
        if (source.Picture is { } picture)
        {
            DrawPicture(picture, new Rect(source.FrameSize.ToSize(1)), fill);
            return;
        }

        var bitmap = source.Bitmap;
        if (bitmap != null)
        {
            SKImage? cachedImage = source.CachedImage;
            void Draw() => DrawBitmapCore(bitmap, fill, pen, cachedImage: cachedImage);

            if (_executionToken is null)
                Draw();
            else
                _executionToken.AuthorizeResource(bitmap, Draw);
        }
    }

    private void DrawPicture(SKPicture picture, Rect bounds, Brush.Resource? fill)
    {
        VerifyPixelOperation();
        VerifyCallbackResource(fill, nameof(fill));
        ConfigureFillPaint(bounds, fill);

        int count = Canvas.Save();
        Canvas.ClipRect(bounds.ToSKRect());
        try
        {
            // The paint goes around the whole drawing, so that a blend mode treats it as one image.
            Canvas.DrawPicture(picture, SharedFillPaint);
        }
        finally
        {
            SharedFillPaint.Shader = null;
            Canvas.RestoreToCount(count);
        }
    }

    public void DrawVideoSource(VideoSource.Resource source, int frame, Brush.Resource? fill, Pen.Resource? pen)
        => DrawVideoSource(source, frame, fill, pen, VideoTransferInterpretation.Auto);

    public void DrawVideoSource(VideoSource.Resource source, int frame, Brush.Resource? fill, Pen.Resource? pen,
        VideoTransferInterpretation interpretation)
    {
        VerifySourceOperation(source);
        if (source.Read(frame, out var bitmapRef))
        {
            using (bitmapRef)
            {
                using Bitmap? recovered = RecoverVideoCodeValues(source, bitmapRef.Value, interpretation, out var colorSpaceOverride);
                Bitmap bitmap = recovered ?? bitmapRef.Value;
                Rect? destination = source.ProxyResolution is null ? null : new Rect(source.LogicalFrameSize.ToSize(1));

                // The retagged image borrows the pixels until the draw returns. Both the decoded frame's lease
                // and any converted buffer outlive the image, including inside a render execution callback.
                void DrawFrame() => DrawBitmapCore(bitmap, fill, destination is null ? pen : null, destination, colorSpaceOverride);

                if (_executionToken is null)
                    DrawFrame();
                else
                    _executionToken.AuthorizeResource(bitmap, DrawFrame);
            }
        }
    }

    internal static Bitmap? RecoverVideoCodeValues(VideoSource.Resource source, Bitmap bitmap,
        VideoTransferInterpretation interpretation, out BitmapColorSpace? colorSpaceOverride)
    {
        colorSpaceOverride = null;
        BitmapColorSpaceTransferFn? transfer = interpretation switch
        {
            VideoTransferInterpretation.QuickTime => BitmapColorSpaceTransferFn.CoreMedia709,
            VideoTransferInterpretation.Bt1886 => BitmapColorSpaceTransferFn.Bt1886,
            VideoTransferInterpretation.Srgb => BitmapColorSpaceTransferFn.Srgb,
            VideoTransferInterpretation.Bt709Scene => BitmapColorSpaceTransferFn.Bt709,
            _ => null,
        };
        if (transfer is not { } chosen || source.IsOffline)
            return null;

        VideoColorTags tags = source.OriginalColorTags;
        if (BitmapColorSpaceMapping.IsHdrTransfer(tags.Transfer))
            return null;

        BitmapColorSpace original = source.GetOriginalColorSpace(bitmap.ColorSpace);
        BitmapColorSpace target = BitmapColorSpaceMapping.BuildTargetColorSpace(chosen, original.ToColorSpaceXyz());
        if (bitmap.ColorSpace == original)
        {
            if (original != target)
                colorSpaceOverride = target;
            return null;
        }

        // A proxy can be encoded in a different color space. Recover the original code values
        // at half-float precision before interpreting them with the chosen curve.
        colorSpaceOverride = target;
        return bitmap.Convert(BitmapColorType.RgbaF16, BitmapAlphaType.Premul, original);
    }

    public void DrawEllipse(Rect rect, Brush.Resource? fill, Pen.Resource? pen)
    {
        VerifyPixelOperation();
        VerifyCallbackResource(fill, nameof(fill));
        VerifyCallbackResource(pen, nameof(pen));
        bool strokeBeneath = pen != null && PenHelper.DrawsBeneathFill(pen);
        if (strokeBeneath)
            DrawEllipseStroke(rect, pen);

        ConfigureFillPaint(rect, fill);
        try
        {
            Canvas.DrawOval(rect.ToSKRect(), SharedFillPaint);
        }
        finally
        {
            SharedFillPaint.Shader = null;
        }

        if (!strokeBeneath)
            DrawEllipseStroke(rect, pen);
    }

    private void DrawEllipseStroke(Rect rect, Pen.Resource? pen)
    {
        if (pen != null && pen.Thickness != 0)
        {
            using (var builder = new SKPathBuilder())
            {
                builder.AddOval(rect.ToSKRect());
                using SKPath path = builder.Detach();
                DrawSKPath(path, pen);
            }
        }
    }

    public void DrawRectangle(Rect rect, Brush.Resource? fill, Pen.Resource? pen)
    {
        VerifyPixelOperation();
        VerifyCallbackResource(fill, nameof(fill));
        VerifyCallbackResource(pen, nameof(pen));
        bool strokeBeneath = pen != null && PenHelper.DrawsBeneathFill(pen);
        if (strokeBeneath)
            DrawRectangleStroke(rect, pen);

        ConfigureFillPaint(rect, fill);
        try
        {
            Canvas.DrawRect(rect.ToSKRect(), SharedFillPaint);
        }
        finally
        {
            SharedFillPaint.Shader = null;
        }

        if (!strokeBeneath)
            DrawRectangleStroke(rect, pen);
    }

    private void DrawRectangleStroke(Rect rect, Pen.Resource? pen)
    {
        if (pen != null && pen.Thickness != 0)
        {
            using (var builder = new SKPathBuilder())
            {
                builder.AddRect(rect.ToSKRect());
                using SKPath path = builder.Detach();
                DrawSKPath(path, pen);
            }
        }
    }

    // Beutl's libSkiaSharp sends a draw's color to a float target as floats (native/SkiaSharp/float-target-vertex-colors.patch),
    // but Skia builds glyph vertices with 8-bit colors. In the linear working space that rounds a dark text color to a step of
    // 1/255: sRGB 8, 13 and 17 all drew as 13 (#4288). So on the GPU a solid text color goes in a runtime shader, whose uniform
    // stays in floating point; layout(color) converts it from sRGB into the target's space. Skia folds a color shader back into
    // the paint's color, so that would not do. The CPU backend keeps paint colors in floats.
    private static readonly Lazy<SKRuntimeEffect> s_textColorEffect = new(() =>
        SKRuntimeEffect.CreateShader("layout(color) uniform half4 color; half4 main(float2 p) { return color; }", out string? errors)
        ?? throw new InvalidOperationException($"Failed to compile the text color shader: {errors}"));

    // Making the shader took most of a colored text draw, so text in one color shares one. Each thread keeps its
    // own, so they need no lock and no lease.
    [ThreadStatic]
    private static TextColorShaders? t_textColorShaders;

    private void KeepTextColorExact(SKPaint paint)
    {
        if (Canvas.Context != null) KeepTextColorExactOnGpu(paint);
    }

    // Also for text recorded into a picture: the recording canvas has no context, but a GPU canvas may replay it.
    internal static void KeepTextColorExactOnGpu(SKPaint paint)
    {
        // Only a solid color leaves the paint without a shader. Black and white channels stay exact in 8 bits at any alpha.
        SKColor color = paint.Color;
        if (paint.Shader != null
            || (IsBlackOrWhite(color.Red) && IsBlackOrWhite(color.Green) && IsBlackOrWhite(color.Blue)))
        {
            return;
        }

        // The paint keeps the alpha, which color glyphs go by, and the shader gives the color.
        paint.Color = new SKColor(255, 255, 255, color.Alpha);
        paint.Shader = (t_textColorShaders ??= new TextColorShaders()).Get(color);

        static bool IsBlackOrWhite(byte channel) => channel is 0 or 255;
    }

    /// <summary>The text color shaders a thread made last, at most <see cref="Capacity"/> of them.</summary>
    /// <remarks>
    /// A paint holds its own reference to the shader it draws with, so disposing an evicted one never takes it from
    /// a paint.
    /// </remarks>
    internal sealed class TextColorShaders
    {
        internal const int Capacity = 256;

        private readonly Dictionary<uint, LinkedListNode<(uint Color, SKShader Shader)>> _byColor = [];
        private readonly LinkedList<(uint Color, SKShader Shader)> _leastRecentlyUsed = new();

        public int Count => _byColor.Count;

        public SKShader Get(SKColor color)
        {
            // The shader takes the color without its alpha, which stays on the paint.
            uint key = (uint)color & 0x00FFFFFF;
            if (_byColor.TryGetValue(key, out LinkedListNode<(uint Color, SKShader Shader)>? cached))
            {
                if (cached != _leastRecentlyUsed.First)
                {
                    _leastRecentlyUsed.Remove(cached);
                    _leastRecentlyUsed.AddFirst(cached);
                }

                return cached.Value.Shader;
            }

            SKShader shader;
            using (var uniforms = new SKRuntimeEffectUniforms(s_textColorEffect.Value))
            {
                uniforms["color"] = new[] { color.Red / 255f, color.Green / 255f, color.Blue / 255f, 1f };
                shader = s_textColorEffect.Value.MakeShader(uniforms);
            }

            _byColor.Add(key, _leastRecentlyUsed.AddFirst((key, shader)));
            if (_byColor.Count > Capacity && _leastRecentlyUsed.Last is { } oldest)
            {
                _leastRecentlyUsed.RemoveLast();
                _byColor.Remove(oldest.Value.Color);
                oldest.Value.Shader.Dispose();
            }

            return shader;
        }
    }

    public void DrawText(FormattedText text, Brush.Resource? fill, Pen.Resource? pen)
    {
        VerifyPixelOperation();
        VerifyCallbackResource(text, nameof(text));
        VerifyCallbackResource(fill, nameof(fill));
        VerifyCallbackResource(pen, nameof(pen));
        float density = _currentDensity;
        SKTextBlob? textBlob = text.GetTextBlob(density);
        if (textBlob is null)
        {
            // Empty text shapes to no glyphs, so there is nothing to fill or stroke.
            return;
        }

        // At density 1 the canvas already draws in content space, so only a scaled draw changes its state.
        bool scaled = density != 1f;
        int count = scaled ? Canvas.Save() : 0;
        try
        {
            if (scaled)
                Canvas.SetMatrix((SKMatrix44)CreateDensityScaledContentTransform(density).ToSKMatrix());

            // The blob is shaped at device density, so its glyphs already span Bounds * density
            // under this CTM. Pass scale 1 so the density isn't applied twice to brush patterns.
            // Glyphs are positioned relative to their baseline, not the zero-origin layout rectangle.
            Rect brushBounds = text.ActualBounds * density;
            SKPath? stroke = pen != null && pen.Thickness > 0 ? text.GetStrokePath(density) : null;
            bool strokeBeneath = stroke != null && PenHelper.DrawsBeneathFill(pen!);
            if (strokeBeneath)
            {
                ConfigureStrokePaint(brushBounds, pen, scale: 1f);
                try
                {
                    Canvas.DrawPath(stroke!, SharedStrokePaint);
                }
                finally
                {
                    SharedStrokePaint.Shader = null;
                }
            }

            ConfigureFillPaint(brushBounds, fill, scale: 1f);
            try
            {
                KeepTextColorExact(SharedFillPaint);
                Canvas.DrawText(textBlob, 0, 0, SharedFillPaint);
            }
            finally
            {
                SharedFillPaint.Shader = null;
            }

            if (stroke != null && !strokeBeneath)
            {
                ConfigureStrokePaint(brushBounds, pen, scale: 1f);
                try
                {
                    Canvas.DrawPath(stroke, SharedStrokePaint);
                }
                finally
                {
                    SharedStrokePaint.Shader = null;
                }
            }
        }
        finally
        {
            if (scaled)
                Canvas.RestoreToCount(count);
        }
    }

    private Matrix CreateDensityScaledContentTransform(float density)
    {
        if (density == 1f || _currentBaseTransform.IsIdentity)
        {
            return _currentTransform;
        }

        if (!_currentBaseTransform.TryInvert(out Matrix inverseBase))
        {
            return _currentTransform;
        }

        Matrix logicalTransform = _currentTransform.Append(inverseBase);
        return Matrix.CreateScale(1f / density, 1f / density)
            .Append(logicalTransform)
            .Append(_currentBaseTransform);
    }

    internal void DrawSKPath(SKPath skPath, Pen.Resource? pen)
    {
        Rect rect = skPath.Bounds.ToGraphicsRect();

        if (pen != null && pen.Thickness > 0)
        {
            using SKPath strokePath = PenHelper.CreateStrokePath(skPath, pen, rect);
            DrawStrokePath(strokePath, rect, pen);
        }
    }

    // Draws a stroke PenHelper.CreateStrokePath made, with the pen's brush laid out on the bounds of the path it follows.
    internal void DrawStrokePath(SKPath strokePath, Rect bounds, Pen.Resource pen)
    {
        ConfigureStrokePaint(bounds, pen);
        try
        {
            Canvas.DrawPath(strokePath, SharedStrokePaint);
        }
        finally
        {
            SharedStrokePaint.Shader = null;
        }
    }

    public void DrawGeometry(Geometry.Resource geometry, Brush.Resource? fill, Pen.Resource? pen)
    {
        VerifyPixelOperation();
        VerifyCallbackResource(geometry, nameof(geometry));
        VerifyCallbackResource(fill, nameof(fill));
        VerifyCallbackResource(pen, nameof(pen));
        SKPath skPath = geometry.GetCachedPath();
        Rect rect = geometry.Bounds;
        SKPath? stroke = pen != null && pen.Thickness > 0 ? geometry.GetCachedStrokePath(pen) : null;
        bool strokeBeneath = stroke != null && PenHelper.DrawsBeneathFill(pen!);
        if (strokeBeneath)
        {
            ConfigureStrokePaint(rect, pen);
            try
            {
                Canvas.DrawPath(stroke!, SharedStrokePaint);
            }
            finally
            {
                SharedStrokePaint.Shader = null;
            }
        }

        if (fill != null || _directBlendMode is not null || _productRectangleCoverage)
        {
            ConfigureFillPaint(geometry.Bounds, fill);
            try
            {
                if (!TryDrawProductCoverageRectangle(geometry, SharedFillPaint))
                    Canvas.DrawPath(skPath, SharedFillPaint);
            }
            finally
            {
                SharedFillPaint.Shader = null;
            }
        }

        if (stroke != null && !strokeBeneath)
        {
            ConfigureStrokePaint(rect, pen);
            try
            {
                Canvas.DrawPath(stroke, SharedStrokePaint);
            }
            finally
            {
                SharedStrokePaint.Shader = null;
            }
        }
    }

    private bool TryDrawProductCoverageRectangle(Geometry.Resource geometry, SKPaint paint)
    {
        // Skia's path antialiasing may publish one-axis coverage at a fractional rectangle corner.
        // A Porter-Duff mask needs the geometric area product, because the same coverage is later
        // applied to every pixel in the isolated target-layer domain.
        if ((_directBlendMode != BlendMode.DstOut && !_productRectangleCoverage)
            || geometry.GetOriginal() is not RectGeometry
            || !IsAxisAlignedAffine(_currentTransform))
        {
            return false;
        }

        var rectangle = (RectGeometry.Resource)geometry;
        if (rectangle.Width <= 0 || rectangle.Height <= 0)
        {
            return true;
        }

        SKColor previousColor = paint.Color;
        SKShader? previousShader = paint.Shader;
        using SKShader? ownedSourceShader = previousShader is null
            ? SKShader.CreateColor(new SKColor(
                previousColor.Red,
                previousColor.Green,
                previousColor.Blue,
                255))
            : null;
        SKShader sourceShader = previousShader ?? ownedSourceShader!;
        using var uniforms = new SKRuntimeEffectUniforms(s_rectCoverageEffect.Value);
        using var children = new SKRuntimeEffectChildren(s_rectCoverageEffect.Value);
        uniforms["left"] = (float)geometry.Bounds.Left;
        uniforms["top"] = (float)geometry.Bounds.Top;
        uniforms["right"] = (float)geometry.Bounds.Right;
        uniforms["bottom"] = (float)geometry.Bounds.Bottom;
        uniforms["scaleX"] = MathF.Abs(_currentTransform.M11);
        uniforms["scaleY"] = MathF.Abs(_currentTransform.M22);
        children["src"] = sourceShader;
        using SKShader coverageShader = s_rectCoverageEffect.Value.MakeShader(uniforms, children);
        bool previousAntialias = paint.IsAntialias;
        try
        {
            paint.Color = new SKColor(255, 255, 255, previousColor.Alpha);
            paint.Shader = coverageShader;
            paint.IsAntialias = false;
            Canvas.DrawPaint(paint);
        }
        finally
        {
            paint.Shader = previousShader;
            paint.Color = previousColor;
            paint.IsAntialias = previousAntialias;
        }

        return true;
    }

    private static SKRuntimeEffect CreateRectCoverageEffect()
    {
        const string source =
            """
            uniform shader src;
            uniform float left;
            uniform float top;
            uniform float right;
            uniform float bottom;
            uniform float scaleX;
            uniform float scaleY;

            half4 main(float2 p)
            {
                float x = clamp((p.x - left) * scaleX + 0.5, 0.0, 1.0)
                    * clamp((right - p.x) * scaleX + 0.5, 0.0, 1.0);
                float y = clamp((p.y - top) * scaleY + 0.5, 0.0, 1.0)
                    * clamp((bottom - p.y) * scaleY + 0.5, 0.0, 1.0);
                return src.eval(p) * half(x * y);
            }
            """;
        return SKRuntimeEffect.CreateShader(source, out string? errorText)
               ?? throw new InvalidOperationException(
                   $"Failed to compile the rectangle coverage shader: {errorText}");
    }
}
