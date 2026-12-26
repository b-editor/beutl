using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

// A segment handed part of a value goes on with the value's whole bounds, so what follows sizes itself from them.
[TestFixture]
public sealed class PartialValueBoundsTests
{
    private const int Height = 48;

    [Test]
    public void A_group_past_the_frame_keeps_its_whole_size_for_what_follows_a_shadow() =>
        AssertFrameHoldsTheWholePicture(CreateShadowAndScript, 30, 50);

    // The part's left edge covers a quarter of its pixels.
    [Test]
    public void A_dilated_group_past_the_frame_keeps_the_pixels_its_edge_covers_in_part() =>
        AssertFrameHoldsTheWholePicture(
            static () => new Dilate { RadiusX = { Value = 2 }, RadiusY = { Value = 2 } },
            10.75f,
            50.75f
        );

    private static void AssertFrameHoldsTheWholePicture(Func<FilterEffect> createEffect, params float[] positions)
    {
        using Bitmap narrow = Render(64, createEffect(), positions);
        using Bitmap wide = Render(160, createEffect(), positions);

        float largest = 0;
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                Rgba expected = ImageMetrics.ReadPixel(wide, x, y);
                Rgba actual = ImageMetrics.ReadPixel(narrow, x, y);
                largest = Math.Max(
                    largest,
                    Math.Max(Math.Abs(expected.Red - actual.Red), Math.Abs(expected.Alpha - actual.Alpha))
                );
            }
        }

        Assert.That(largest, Is.LessThanOrEqualTo(0.01f));
    }

    private static Bitmap Render(int width, FilterEffect effect, float[] positions)
    {
        var group = new DrawableGroup
        {
            AlignmentX = { Value = AlignmentX.Left },
            AlignmentY = { Value = AlignmentY.Top },
        };
        foreach (float x in positions)
        {
            group.Children.Add(
                new RectShape
                {
                    AlignmentX = { Value = AlignmentX.Left },
                    AlignmentY = { Value = AlignmentY.Top },
                    Width = { Value = 30 },
                    Height = { Value = 20 },
                    Fill = { Value = Brushes.White },
                    Transform = { Value = new TranslateTransform(x, 10) },
                }
            );
        }

        group.FilterEffect.Value = effect;

        return RenderThread.Dispatcher.Invoke(() =>
        {
            using var renderer = new Renderer(
                width,
                Height,
                RenderIntent.Preview,
                renderScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                surface: new CpuRenderTarget(width, Height)
            );
            renderer.Render(RendererTestSupport.CreateFrame(new PixelSize(width, Height), group));
            return renderer.Snapshot();
        });
    }

    private static FilterEffect CreateShadowAndScript()
    {
        var effects = new FilterEffectGroup();
        effects.Children.Add(
            new DropShadow
            {
                Position = { Value = new Point(3, 3) },
                Sigma = { Value = new Size(2, 2) },
                Color = { Value = Colors.Red },
            }
        );
        var script = new SKSLScriptEffect();
        script.Script.Value = """
            uniform shader src;
            uniform float width;

            half4 main(float2 coord) {
                return src.eval(coord) * (coord.x / width);
            }
            """;
        effects.Children.Add(script);
        return effects;
    }
}
