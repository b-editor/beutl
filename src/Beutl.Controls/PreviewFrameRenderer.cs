using Avalonia.Media.Imaging;
using Beutl.Configuration;
using Beutl.Graphics;
using SkiaSharp;
using BtlBitmap = Beutl.Media.Bitmap;
using PreviewDisplayMapping = Beutl.Media.PreviewDisplayMapping;
using PreviewGamutMapping = Beutl.Media.PreviewGamutMapping;

namespace Beutl.Controls;

// Shared SDR preview conversion for the editor and remote displays. Draw onto an untagged
// 8-bit surface: the shader already produces sRGB values.
internal static class PreviewFrameRenderer
{
    // A color filter is immutable and may be shared, but SkiaSharp paints must stay on one thread, and the
    // mobile preview draws bands in parallel, so each draw makes its own paint.
    private static readonly SKColorFilter s_linearToSrgb = SKColorFilter.CreateLinearToSrgbGamma();

    private static readonly SKRuntimeEffect? s_toneMappingEffect;

    private static readonly float[] s_displayMapping;

    static PreviewFrameRenderer()
    {
        // The 8-bit surface holds nothing above 1.0 or outside sRGB, so FitToDisplay rolls values off into that and
        // fits colors into sRGB, the working space itself.
        PreviewDisplayMapping mapping = PreviewDisplayMapping.For(1f);
        s_displayMapping = [mapping.Knee, mapping.Ks, mapping.MaxLum, mapping.SourcePq];

        string sksl = $$"""
            uniform shader src;
            uniform float exposure;
            uniform int tmOperator;
            uniform float4 displayMapping;

            float3 linearToSrgb(float3 c) {
                float3 lo = c * 12.92;
                float3 hi = 1.055 * pow(max(c, float3(0.0)), float3(1.0/2.4)) - 0.055;
                return mix(lo, hi, step(float3(0.0031308), c));
            }

            float3 reinhard(float3 c) {
                return c / (1.0 + c);
            }

            float3 aces(float3 c) {
                const float a = 2.51;
                const float b = 0.03;
                const float cc = 2.43;
                const float d = 0.59;
                const float e = 0.14;
                return clamp((c * (a * c + b)) / (c * (cc * c + d) + e), 0.0, 1.0);
            }

            float3 hable_partial(float3 x) {
                const float A = 0.15;
                const float B = 0.50;
                const float C = 0.10;
                const float D = 0.20;
                const float E = 0.02;
                const float F = 0.30;
                return ((x * (A*x + C*B) + D*E) / (x * (A*x + B) + D*F)) - E/F;
            }

            float3 hable(float3 c) {
                float3 W = float3(11.2);
                return hable_partial(c) / hable_partial(W);
            }

            {{PreviewDisplayMapping.ShaderSource}}

            {{PreviewGamutMapping.ShaderSource}}

            half4 main(float2 coord) {
                half4 c = src.eval(coord);
                float alpha = c.a;
                if (alpha <= 0.0001) return half4(0.0);

                float3 rgb = c.rgb / alpha;
                rgb *= exp2(exposure);

                if (tmOperator == 1) {
                    rgb = reinhard(max(rgb, float3(0.0)));
                } else if (tmOperator == 2) {
                    rgb = aces(max(rgb, float3(0.0)));
                } else if (tmOperator == 3) {
                    rgb = hable(max(rgb, float3(0.0)));
                } else if (tmOperator == 4) {
                    float lum = gamutLuminance(rgb.r, rgb.g, rgb.b);
                    rgb = lum + (rgb - lum) * gamutSaturation(rgb.r, rgb.g, rgb.b, lum);
                    rgb *= displayMapGain(max(rgb.r, max(rgb.g, rgb.b)),
                        displayMapping.x, displayMapping.y, displayMapping.z, displayMapping.w);
                }

                rgb = clamp(rgb, 0.0, 1.0);
                rgb = linearToSrgb(rgb);

                return half4(half3(rgb * alpha), half(alpha));
            }
            """;

        s_toneMappingEffect = SKRuntimeEffect.CreateShader(sksl, out _);
    }

    internal static void Draw(SKCanvas canvas, BtlBitmap bitmap, SKRect sourceRect, SKRect destRect,
        BitmapInterpolationMode interpolationMode, UIToneMappingOperator tmOperator, float tmExposure)
    {
        using var image = bitmap.CreateImageWithoutCopy();
        Draw(canvas, image, sourceRect, destRect, interpolationMode, tmOperator, tmExposure);
    }

    internal static void Draw(SKCanvas canvas, SKImage? image, SKRect sourceRect, SKRect destRect,
        BitmapInterpolationMode interpolationMode, UIToneMappingOperator tmOperator, float tmExposure)
    {
        if (image == null)
            return;

        var sampling = interpolationMode switch
        {
            BitmapInterpolationMode.None => SKSamplingOptions.Default,
            BitmapInterpolationMode.LowQuality => new SKSamplingOptions(SKFilterMode.Linear),
            BitmapInterpolationMode.MediumQuality =>
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear),
            BitmapInterpolationMode.HighQuality => new SKSamplingOptions(SKCubicResampler.Mitchell),
            _ => new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
        };

        // Nothing here shows HDR, so Auto clips as SDR exports do.
        tmOperator = tmOperator.Resolve(showsHdr: false);
        bool isLinear = image.ColorSpace?.GammaIsLinear == true;
        bool needsToneMapping = isLinear && tmOperator != UIToneMappingOperator.None && s_toneMappingEffect != null;

        // Cubic image sampling clamps RGB to alpha before the tone mapper can see HDR values.
        if (needsToneMapping && sampling.UseCubic)
            sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

        var context = canvas.Context as GRContext;
        // A GPU shader cannot sample a frame larger than the GPU's textures, so that one is tone mapped in main memory.
        if (needsToneMapping && context is not null
            && Math.Max(image.Width, image.Height) > context.MaxTextureSize)
        {
            DrawThroughMainMemory(canvas, image, sourceRect, destRect, interpolationMode, tmOperator, tmExposure);
            return;
        }

        // Skia builds the mipmaps of an image in main memory on the CPU, hundreds of milliseconds for a 1920 x 1080
        // half-float frame, and leaves those of a texture to the GPU. So a GPU canvas draws from an upload of the
        // frame, which reads its pixels before this call returns and gives null if the upload fails.
        using SKImage? texture = context is not null && sampling.Mipmap != SKMipmapMode.None && !image.IsTextureBacked
            ? image.ToTextureImage(context, mipmapped: false)
            : null;
        SKImage drawn = texture ?? image;

        if (needsToneMapping)
        {
            float scaleX = sourceRect.Width / destRect.Width;
            float scaleY = sourceRect.Height / destRect.Height;
            float transX = sourceRect.Left - destRect.Left * scaleX;
            float transY = sourceRect.Top - destRect.Top * scaleY;
            var localMatrix = SKMatrix.CreateScaleTranslation(1 / scaleX, 1 / scaleY, transX, transY);

            using var imageShader = drawn.ToShader(
                SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                sampling, localMatrix);
            using var uniforms = new SKRuntimeEffectUniforms(s_toneMappingEffect!);
            uniforms["exposure"] = tmExposure;
            uniforms["tmOperator"] = (int)tmOperator;
            uniforms["displayMapping"] = s_displayMapping;

            using var children = new SKRuntimeEffectChildren(s_toneMappingEffect!);
            children["src"] = imageShader;

            using var finalShader = s_toneMappingEffect!.MakeShader(uniforms, children);
            using var paint = BitmapView.CreatePreviewPaint(null);
            paint.Shader = finalShader;
            canvas.DrawRect(destRect, paint);
        }
        else
        {
            using var paint = BitmapView.CreatePreviewPaint(isLinear ? s_linearToSrgb : null);
            canvas.DrawImage(drawn, sourceRect, destRect, sampling, paint);
        }
    }

    // Draws the destination's visible part onto a surface in main memory, pixel for pixel, and that picture onto the
    // canvas.
    private static void DrawThroughMainMemory(SKCanvas canvas, SKImage image, SKRect sourceRect, SKRect destRect,
        BitmapInterpolationMode interpolationMode, UIToneMappingOperator tmOperator, float tmExposure)
    {
        SKMatrix matrix = canvas.TotalMatrix;
        SKRectI bounds = SKRectI.Ceiling(matrix.MapRect(destRect), outwards: true);
        bounds.Intersect(canvas.DeviceClipBounds);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        using var surface = SKSurface.Create(
            new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null)
            return;

        surface.Canvas.Translate(-bounds.Left, -bounds.Top);
        surface.Canvas.Concat(in matrix);
        Draw(surface.Canvas, image, sourceRect, destRect, interpolationMode, tmOperator, tmExposure);
        using SKImage picture = surface.Snapshot();
        canvas.Save();
        canvas.ResetMatrix();
        canvas.DrawImage(picture, bounds.Left, bounds.Top, SKSamplingOptions.Default, null);
        canvas.Restore();
    }
}
