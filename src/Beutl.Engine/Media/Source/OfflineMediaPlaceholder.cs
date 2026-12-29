using SkiaSharp;

namespace Beutl.Media.Source;

internal static class OfflineMediaPlaceholder
{
    private static readonly Lazy<SKBitmap> s_bitmap = new(CreateSharedBitmap);
    private static readonly Lazy<SKBitmap> s_empty = new(CreateEmptyBitmap);

    public static PixelSize Size => new(320, 180);

    // Tells of a file that it is still to come, such as from another computer. Called on any thread.
    public static Func<string, bool>? IsExpected { get; set; }

    // Nothing is wrong with a file that is expected, so nothing is shown in its place. Each resource owns its wrapper, while the
    // identical pixels live for the process.
    public static Bitmap CreateBitmap(Uri? uri)
        => Bitmap.FromFixedLayout((uri is { IsFile: true } && IsExpected?.Invoke(uri.LocalPath) == true ? s_empty : s_bitmap).Value, ownsData: false);

    private static SKBitmap CreateEmptyBitmap()
    {
        var bitmap = new SKBitmap(Size.Width, Size.Height);
        bitmap.Erase(SKColors.Transparent);
        bitmap.SetImmutable();
        return bitmap;
    }

    private static SKBitmap CreateSharedBitmap()
    {
        var bitmap = new SKBitmap(Size.Width, Size.Height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(18, 18, 18));
        using var paint = new SKPaint { Color = new SKColor(205, 45, 45), StrokeWidth = 6, IsAntialias = true };
        canvas.DrawLine(110, 40, 210, 140, paint);
        canvas.DrawLine(210, 40, 110, 140, paint);
        paint.Style = SKPaintStyle.Stroke;
        canvas.DrawRect(3, 3, Size.Width - 6, Size.Height - 6, paint);
        bitmap.SetImmutable();
        return bitmap;
    }
}
