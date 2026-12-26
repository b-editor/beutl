using System.Reactive.Linq;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class LinearFrameCacheTests
{
    private static FrameCacheOptions Linear => new() { PreserveLinearLight = true };

    private static FrameCacheManager Cache(FrameCacheOptions options, long budget = long.MaxValue)
        => new(new PixelSize(63, 37), options, Observable.Return(budget)) { IsEnabled = true };

    private static Ref<Bitmap> Patches()
    {
        var info = new SKImageInfo(63, 37, SKColorType.RgbaF16, SKAlphaType.Premul, SKColorSpace.CreateSrgbLinear());
        var bitmap = new Bitmap(new SKBitmap(info, 512));
        for (int y = 0; y < bitmap.Height; y++)
        {
            var row = bitmap.GetRow<Half>(y);
            for (int x = 0; x < bitmap.Width; x++)
            {
                row.Slice(x * 4, 3).Fill((Half)(x < 21 ? 0.5 : x < 42 ? 1.5 : 4));
                row[x * 4 + 3] = (Half)1;
            }
            for (int x = 0; x < 6; x++)
            {
                row[x * 4] = (Half)(-0.25);
                row[x * 4 + 1] = (Half)2;
                row[x * 4 + 3] = (Half)0.5;
            }
        }
        return Ref<Bitmap>.Create(bitmap);
    }

    private static Ref<Bitmap> Read(FrameCacheManager cache)
    {
        Assert.That(cache.TryGet(0, out var result), Is.True);
        return result!;
    }

    [TestCase(FrameCacheColorType.BGRA)]
    [TestCase(FrameCacheColorType.YUV)]
    public void PreservesLinearRows(FrameCacheColorType type)
    {
        using var cache = Cache(Linear with { ColorType = type });
        using var source = Patches();
        cache.Add(0, source);
        using var result = Read(cache);
        Assert.That(result.Value.ColorSpace, Is.EqualTo(BitmapColorSpace.LinearSrgb));
        Assert.That(result.Value.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
        Assert.That(result.Value.AlphaType, Is.EqualTo(BitmapAlphaType.Premul));
        for (int y = 0; y < 37; y++)
            Assert.That(result.Value.GetRow(y).SequenceEqual(source.Value.GetRow(y)), Is.True);
    }

    private static SKBitmap Draw(Bitmap bitmap, UIToneMappingOperator mode, float exposure)
    {
        var output = new SKBitmap(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(output);
        var rect = SKRect.Create(bitmap.Width, bitmap.Height);
        PreviewFrameRenderer.Draw(canvas, bitmap, rect, rect, Avalonia.Media.Imaging.BitmapInterpolationMode.None, mode, exposure);
        return output;
    }

    [Test]
    public void CachedPreviewMatchesRendered([Values] UIToneMappingOperator mode, [Values(0, 1)] int exposure)
    {
        using var cache = Cache(Linear);
        using var source = Patches();
        cache.Add(0, source);
        using var result = Read(cache);
        using var rendered = Draw(source.Value, mode, exposure);
        using var cached = Draw(result.Value, mode, exposure);
        Assert.That(cached.Bytes, Is.EqualTo(rendered.Bytes));
    }

    [Test]
    public void ScalingKeepsExtendedRange()
    {
        const int width = 24, height = 12;
        using var cache = Cache(Linear with { Scale = FrameCacheScale.Manual, Size = new PixelSize(width, height) });
        using var source = Patches();
        cache.Add(0, source);
        using var result = Read(cache);
        Assert.That((result.Value.Width, result.Value.Height), Is.EqualTo((width, height)));
        Assert.That(result.Value.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
        var row = result.Value.GetRow<Half>(height / 2);
        Assert.That((float)row[0], Is.LessThan(0));
        Assert.That((float)row[1], Is.EqualTo(2));
        Assert.That((float)row[3], Is.EqualTo(0.5));
        Assert.That((float)row[width * 5 / 6 * 4], Is.EqualTo(4).Within(0.01));
    }

    [Test]
    public void ConvertsSrgbToLinear()
    {
        using var cache = Cache(Linear);
        using var source = Ref<Bitmap>.Create(new Bitmap(63, 37));
        source.Value.GetPixelSpan().Fill(255);
        source.Value.GetRow(0)[0] = 128;
        cache.Add(0, source);
        using var result = Read(cache);
        Assert.That(result.Value.ColorSpace, Is.EqualTo(BitmapColorSpace.LinearSrgb));
        Assert.That((float)result.Value.GetRow<Half>(0)[2], Is.EqualTo(0.216).Within(0.002));
    }

    [Test]
    public void OneEntryBudgetAndFormatChange()
    {
        const int bytes = 63 * 37 * 8;
        using var cache = Cache(Linear, bytes);
        using var source = Patches();
        cache.Add(0, source);
        Assert.That(cache.TotalByteCount, Is.EqualTo(bytes));
        int version = cache.Invalidations;
        cache.Options = Linear with { ColorType = FrameCacheColorType.YUV };
        using var hit = Read(cache);
        cache.Options = Linear with { PreserveLinearLight = false, ColorType = FrameCacheColorType.YUV };
        cache.Add(1, source, default, version);
        Assert.That(cache.TotalByteCount, Is.Zero);
    }
}
