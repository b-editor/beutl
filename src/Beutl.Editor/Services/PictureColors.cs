using System.Numerics;
using Beutl.Media;
using Beutl.Media.Pixel;

namespace Beutl.Editor.Services;

/// <summary>Reads the colors of a picture that a renderer has drawn: linear sRGB, not premultiplied.</summary>
internal static class PictureColors
{
    // Less coverage than this is no color of the picture.
    private const float MinAlpha = 0.5f;

    /// <summary>The colors of a grid of its pixels, without those that are transparent.</summary>
    public static Vector3[] ReadGrid(Bitmap bitmap, int maxCount = 16000)
    {
        using Bitmap? converted = Convert(bitmap);
        Bitmap read = converted ?? bitmap;
        int step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt((double)read.Width * read.Height / maxCount)));
        var colors = new List<Vector3>();
        for (int y = step / 2; y < read.Height; y += step)
        {
            ReadOnlySpan<RgbaF16> row = read.GetRow<RgbaF16>(y);
            for (int x = step / 2; x < read.Width; x += step)
            {
                Vector4 pixel = ToVector(row[x]);
                if (pixel.W >= MinAlpha) colors.Add(Straight(pixel));
            }
        }

        return [.. colors];
    }

    /// <summary>
    /// The mean color around a place, given as fractions of the picture, or null where it is mostly transparent.
    /// </summary>
    public static Vector3? ReadAt(Bitmap bitmap, Vector2 place)
    {
        using Bitmap? converted = Convert(bitmap);
        Bitmap read = converted ?? bitmap;
        int radius = Math.Max(1, (int)MathF.Round(Math.Max(read.Width, read.Height) * 0.0065f));
        int left = (int)(place.X * read.Width), top = (int)(place.Y * read.Height);
        Vector4 sum = default;
        int count = 0;
        for (int y = Math.Max(0, top - radius); y <= Math.Min(read.Height - 1, top + radius); y++)
        {
            ReadOnlySpan<RgbaF16> row = read.GetRow<RgbaF16>(y);
            for (int x = Math.Max(0, left - radius); x <= Math.Min(read.Width - 1, left + radius); x++)
            {
                sum += ToVector(row[x]);
                count++;
            }
        }

        return count > 0 && sum.W / count >= MinAlpha ? Straight(sum) : null;
    }

    // Renderers give this format, and nothing is copied then.
    private static Bitmap? Convert(Bitmap bitmap)
        => bitmap.ColorType == BitmapColorType.RgbaF16 && bitmap.AlphaType == BitmapAlphaType.Premul
            && bitmap.ColorSpace == BitmapColorSpace.LinearSrgb
            ? null
            : bitmap.Convert(BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);

    private static Vector4 ToVector(RgbaF16 pixel) => new((float)pixel.R, (float)pixel.G, (float)pixel.B, (float)pixel.A);

    private static Vector3 Straight(Vector4 premultiplied)
        => Vector3.Max(new Vector3(premultiplied.X, premultiplied.Y, premultiplied.Z) / premultiplied.W, Vector3.Zero);
}
