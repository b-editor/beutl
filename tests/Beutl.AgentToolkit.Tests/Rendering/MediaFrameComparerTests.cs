using Beutl.AgentToolkit.Rendering;
using Beutl.Media;
using Beutl.Media.Pixel;

namespace Beutl.AgentToolkit.Tests.Rendering;

public sealed class MediaFrameComparerTests
{
    [Test]
    public void FitInto_EqualAspectFillsTheCanvas()
    {
        PixelRect region = MediaFrameComparer.FitInto(new PixelSize(160, 90), new PixelSize(1920, 1080));

        Assert.That(region, Is.EqualTo(new PixelRect(0, 0, 1920, 1080)));
    }

    [Test]
    public void FitInto_WidePictureInTallCanvasIsCentered()
    {
        PixelRect region = MediaFrameComparer.FitInto(new PixelSize(200, 100), new PixelSize(100, 200));

        Assert.That(region, Is.EqualTo(new PixelRect(0, 75, 100, 50)));
    }

    [Test]
    public void FitInto_TallPictureInWideCanvasIsCentered()
    {
        PixelRect region = MediaFrameComparer.FitInto(new PixelSize(100, 200), new PixelSize(200, 100));

        Assert.That(region, Is.EqualTo(new PixelRect(75, 0, 50, 100)));
    }

    [Test]
    public void FitInto_WithinTwoPixelsUsesTheFullCanvasSide()
    {
        PixelRect region = MediaFrameComparer.FitInto(new PixelSize(854, 480), new PixelSize(1920, 1080));

        Assert.That(region, Is.EqualTo(new PixelRect(0, 0, 1920, 1080)));
    }

    [Test]
    public void Identical_pictures_are_exactly_equal()
    {
        using Bitmap first = CreateSrgbBitmap(64, 48, (x, y) => ((byte)(x * 4), (byte)(y * 5), (byte)((x + y) * 3)));
        using Bitmap second = CreateSrgbBitmap(64, 48, (x, y) => ((byte)(x * 4), (byte)(y * 5), (byte)((x + y) * 3)));
        using Bitmap firstMeasurable = ToMeasurable(first);
        using Bitmap secondMeasurable = ToMeasurable(second);

        MediaFrameMeasurement measurement = MediaFrameComparer.Measure(firstMeasurable, secondMeasurable, 48);

        Assert.Multiple(() =>
        {
            Assert.That(measurement.StructuralSimilarity, Is.EqualTo(1));
            Assert.That(measurement.ChangedPixelRatio, Is.EqualTo(0));
        });
    }

    [Test]
    public void Shifted_pattern_has_lower_similarity()
    {
        using Bitmap first = CreateSrgbBitmap(64, 64, (x, y) =>
            (((x / 4) + (y / 4)) % 2 == 0 ? ((byte)240, (byte)240, (byte)240) : ((byte)20, (byte)20, (byte)20))
        );
        using Bitmap second = CreateSrgbBitmap(64, 64, (x, y) =>
            ((((x + 3) / 4) + (y / 4)) % 2 == 0 ? ((byte)240, (byte)240, (byte)240) : ((byte)20, (byte)20, (byte)20))
        );
        using Bitmap firstMeasurable = ToMeasurable(first);
        using Bitmap secondMeasurable = ToMeasurable(second);

        MediaFrameMeasurement measurement = MediaFrameComparer.Measure(firstMeasurable, secondMeasurable, 48);

        Assert.That(measurement.StructuralSimilarity, Is.LessThan(1));
    }

    [Test]
    public void Black_against_white_has_near_zero_similarity()
    {
        using Bitmap black = CreateSrgbBitmap(32, 32, (_, _) => ((byte)0, (byte)0, (byte)0));
        using Bitmap white = CreateSrgbBitmap(32, 32, (_, _) => ((byte)255, (byte)255, (byte)255));
        using Bitmap blackMeasurable = ToMeasurable(black);
        using Bitmap whiteMeasurable = ToMeasurable(white);

        MediaFrameMeasurement measurement = MediaFrameComparer.Measure(blackMeasurable, whiteMeasurable, 48);

        Assert.That(measurement.StructuralSimilarity, Is.LessThan(0.01));
    }

    [TestCase(33, 32, 32, 0)]
    [TestCase(32, 34, 0, 32)]
    public void A_difference_outside_the_last_full_block_lowers_the_similarity(int width, int height, int left, int top)
    {
        using Bitmap plain = CreateSrgbBitmap(width, height, (_, _) => ((byte)0, (byte)0, (byte)0));
        using Bitmap edged = CreateSrgbBitmap(width, height, (x, y) =>
            x >= left && y >= top ? ((byte)255, (byte)255, (byte)255) : ((byte)0, (byte)0, (byte)0)
        );
        using Bitmap plainMeasurable = ToMeasurable(plain);
        using Bitmap edgedMeasurable = ToMeasurable(edged);

        MediaFrameMeasurement measurement = MediaFrameComparer.Measure(plainMeasurable, edgedMeasurable, 48);

        Assert.That(measurement.StructuralSimilarity, Is.LessThan(0.99));
    }

    [Test]
    public void Srgb_and_linear_bitmaps_with_the_same_colors_compare_as_equal()
    {
        using Bitmap srgb = CreateSrgbBitmap(64, 48, (x, y) => ((byte)(x * 4), (byte)(y * 5), (byte)((x + y) * 3)));
        using Bitmap linear = srgb.Convert(
            BitmapColorType.RgbaF16,
            BitmapAlphaType.Premul,
            BitmapColorSpace.LinearSrgb
        );
        using Bitmap srgbMeasurable = ToMeasurable(srgb);
        using Bitmap linearMeasurable = ToMeasurable(linear);

        MediaFrameMeasurement measurement = MediaFrameComparer.Measure(srgbMeasurable, linearMeasurable, 48);

        Assert.Multiple(() =>
        {
            Assert.That(measurement.ChangedPixelRatio, Is.EqualTo(0));
            Assert.That(measurement.MeanAbsoluteDelta, Is.LessThan(1 / 255d));
        });
    }

    private static Bitmap ToMeasurable(Bitmap source)
    {
        var sourceBounds = new PixelRect(0, 0, source.Width, source.Height);
        return MediaFrameComparer.ToMeasurable(source, sourceBounds, sourceBounds.Size);
    }

    private static Bitmap CreateSrgbBitmap(int width, int height, Func<int, int, (byte R, byte G, byte B)> colorAt)
    {
        var bitmap = new Bitmap(width, height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        for (int y = 0; y < height; y++)
        {
            Span<Bgra8888> row = bitmap.GetRow<Bgra8888>(y);
            for (int x = 0; x < width; x++)
            {
                (byte r, byte g, byte b) = colorAt(x, y);
                row[x] = new Bgra8888(r, g, b, 255);
            }
        }

        return bitmap;
    }
}
