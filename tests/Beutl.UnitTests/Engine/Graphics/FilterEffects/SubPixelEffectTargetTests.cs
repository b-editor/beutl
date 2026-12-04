using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// A buffer at 1x is sized by truncating, so content that an animation takes through less than a pixel gets none. That
// is nothing to draw rather than a refused allocation: an export used to stop on it, and a preview showed the content
// as it was before the effect.
[TestFixture]
public sealed class SubPixelEffectTargetTests
{
    private const int Size = 128;

    [Test]
    public void An_effect_that_leaves_less_than_a_pixel_draws_nothing([Values] RenderIntent intent)
    {
        FilterEffect[] effects =
        [
            new Clipping { Right = { Value = 99.4f } },
            new Clipping { Top = { Value = 99.4f }, AutoCenter = { Value = true } },
            new TransformEffect
            {
                ApplyToTarget = { Value = true },
                Transform = { Value = new ScaleTransform { ScaleX = { Value = 0.4f } } },
            },
        ];

        Assert.Multiple(() =>
        {
            foreach (FilterEffect effect in effects)
                Assert.That(CountDrawnPixels(effect, 100, intent), Is.Zero, effect.GetType().Name);
        });
    }

    [Test]
    public void An_effect_on_content_less_than_a_pixel_wide_draws_nothing([Values] RenderIntent intent)
        => Assert.That(CountDrawnPixels(new ShakeEffect(), 0.4f, intent), Is.Zero);

    // Any other scale rounds the size up, so the 0.6 px that are left are two columns at 2x.
    [Test]
    public void What_is_left_shows_where_the_scale_gives_it_a_pixel([Values] RenderIntent intent)
        => Assert.That(
            CountDrawnPixels(new Clipping { Right = { Value = 99.4f } }, 100, intent, renderScale: 2),
            Is.EqualTo(2 * 200));

    [Test]
    public void Only_the_target_that_holds_no_pixel_is_left_out([Values] RenderIntent intent)
    {
        var effect = new EffectItemSuffixCallbackFilterEffect((context, _) => context.CustomEffect(0, (_, custom) =>
        {
            EffectTarget sliver = custom.CreateTarget(new Rect(20, 0, 0.5f, 20));
            using (ImmediateCanvas canvas = custom.Open(sliver))
                canvas.Clear(Colors.White);
            custom.Targets.Insert(0, sliver);
        }));

        Assert.That(CountDrawnPixels(effect, 10, intent), Is.EqualTo(10 * 100));
    }

    private static int CountDrawnPixels(FilterEffect effect, float width, RenderIntent intent, int renderScale = 1)
    {
        var shape = new RectShape
        {
            Width = { Value = width },
            Height = { Value = 100 },
            Fill = { Value = Brushes.White },
            FilterEffect = { Value = effect },
        };
        return RenderThread.Dispatcher.Invoke(() =>
        {
            using var renderer = new Renderer(
                Size,
                Size,
                intent,
                renderScale: renderScale,
                maxWorkingScale: float.PositiveInfinity,
                surface: new CpuRenderTarget(Size * renderScale, Size * renderScale));
            renderer.Render(RendererTestSupport.CreateFrame(new PixelSize(Size, Size), [shape]));
            using Bitmap frame = renderer.Snapshot();
            int drawn = 0;
            for (int y = 0; y < frame.Height; y++)
            {
                for (int x = 0; x < frame.Width; x++)
                {
                    if (ImageMetrics.ReadPixel(frame, x, y).Alpha > 0)
                        drawn++;
                }
            }

            return drawn;
        });
    }
}
