using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
public sealed class SplitWarpPartBoundsTests
{
    // At 1.5x the cropped part ends a fraction of a unit short of a whole device pixel, which rounds two ways.
    [Test]
    public void A_warped_split_past_the_frame_edge_is_drawn_at_a_fractional_render_scale()
    {
        var shape = new RectShape
        {
            Width = { Value = 15.4f },
            Height = { Value = 11.7f },
            Fill = { Value = Brushes.White },
            Transform = { Value = new TranslateTransform(-27, 0.2f) },
        };
        var script = new SKSLScriptEffect();
        script.Script.Value = "uniform shader src; half4 main(float2 p) { return src.eval(p); }";
        shape.FilterEffect.Value = new FilterEffectGroup
        {
            Children =
            {
                new SplitEffect { HorizontalSpacing = { Value = 3.3f } },
                new MeshWarp { Mesh = { Value = MeshWarpGrid.Default.WithPoint(2, 2, new Point(0.6f, 0.4f)) } },
                script,
            },
        };

        using Bitmap picture = RenderThread.Dispatcher.Invoke(() =>
        {
            using var renderer = new Renderer(
                64,
                48,
                RenderIntent.Delivery,
                renderScale: 1.5f,
                maxWorkingScale: float.PositiveInfinity,
                surface: new CpuRenderTarget(96, 72)
            );
            renderer.Render(RendererTestSupport.CreateFrame(new PixelSize(64, 48), shape));
            return renderer.Snapshot();
        });

        Assert.That(ImageMetrics.ReadPixel(picture, 6, 36).Alpha, Is.GreaterThan(0.5f));
    }
}
