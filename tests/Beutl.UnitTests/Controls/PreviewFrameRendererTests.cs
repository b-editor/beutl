using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.UnitTests.Engine.Graphics;
using SkiaSharp;

namespace Beutl.UnitTests.Controls;

[TestFixture]
[NonParallelizable]
public sealed class PreviewFrameRendererTests
{
    private const int Count = 100;

    [Test]
    public void A_tone_mapped_preview_leaves_no_uniform_data_to_the_finalizer()
    {
        using SKImage image = CreateLinearWhite();
        using var counter = new FinalizedSkDataCounter();
        counter.Drain();

        SKColor drawn = DrawToneMapped(image, Count);
        long finalized = counter.Drain();
        FinalizedSkDataCounter.LeaveCopiesToTheFinalizer(Count);
        long left = counter.Drain();

        Assert.Multiple(() =>
        {
            // Reinhard takes linear 1.0 to 0.5, which is sRGB 188, so the tone mapper drew it.
            Assert.That(drawn.Red, Is.EqualTo(188).Within(2), $"drew {drawn}");
            Assert.That(left, Is.GreaterThanOrEqualTo(Count * 9 / 10), "The counter missed the copies SkiaSharp leaves.");
            Assert.That(finalized, Is.LessThan(Count / 10));
        });
    }

    private static SKImage CreateLinearWhite()
    {
        var info = new SKImageInfo(4, 4, SKColorType.RgbaF16, SKAlphaType.Premul, SKColorSpace.CreateSrgbLinear());
        using SKSurface surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.White);
        return surface.Snapshot();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SKColor DrawToneMapped(SKImage image, int count)
    {
        var info = new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKSurface surface = SKSurface.Create(info);
        SKRect rect = SKRect.Create(4, 4);
        for (int i = 0; i < count; i++)
        {
            PreviewFrameRenderer.Draw(surface.Canvas, image, rect, rect, BitmapInterpolationMode.LowQuality,
                UIToneMappingOperator.Reinhard, 0f);
        }

        using var bitmap = new SKBitmap(info);
        Assert.That(surface.ReadPixels(info, bitmap.GetPixels(), info.RowBytes, 0, 0), Is.True);
        return bitmap.GetPixel(2, 2);
    }
}
