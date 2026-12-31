using Beutl.Graphics.Rendering;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Models;

// A small picture of what an export writes: a frame of the scene as the export would fit it into the output.
internal static class ExportPicture
{
    private const float Width = 808;

    // For the renderer of a scene of this size.
    public static float GetScale(PixelSize scene) => Math.Min(1, Width / Math.Max(1, scene.Width));

    // The start of a whole scene is often still empty.
    public static MediaTime GetTime(TimeRange range, bool isPart)
        => isPart ? range.Start : range.Start + new MediaTime(range.Duration.Flicks / 3);

    // On the render thread.
    public static Bitmap Draw(SceneRenderer renderer, MediaTime time, PixelSize output, FrameFitMode fit)
    {
        renderer.Render(renderer.Compositor.EvaluateGraphics(time));
        using Bitmap frame = renderer.Snapshot();
        return Fit(frame, output, fit);
    }

    // A frame in the shape of the output.
    public static Bitmap Fit(Bitmap frame, PixelSize output, FrameFitMode fit)
    {
        using Bitmap shown = frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        return fit == FrameFitMode.Letterbox
            ? AddBars(shown, output)
            : FittedFrameProvider.Fit(shown, new PixelSize(output.Width / 2, output.Height / 2), fit);
    }

    // The whole frame in the shape of the output. The export leaves the bars to the encoder.
    private static Bitmap AddBars(Bitmap frame, PixelSize output)
    {
        double shape = (double)output.Width / output.Height / ((double)frame.Width / frame.Height);
        // A pixel more or less comes from the rounding.
        if (!(Math.Abs(shape - 1) > 0.01)) return frame.Clone();

        float scale = Math.Min(1, Width / Math.Max(output.Width, output.Height));
        SKBitmap picture = frame.SKBitmap;
        var whole = new SKBitmap(picture.Info.WithSize(
            Math.Max(1, (int)Math.Round(output.Width * scale)), Math.Max(1, (int)Math.Round(output.Height * scale))));
        using (var canvas = new SKCanvas(whole))
        using (SKImage image = SKImage.FromBitmap(picture))
        {
            float fit = Math.Min((float)whole.Width / picture.Width, (float)whole.Height / picture.Height);
            var size = new SKSize(picture.Width * fit, picture.Height * fit);
            canvas.Clear(SKColors.Black);
            canvas.DrawImage(
                image, SKRect.Create((whole.Width - size.Width) / 2, (whole.Height - size.Height) / 2, size.Width, size.Height),
                new SKSamplingOptions(SKFilterMode.Linear));
        }

        return Bitmap.FromFixedLayout(whole);
    }
}
