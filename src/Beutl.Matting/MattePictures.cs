using System.Buffers.Binary;
using System.Security.Cryptography;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Matting;

// Makes what the models look at out of what Beutl decodes and draws.
internal static class MattePictures
{
    private static readonly SKColorSpace s_srgb = SKColorSpace.CreateSrgb();

    // An opaque copy in sRGB, no larger than the models need. What is transparent becomes gray, which is a background to every model.
    public static SKBitmap Create(Bitmap picture)
    {
        float scale = Math.Min(1f, IMatteModel.MaxPictureSide / (float)Math.Max(picture.Width, picture.Height));
        return Draw(
            picture.SKBitmap, Math.Max(1, (int)MathF.Round(picture.Width * scale)), Math.Max(1, (int)MathF.Round(picture.Height * scale)));
    }

    public static SKBitmap Scale(SKBitmap picture, int width, int height) => Draw(picture, width, height);

    // What a picture shows, so that the same one gets the matte that it had before.
    public static UInt128 GetKey(SKBitmap picture)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(picture.GetPixelSpan(), hash);
        return BinaryPrimitives.ReadUInt128LittleEndian(hash) ^ (uint)picture.Width;
    }

    private static SKBitmap Draw(SKBitmap source, int width, int height)
    {
        var result = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, s_srgb));
        using var canvas = new SKCanvas(result);
        using SKImage image = SKImage.FromBitmap(source);
        canvas.Clear(new SKColor(128, 128, 128));
        canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return result;
    }
}
