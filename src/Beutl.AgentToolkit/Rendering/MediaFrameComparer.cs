using Beutl.Media;
using SkiaSharp;

namespace Beutl.AgentToolkit.Rendering;

internal sealed record MediaFrameMeasurement(
    double StructuralSimilarity,
    double MeanAbsoluteDelta,
    double ChangedPixelRatio,
    StillFrameVisibilityAnalysis SceneVisibility,
    StillFrameVisibilityAnalysis ReferenceVisibility
);

internal static class MediaFrameComparer
{
    // Where a picture of the given size lands in the canvas: scaled to fit, centered.
    internal static PixelRect FitInto(PixelSize picture, PixelSize canvas)
    {
        double scale = Math.Min(canvas.Width / (double)picture.Width, canvas.Height / (double)picture.Height);
        int width = Math.Max(1, (int)Math.Round(picture.Width * scale, MidpointRounding.AwayFromZero));
        int height = Math.Max(1, (int)Math.Round(picture.Height * scale, MidpointRounding.AwayFromZero));
        if (Math.Abs(width - canvas.Width) <= 2)
        {
            width = canvas.Width;
        }

        if (Math.Abs(height - canvas.Height) <= 2)
        {
            height = canvas.Height;
        }

        width = Math.Min(width, canvas.Width);
        height = Math.Min(height, canvas.Height);
        int x = (canvas.Width - width) / 2;
        int y = (canvas.Height - height) / 2;
        return new PixelRect(x, y, width, height);
    }

    internal static Bitmap ToMeasurable(Bitmap source, PixelRect sourceRect, PixelSize size)
    {
        ArgumentNullException.ThrowIfNull(source);
        var skBitmap = new SKBitmap(
            new SKImageInfo(
                size.Width,
                size.Height,
                SKColorType.RgbaF16,
                SKAlphaType.Premul,
                BitmapColorSpace.LinearSrgb.SKColorSpace
            )
        );
        try
        {
            using var canvas = new SKCanvas(skBitmap);
            using SKImage? image = source.CreateImageWithoutCopy()
                ?? throw new InvalidOperationException("The source bitmap cannot be drawn as an image.");
            using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
            var sourceBounds = new SKRect(sourceRect.X, sourceRect.Y, sourceRect.Right, sourceRect.Bottom);
            var destinationBounds = new SKRect(0, 0, size.Width, size.Height);
            SKSamplingOptions sampling =
                sourceRect.Width == size.Width && sourceRect.Height == size.Height
                    ? SKSamplingOptions.Default
                    : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
            canvas.DrawImage(image, sourceBounds, destinationBounds, sampling, paint);
            return new Bitmap(skBitmap);
        }
        catch
        {
            skBitmap.Dispose();
            throw;
        }
    }

    internal static MediaFrameMeasurement Measure(Bitmap scene, Bitmap reference, int pixelDeltaThreshold)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(reference);
        if (scene.Width != reference.Width || scene.Height != reference.Height)
        {
            throw new InvalidOperationException("Compared frames must have matching sizes.");
        }

        MotionVariationPair difference = FrameDifferenceAnalyzer.CompareBitmaps(
            MediaTime.Zero,
            scene,
            MediaTime.Zero,
            reference,
            pixelDeltaThreshold
        );
        double structuralSimilarity = MeasureStructuralSimilarity(scene, reference);
        StillFrameVisibilityAnalysis sceneVisibility = StillRenderer.AnalyzeFrameVisibility(scene);
        StillFrameVisibilityAnalysis referenceVisibility = StillRenderer.AnalyzeFrameVisibility(reference);
        return new MediaFrameMeasurement(
            structuralSimilarity,
            difference.MeanAbsoluteDelta,
            difference.ChangedPixelRatio,
            sceneVisibility,
            referenceVisibility
        );
    }

    internal static double MeasureStructuralSimilarity(Bitmap first, Bitmap second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.Width != second.Width || first.Height != second.Height)
        {
            throw new InvalidOperationException("Compared frames must have matching sizes.");
        }

        const int blockSize = 8;
        const double c1 = (0.01 * 255) * (0.01 * 255);
        const double c2 = (0.03 * 255) * (0.03 * 255);
        StillRenderer.LumaPixelReader firstReader = StillRenderer.GetLumaPixelReader(first);
        StillRenderer.LumaPixelReader secondReader = StillRenderer.GetLumaPixelReader(second);
        double totalSimilarity = 0;
        for (int blockY = 0; blockY < first.Height; blockY += blockSize)
        {
            int blockHeight = Math.Min(blockSize, first.Height - blockY);
            for (int blockX = 0; blockX < first.Width; blockX += blockSize)
            {
                int blockWidth = Math.Min(blockSize, first.Width - blockX);
                int pixelCount = blockWidth * blockHeight;
                double sumFirst = 0;
                double sumSecond = 0;
                double sumFirstSquared = 0;
                double sumSecondSquared = 0;
                double sumProduct = 0;
                for (int y = 0; y < blockHeight; y++)
                {
                    Span<byte> firstRow = first.GetRow(blockY + y);
                    Span<byte> secondRow = second.GetRow(blockY + y);
                    for (int x = 0; x < blockWidth; x++)
                    {
                        int column = blockX + x;
                        firstReader.Read(firstRow, column * first.BytesPerPixel, out byte r1, out byte g1, out byte b1);
                        secondReader.Read(
                            secondRow,
                            column * second.BytesPerPixel,
                            out byte r2,
                            out byte g2,
                            out byte b2
                        );
                        int lumaFirst = StillRenderer.Rec709Luma(r1, g1, b1);
                        int lumaSecond = StillRenderer.Rec709Luma(r2, g2, b2);
                        sumFirst += lumaFirst;
                        sumSecond += lumaSecond;
                        sumFirstSquared += lumaFirst * lumaFirst;
                        sumSecondSquared += lumaSecond * lumaSecond;
                        sumProduct += lumaFirst * lumaSecond;
                    }
                }

                double meanFirst = sumFirst / pixelCount;
                double meanSecond = sumSecond / pixelCount;
                double varianceFirst = sumFirstSquared / pixelCount - (meanFirst * meanFirst);
                double varianceSecond = sumSecondSquared / pixelCount - (meanSecond * meanSecond);
                double covariance = sumProduct / pixelCount - (meanFirst * meanSecond);
                double numerator = ((2 * meanFirst * meanSecond) + c1) * ((2 * covariance) + c2);
                double denominator =
                    ((meanFirst * meanFirst) + (meanSecond * meanSecond) + c1) * (varianceFirst + varianceSecond + c2);
                // Blocks at the right and bottom edge can be smaller, so each counts by its pixels.
                totalSimilarity += pixelCount * (numerator / denominator);
            }
        }

        return Math.Clamp(totalSimilarity / ((double)first.Width * first.Height), -1, 1);
    }
}
