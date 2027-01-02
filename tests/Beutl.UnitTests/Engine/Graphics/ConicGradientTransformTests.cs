using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
public sealed class ConicGradientTransformTests
{
    [TestCase(0f)]
    [TestCase(30f)]
    [TestCase(200f)]
    public void A_translation_moves_the_gradient_the_way_it_points(float angle)
    {
        using SKBitmap moved = Render(new RelativePoint(0.5f, 0.5f, RelativeUnit.Relative), angle, new TranslateTransform(40, -20));
        using SKBitmap placed = Render(new RelativePoint(140, 80, RelativeUnit.Absolute), angle, null);

        int largest = moved.Bytes.Zip(placed.Bytes, static (a, b) => Math.Abs(a - b)).Max();
        Assert.That(largest, Is.LessThanOrEqualTo(2));
    }

    private static SKBitmap Render(RelativePoint center, float angle, Transform? transform)
    {
        var brush = new ConicGradientBrush { Center = { Value = center }, Angle = { Value = angle }, Transform = { Value = transform } };
        brush.GradientStops.Add(new GradientStop(Colors.Black, 0));
        brush.GradientStops.Add(new GradientStop(Colors.White, 1));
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
