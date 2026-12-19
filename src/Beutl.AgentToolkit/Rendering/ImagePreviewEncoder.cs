using SkiaSharp;

namespace Beutl.AgentToolkit.Rendering;

internal static class ImagePreviewEncoder
{
    public const int DefaultMaxLongEdge = 768;

    // For a PNG that is read back once, such as a storyboard still or its contact sheet. Skia writes zlib level 6
    // with every filter tried on every row unless told otherwise. Level 1 with the Sub filter alone encodes in a fifth
    // to a tenth of the time to a file a little larger, with the same pixels.
    public static readonly SKPngEncoderOptions FastPngOptions = new(SKPngEncoderFilterFlags.Sub, 1);

    public static byte[] EncodePngFile(string path, int maxLongEdge = DefaultMaxLongEdge)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using SKBitmap bitmap = Decode(path);
        return EncodeBitmapToPng(bitmap, maxLongEdge);
    }

    public static byte[] EncodeBitmapToPng(SKBitmap bitmap, int maxLongEdge = DefaultMaxLongEdge)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            throw new ArgumentException("Bitmap dimensions must be positive.", nameof(bitmap));
        }

        double scale = ResolveScale(bitmap.Width, bitmap.Height, maxLongEdge);
        if (scale >= 1)
        {
            using SKImage image = SKImage.FromBitmap(bitmap);
            return EncodeImageToPng(image);
        }

        int width = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
        int height = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawBitmap(bitmap, new SKRect(0, 0, width, height), SKSamplingOptions.Default);
        return EncodeSurfaceToPng(surface);
    }

    // options null keeps Skia's default PNG encoding.
    public static byte[] EncodeSurfaceToPng(SKSurface surface, SKPngEncoderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        using SKImage image = surface.Snapshot();
        return options is { } png ? EncodeImageToPng(image, png) : EncodeImageToPng(image);
    }

    private static SKBitmap Decode(string path)
    {
        SKBitmap? bitmap = SKBitmap.Decode(path);
        if (bitmap is null)
        {
            throw new IOException($"Failed to read PNG image '{path}'.");
        }

        return bitmap;
    }

    private static byte[] EncodeImageToPng(SKImage image)
    {
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new IOException("Failed to encode PNG image.");
        return data.ToArray();
    }

    private static byte[] EncodeImageToPng(SKImage image, SKPngEncoderOptions options)
    {
        using SKPixmap pixmap = image.PeekPixels()
            ?? throw new IOException("Failed to read the pixels of a PNG image.");
        using SKData data = pixmap.Encode(options)
            ?? throw new IOException("Failed to encode PNG image.");
        return data.ToArray();
    }

    private static double ResolveScale(int width, int height, int maxLongEdge)
    {
        if (maxLongEdge <= 0)
        {
            return 1;
        }

        int longEdge = Math.Max(width, height);
        return longEdge <= maxLongEdge ? 1 : maxLongEdge / (double)longEdge;
    }
}
