using SkiaSharp;

namespace Beutl.AgentToolkit.Browser;

// Cuts the picture of a viewport to the region asked for and makes it small enough to look at.
internal static class ScreenshotEncoder
{
    internal const string MimeType = "image/jpeg";
    private const int Quality = 90;

    /// <param name="picture">The encoded picture of the whole viewport, in whatever resolution the engine drew it.</param>
    /// <param name="region">What to keep, in CSS pixels of the viewport.</param>
    /// <param name="maxSize">The longest edge of the result.</param>
    /// <param name="cssResolution">Whether one image pixel is never less than one CSS pixel.</param>
    internal static (byte[] Data, int Width, int Height) Encode(
        byte[] picture,
        BrowserRect region,
        int viewportWidth,
        int viewportHeight,
        int maxSize,
        bool cssResolution
    )
    {
        using SKImage image = SKImage.FromEncodedData(picture)
            ?? throw new IOException("The web view's picture could not be read.");
        double density = image.Width / (double)viewportWidth;
        double verticalDensity = image.Height / (double)viewportHeight;
        var source = SKRect.Create(
            (float)(region.X * density),
            (float)(region.Y * verticalDensity),
            (float)(region.Width * density),
            (float)(region.Height * verticalDensity)
        );
        double scale = Math.Min(1, maxSize / (double)Math.Max(source.Width, source.Height));
        if (cssResolution)
            scale = Math.Min(scale, 1 / density);

        int width = Math.Max(1, (int)Math.Round(source.Width * scale));
        int height = Math.Max(1, (int)Math.Round(source.Height * scale));
        // The engine tags its picture with the display's color space.
        using SKColorSpace srgb = SKColorSpace.CreateSrgb();
        using var surface = SKSurface.Create(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, srgb)
        );
        surface.Canvas.Clear(SKColors.White);
        surface.Canvas.DrawImage(
            image,
            source,
            new SKRect(0, 0, width, height),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
        );
        using SKImage result = surface.Snapshot();
        using SKData data = result.Encode(SKEncodedImageFormat.Jpeg, Quality)
            ?? throw new IOException("The screenshot could not be encoded.");
        return (data.ToArray(), width, height);
    }
}
