using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
public class VisualizerPaintTests
{
    private static readonly Rect s_bounds = new(0, 0, 64, 64);

    private static void Configure(bool stroke, SKPaint paint, ImmediateCanvas canvas, Brush.Resource brush)
    {
        if (stroke)
            VisualizerPaint.ConfigureStroke(paint, canvas, s_bounds, brush, 4);
        else
            VisualizerPaint.ConfigureFill(paint, canvas, s_bounds, brush);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_solid_color_after_a_gradient_drops_the_gradient(bool stroke)
    {
        var gradient = new LinearGradientBrush();
        gradient.GradientStops.Add(new GradientStop(Colors.Cyan, 0f));
        gradient.GradientStops.Add(new GradientStop(Colors.Magenta, 1f));
        using Brush.Resource gradientResource = gradient.ToResource(CompositionContext.Default);
        using Brush.Resource solidResource = new SolidColorBrush(Colors.Red).ToResource(CompositionContext.Default);
        using var target = new CpuRenderTarget(new PixelSize(64, 64));
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview);
        using var paint = new SKPaint();

        Configure(stroke, paint, canvas, gradientResource);
        Assert.That(paint.Shader, Is.Not.Null);

        Configure(stroke, paint, canvas, solidResource);
        Assert.Multiple(() =>
        {
            Assert.That(paint.Shader, Is.Null);
            Assert.That(paint.ColorFilter, Is.Null);
            Assert.That(paint.Color, Is.EqualTo(SKColors.Red));
            Assert.That(paint.Style, Is.EqualTo(stroke ? SKPaintStyle.Stroke : SKPaintStyle.Fill));
        });
    }
}
