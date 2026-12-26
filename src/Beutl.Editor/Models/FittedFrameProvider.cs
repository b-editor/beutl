using System.Numerics;
using Beutl.Extensibility;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Models;

/// <summary>How the frames of a scene fill an output of another aspect ratio.</summary>
internal enum FrameFitMode
{
    /// <summary>The whole frame with black bars, which the encoder adds.</summary>
    Letterbox,

    /// <summary>The middle of the frame, as large as the output's aspect ratio allows.</summary>
    Crop,

    /// <summary>The whole frame over a blurred copy of it that fills the output.</summary>
    BlurredBackground,
}

/// <summary>Fits the frames of an export into an output of another aspect ratio before the encoder gets them.</summary>
internal sealed class FittedFrameProvider(IFrameProvider source, PixelSize output, FrameFitMode mode) : IFrameProvider
{
    // The background is blurred at this width, which is enough for what is blurred that much, and quick.
    private const int BackgroundWidth = 90;

    public long FrameCount => source.FrameCount;

    public Rational FrameRate => source.FrameRate;

    /// <summary>The size of the frames that the encoder gets for a scene of <paramref name="frame"/>.</summary>
    public static PixelSize GetSize(PixelSize frame, PixelSize output, FrameFitMode mode)
    {
        if (mode == FrameFitMode.Letterbox || output.Width <= 0 || output.Height <= 0) return frame;
        if (mode == FrameFitMode.BlurredBackground) return output;

        double aspect = (double)output.Width / output.Height;
        int width = Math.Min(frame.Width, (int)Math.Round(frame.Height * aspect));
        int height = Math.Min(frame.Height, (int)Math.Round(frame.Width / aspect));
        // With a rounded shape the encoder would add bars of a pixel. The next smaller size of the very shape has none, and is
        // near for the usual shapes.
        int divisor = (int)BigInteger.GreatestCommonDivisor(output.Width, output.Height);
        int steps = Math.Min(width / (output.Width / divisor), height / (output.Height / divisor));
        var exact = new PixelSize(output.Width / divisor * steps, output.Height / divisor * steps);
        return exact.Width >= width * 0.97 ? exact : new PixelSize(Math.Max(1, width), Math.Max(1, height));
    }

    public async ValueTask<Bitmap?> ReadNextFrame()
    {
        Bitmap? frame = await source.ReadNextFrame();
        if (frame is null) return null;

        using (frame)
            return Fit(frame, output, mode);
    }

    // The export disposes the frames of the scene itself.
    public void Dispose()
    {
    }

    internal static Bitmap Fit(Bitmap frame, PixelSize output, FrameFitMode mode)
    {
        PixelSize size = GetSize(new PixelSize(frame.Width, frame.Height), output, mode);
        SKBitmap picture = frame.SKBitmap;
        var fitted = new SKBitmap(picture.Info.WithSize(size.Width, size.Height));
        using (var canvas = new SKCanvas(fitted))
        {
            if (mode == FrameFitMode.Crop)
            {
                using var copy = new SKPaint { BlendMode = SKBlendMode.Src };
                canvas.DrawBitmap(picture, (size.Width - picture.Width) / 2, (size.Height - picture.Height) / 2, copy);
            }
            else
            {
                DrawOverItself(canvas, picture, size);
            }
        }

        return Bitmap.FromFixedLayout(fitted);
    }

    private static void DrawOverItself(SKCanvas canvas, SKBitmap picture, PixelSize size)
    {
        using SKImage image = SKImage.FromBitmap(picture);
        SKImageInfo small = picture.Info.WithSize(
            BackgroundWidth, Math.Max(1, (int)Math.Round((double)BackgroundWidth * size.Height / size.Width)));
        using var background = new SKBitmap(small);
        using (var blur = new SKCanvas(background))
        using (var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(4, 4, SKShaderTileMode.Clamp) })
        {
            blur.Clear(SKColors.Black);
            blur.DrawImage(image, Cover(picture, small.Width, small.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        }

        canvas.Clear(SKColors.Black);
        using SKImage behind = SKImage.FromBitmap(background);
        using (var dim = new SKPaint { ColorFilter = SKColorFilter.CreateBlendMode(new SKColor(0, 0, 0, 90), SKBlendMode.SrcOver) })
            canvas.DrawImage(behind, new SKRect(0, 0, size.Width, size.Height), new SKSamplingOptions(SKCubicResampler.CatmullRom), dim);

        float scale = Math.Min((float)size.Width / picture.Width, (float)size.Height / picture.Height);
        float width = picture.Width * scale;
        float height = picture.Height * scale;
        canvas.DrawImage(
            image, SKRect.Create((size.Width - width) / 2, (size.Height - height) / 2, width, height),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
    }

    private static SKRect Cover(SKBitmap picture, float width, float height)
    {
        float scale = Math.Max(width / picture.Width, height / picture.Height);
        float w = picture.Width * scale;
        float h = picture.Height * scale;
        return SKRect.Create((width - w) / 2, (height - h) / 2, w, h);
    }
}
