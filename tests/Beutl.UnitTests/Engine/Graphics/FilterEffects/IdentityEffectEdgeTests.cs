using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// An effect with nothing to do leaves the edges of content that lies on a fraction of a pixel as they were.
[TestFixture]
public sealed class IdentityEffectEdgeTests
{
    private static IEnumerable<TestCaseData> Effects()
    {
        yield return Case("delay with an empty group", static () => new DelayAnimationEffect());
        yield return Case("delay with nothing enabled", static () =>
            new DelayAnimationEffect
            {
                Delay = { Value = 100 },
                Effect =
                {
                    Value = new FilterEffectGroup
                    {
                        Children =
                        {
                            new FilterEffectGroup(),
                            new Blur { IsEnabled = { Value = false } },
                        },
                    },
                },
            }
        );
        yield return Case("parts split of one part", static () => new PartsSplitEffect());

        static TestCaseData Case(string name, Func<FilterEffect> create) =>
            new TestCaseData(create).SetArgDisplayNames(name);
    }

    [TestCaseSource(nameof(Effects))]
    public void Draws_the_shape_as_it_was(Func<FilterEffect> createEffect)
    {
        foreach (float scale in new[] { 1f, 2f })
        {
            using Bitmap plain = Render(null, scale);
            using Bitmap filtered = Render(createEffect(), scale);

            float largest = 0;
            for (int y = 0; y < plain.Height; y++)
            {
                for (int x = 0; x < plain.Width; x++)
                {
                    largest = Math.Max(
                        largest,
                        Math.Abs(
                            ImageMetrics.ReadPixel(plain, x, y).Alpha - ImageMetrics.ReadPixel(filtered, x, y).Alpha
                        )
                    );
                }
            }

            Assert.That(largest, Is.LessThanOrEqualTo(2f / 255f), $"at {scale}x");
        }
    }

    private static Bitmap Render(FilterEffect? effect, float scale)
    {
        var shape = new RectShape
        {
            Width = { Value = 15.4f },
            Height = { Value = 11.7f },
            Fill = { Value = Brushes.White },
            Transform = { Value = new TranslateTransform(0.3f, 0.2f) },
        };
        if (effect is not null)
            shape.FilterEffect.Value = effect;

        var size = new PixelSize((int)(64 * scale), (int)(48 * scale));
        return RenderThread.Dispatcher.Invoke(() =>
        {
            using var renderer = new Renderer(
                64,
                48,
                RenderIntent.Delivery,
                renderScale: scale,
                maxWorkingScale: float.PositiveInfinity,
                surface: new CpuRenderTarget(size.Width, size.Height)
            );
            renderer.Render(RendererTestSupport.CreateFrame(new PixelSize(64, 48), shape));
            return renderer.Snapshot();
        });
    }
}
