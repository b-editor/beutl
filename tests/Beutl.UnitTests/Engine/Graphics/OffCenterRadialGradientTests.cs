using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
public sealed class OffCenterRadialGradientTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void Translucent_stops_stay_translucent(bool transformed)
    {
        using SKBitmap bitmap = Render(80, Color.FromArgb(0, 255, 0, 0), Color.FromArgb(100, 0, 0, 255), transformed: transformed);

        Assert.Multiple(() =>
        {
            Assert.That(bitmap.GetPixel(80, 100).Alpha, Is.LessThan(5), "at the origin");
            Assert.That(bitmap.GetPixel(190, 100).Alpha, Is.EqualTo(100).Within(1), "outside the circle");
        });
    }

    [Test]
    public void Decal_leaves_the_outside_empty()
    {
        using SKBitmap bitmap = Render(80, Colors.Red, Colors.Blue, GradientSpreadMethod.Decal);

        Assert.That(bitmap.GetPixel(100, 100).Alpha, Is.EqualTo(255));
        Assert.That(bitmap.GetPixel(190, 100).Alpha, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void An_origin_outside_the_circle_leaves_no_gap(bool transformed)
    {
        using SKBitmap bitmap = Render(180, Colors.Red, Colors.Blue, transformed: transformed);

        Assert.That(bitmap.GetPixel(195, 5), Is.EqualTo(SKColors.Blue));
    }

    private static SKBitmap Render(
        float originX, Color first, Color last, GradientSpreadMethod spread = GradientSpreadMethod.Pad, bool transformed = false)
    {
        var brush = new RadialGradientBrush
        {
            Center = { Value = new RelativePoint(100, 100, RelativeUnit.Absolute) },
            GradientOrigin = { Value = new RelativePoint(originX, 100, RelativeUnit.Absolute) },
            Radius = { Value = 25 },
            SpreadMethod = { Value = spread },
            Transform = { Value = transformed ? new TranslateTransform(0, 0) : null },
        };
        brush.GradientStops.Add(new GradientStop(first, 0));
        brush.GradientStops.Add(new GradientStop(last, 1));
        using Brush.Resource resource = brush.ToResource(CompositionContext.Default);
        var constructor = new BrushConstructor(
            new Rect(0, 0, 200, 200), resource, BlendMode.Src, RenderIntent.Preview, drawableBrushMaterializer: null);
        using SKShader? shader = constructor.CreateShader();
        var bitmap = new SKBitmap(new SKImageInfo(200, 200, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
        canvas.DrawRect(SKRect.Create(200, 200), paint);
        return bitmap;
    }
}
