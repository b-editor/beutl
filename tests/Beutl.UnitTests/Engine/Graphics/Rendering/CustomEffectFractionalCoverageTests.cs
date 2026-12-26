using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

// A regular CustomEffect flush buffer is sized from the logical dimensions alone. Rounding those dimensions up has to
// keep the partly covered right column and bottom row of fractional content at 1x, not only report a larger size.
[NonParallelizable]
[TestFixture]
public sealed class CustomEffectFractionalCoverageTests
{
    private const int Size = 32;

    [Test]
    public void PassThroughRegularCustomEffect_KeepsFractionalRightAndBottomEdgesAtOneX()
    {
        bool callbackRan = false;
        using Bitmap expected = Render(effect: null);
        using Bitmap actual = Render(
            new EffectItemSuffixCallbackFilterEffect(
                (context, _) => context.CustomEffect(0, (_, _) => callbackRan = true)
            )
        );

        // The 15.4 x 11.7 shape starts on a whole pixel and leaves a partly covered right column and bottom row at 1x.
        Assert.Multiple(() =>
        {
            Assert.That(callbackRan, Is.True, "the custom effect must run for the comparison to mean anything");
            Assert.That(
                AlphaAtRightEdge(expected),
                Is.GreaterThan(0.25f),
                "the fixture must leave a partly covered right column"
            );
            Assert.That(
                AlphaAtBottomEdge(expected),
                Is.GreaterThan(0.5f),
                "the fixture must leave a partly covered bottom row"
            );
            Assert.That(
                MaximumAlphaDifference(expected, actual),
                Is.LessThanOrEqualTo(1f / 255f),
                "a pass-through custom effect must keep the partly covered right column and bottom row"
            );
        });
    }

    private static Bitmap Render(FilterEffect? effect)
    {
        var shape = new RectShape
        {
            Width = { Value = 15.4f },
            Height = { Value = 11.7f },
            Fill = { Value = Brushes.White },
            FilterEffect = { Value = effect },
            // Centred in the frame, the 15.4 x 11.7 shape starts at (8.3, 10.15). Move it onto a whole pixel.
            Transform = { Value = new TranslateTransform(-0.3f, -0.15f) },
        };
        return RenderThread.Dispatcher.Invoke(() =>
        {
            using var renderer = new Renderer(
                Size,
                Size,
                RenderIntent.Preview,
                renderScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                surface: new CpuRenderTarget(Size, Size)
            );
            renderer.Render(RendererTestSupport.CreateFrame(new PixelSize(Size, Size), [shape]));
            return renderer.Snapshot();
        });
    }

    private static float AlphaAtRightEdge(Bitmap bitmap)
    {
        for (int x = bitmap.Width - 1; x >= 0; x--)
        {
            for (int y = 0; y < bitmap.Height; y++)
            {
                float alpha = AlphaAt(bitmap, x, y);
                if (alpha > 1f / 255f)
                    return alpha;
            }
        }

        return 0;
    }

    private static float AlphaAtBottomEdge(Bitmap bitmap)
    {
        for (int y = bitmap.Height - 1; y >= 0; y--)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                float alpha = AlphaAt(bitmap, x, y);
                if (alpha > 1f / 255f)
                    return alpha;
            }
        }

        return 0;
    }

    private static float MaximumAlphaDifference(Bitmap expected, Bitmap actual)
    {
        float maximum = 0;
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
                maximum = Math.Max(maximum, Math.Abs(AlphaAt(expected, x, y) - AlphaAt(actual, x, y)));
        }

        return maximum;
    }

    private static float AlphaAt(Bitmap bitmap, int x, int y)
    {
        ReadOnlySpan<Half> row = bitmap.GetRow<Half>(y);
        return (float)row[x * 4 + 3];
    }
}
