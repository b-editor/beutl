using System.Numerics;
using System.Reactive.Disposables;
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
    private const int BackgroundWidth = 45;

    public long FrameCount => source.FrameCount;

    public Rational FrameRate => source.FrameRate;

    /// <summary>The size of the frames that the encoder gets for a scene of <paramref name="frame"/>.</summary>
    public static PixelSize GetSize(PixelSize frame, PixelSize output, FrameFitMode mode)
    {
        if (mode == FrameFitMode.Letterbox || output.Width <= 0 || output.Height <= 0) return frame;
        if (mode == FrameFitMode.BlurredBackground) return output;

        double aspect = (double)output.Width / output.Height;
        int width = Math.Clamp((int)Math.Round(frame.Height * aspect), 1, frame.Width);
        int height = Math.Clamp((int)Math.Round(frame.Width / aspect), 1, frame.Height);
        // With a rounded shape the encoder would add bars of a pixel. The next smaller size of the very shape has none, and is
        // near for the usual shapes.
        int divisor = (int)BigInteger.GreatestCommonDivisor(output.Width, output.Height);
        int steps = Math.Min(width / (output.Width / divisor), height / (output.Height / divisor));
        var exact = new PixelSize(output.Width / divisor * steps, output.Height / divisor * steps);
        return exact.Width >= width * 0.97 ? exact : new PixelSize(width, height);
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
        if (mode == FrameFitMode.Crop)
        {
            using var canvas = new SKCanvas(fitted);
            using var copy = new SKPaint { BlendMode = SKBlendMode.Src };
            canvas.DrawBitmap(picture, (size.Width - picture.Width) / 2, (size.Height - picture.Height) / 2, SKSamplingOptions.Default, copy);
        }
        else
        {
            DrawOverItself(fitted, picture);
        }

        return Bitmap.FromFixedLayout(fitted);
    }

    // Filters, mipmaps and cubic sampling take Skia many times as long as plain linear sampling, and every frame of the export waits
    // for this. So only the tiny picture that is blurred gets a filter, and the large ones are scaled by no more than two at a time.
    private static void DrawOverItself(SKBitmap fitted, SKBitmap picture)
    {
        var small = new SKSizeI(BackgroundWidth, Math.Max(1, (int)Math.Round((double)BackgroundWidth * fitted.Height / fitted.Width)));
        SKRect place = Center(picture, fitted.Width, fitted.Height, Math.Min);
        SKRect cover = Center(picture, small.Width, small.Height, Math.Max);
        using SKPixmap pixels = picture.PeekPixels();
        using SKImage whole = SKImage.FromPixels(pixels);
        using var scaled = new CompositeDisposable();
        SKImage frame = Halve(whole, place.Width);
        using var blurred = new SKBitmap(picture.Info.WithSize(small.Width, small.Height));
        using (var canvas = new SKCanvas(blurred))
        using (var paint = new SKPaint
        {
            ImageFilter = SKImageFilter.CreateBlur(2, 2, SKShaderTileMode.Clamp),
            ColorFilter = SKColorFilter.CreateBlendMode(new SKColor(0, 0, 0, 90), SKBlendMode.SrcOver),
        })
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawImage(Halve(frame, cover.Width), cover, new SKSamplingOptions(SKFilterMode.Linear), paint);
        }

        using SKImage tiny = SKImage.FromBitmap(blurred);
        SKImage behind = tiny;
        while (behind.Width * 2 < fitted.Width) behind = Scale(behind, behind.Width * 2, behind.Height * 2);
        Draw(fitted, behind, new SKRect(0, 0, fitted.Width, fitted.Height), SKColors.Black);
        Draw(fitted, frame, place);

        // Until it is less than twice as wide as it will show.
        SKImage Halve(SKImage image, float width)
        {
            while (image.Width >= width * 2 && image.Width > 1 && image.Height > 1) image = Scale(image, image.Width / 2, image.Height / 2);
            return image;
        }

        SKImage Scale(SKImage image, int width, int height)
        {
            using var bitmap = new SKBitmap(image.Info.WithSize(width, height));
            Draw(bitmap, image, new SKRect(0, 0, width, height), SKColors.Transparent);
            // The image shares its pixels then.
            bitmap.SetImmutable();
            var result = SKImage.FromBitmap(bitmap);
            scaled.Add(result);
            return result;
        }
    }

    // The picture in the middle, as large as it is to be inside of the size or around it.
    private static SKRect Center(SKBitmap picture, float width, float height, Func<float, float, float> pick)
    {
        float scale = pick(width / picture.Width, height / picture.Height);
        float w = picture.Width * scale;
        float h = picture.Height * scale;
        return SKRect.Create((width - w) / 2, (height - h) / 2, w, h);
    }

    // Over the color, or over what is there. Skia draws on one core, so each gets some of the rows.
    private static void Draw(SKBitmap target, SKImage image, SKRect place, SKColor? ground = null)
    {
        const int Rows = 64;
        SKImageInfo info = target.Info;
        Parallel.For(0, (info.Height + Rows - 1) / Rows, part =>
        {
            int top = part * Rows;
            using var rows = new SKBitmap();
            rows.InstallPixels(info.WithSize(info.Width, Math.Min(Rows, info.Height - top)), target.GetAddress(0, top), target.RowBytes);
            using var canvas = new SKCanvas(rows);
            if (ground is { } color) canvas.Clear(color);
            canvas.Translate(0, -top);
            canvas.DrawImage(image, place, new SKSamplingOptions(SKFilterMode.Linear));
        });
    }
}
