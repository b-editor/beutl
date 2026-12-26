using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Media.Source;
using Beutl.Testing.Headless;
using SkiaSharp;
using BtlBitmap = Beutl.Media.Bitmap;

namespace Beutl.E2ETests.Controls;

[TestFixture]
public class BitmapViewPlacementTests
{
    [AvaloniaTest]
    [TestCase(Stretch.UniformToFill, 800, 540, 370, 250)]
    [TestCase(Stretch.None, 1000, 600, 440, 260)]
    [TestCase(Stretch.Uniform, 960, 540, 450, 250)]
    [TestCase(Stretch.UniformToFill, 960, 400, 450, 180)]
    [TestCase(Stretch.None, 2000, 1200, 940, 560)]
    public void Tone_mapping_preserves_the_position_of_the_mark(
        Stretch stretch,
        int width,
        int height,
        int x,
        int y
    )
    {
        using var space = SKColorSpace.CreateSrgbLinear();
        var bitmap = new SKBitmap(
            new SKImageInfo(1920, 1080, SKColorType.RgbaF16, SKAlphaType.Premul, space)
        );
        using var frame = Ref<BtlBitmap>.Create(new BtlBitmap(bitmap));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Black);
            using var paint = new SKPaint { Color = SKColors.White };
            canvas.DrawRect(876, 484, 48, 32, paint);
        }

        var view = new BitmapView { Source = frame, Stretch = stretch };
        var viewport = new Border { Child = view };
        using var host = new ControlHost(viewport, width, height);
        try
        {
            var plain = Measure(UIToneMappingOperator.None);
            var mapped = Measure(UIToneMappingOperator.Reinhard);
            Assert.That(plain, Is.EqualTo(new Point(x, y)));
            Assert.That(mapped, Is.EqualTo(plain));
        }
        finally
        {
            view.Source = null;
        }

        Point Measure(UIToneMappingOperator tone)
        {
            view.ToneMapping = tone;

            using var picture = new RenderTargetBitmap(new PixelSize(width, height));
            picture.Render(viewport);
            var pixels = new byte[width * height * 4];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                picture.CopyPixels(
                    new PixelRect(0, 0, width, height),
                    handle.AddrOfPinnedObject(),
                    pixels.Length,
                    width * 4
                );
            }
            finally
            {
                handle.Free();
            }

            int count = 0;
            double sumX = 0,
                sumY = 0;
            for (int i = 0; i < width * height; i++)
            {
                if (pixels[4 * i + 1] > 140)
                {
                    sumX += i % width + 0.5;
                    sumY += i / width + 0.5;
                    count++;
                }
            }

            Assert.That(count, Is.Positive, tone.ToString());
            return new Point(sumX / count, sumY / count);
        }
    }
}
