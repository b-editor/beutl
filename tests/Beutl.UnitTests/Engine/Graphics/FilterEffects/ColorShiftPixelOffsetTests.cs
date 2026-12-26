using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// An offset that comes to half a pixel moves every pixel of a channel the same way.
[TestFixture]
public sealed class ColorShiftPixelOffsetTests
{
    private static readonly PixelSize s_frame = new(64, 48);

    // The offset in logical pixels and the render scale, with what the channel moves by on the device.
    private static readonly object[] s_cases =
    [
        new object[] { 3, 0, 0.5f, 1, 0 },
        new object[] { 3, 0, 1.5f, 4, 0 },
        new object[] { -3, 0, 0.5f, -1, 0 },
        new object[] { -3, 0, 1.5f, -4, 0 },
        new object[] { 3, 1, 1.5f, 4, 1 },
        new object[] { -2, -2, 1.75f, -3, -3 },
        new object[] { -4, 0, 1.75f, -7, 0 },
        new object[] { 3, 0, 1f, 3, 0 },
    ];

    [TestCaseSource(nameof(s_cases))]
    public void A_channel_moves_by_whole_pixels_on_the_cpu(int x, int y, float scale, int movedX, int movedY) =>
        AssertRedMovesBy(new PixelPoint(x, y), scale, movedX, movedY, static () => new CpuRenderTargetFactory());

    [TestCaseSource(nameof(s_cases))]
    public void A_channel_moves_by_whole_pixels_on_the_gpu(int x, int y, float scale, int movedX, int movedY)
    {
        TestGpu.RequireAnyDevice();
        AssertRedMovesBy(new PixelPoint(x, y), scale, movedX, movedY, static () => null);
    }

    private static void AssertRedMovesBy(
        PixelPoint offset,
        float scale,
        int movedX,
        int movedY,
        Func<IRenderTargetFactory?> createFactory
    )
    {
        float[,] plain = Red(null, scale, createFactory);
        float[,] shifted = Red(new ColorShift { RedOffset = { Value = offset } }, scale, createFactory);

        float largest = 0;
        for (int y = 0; y < plain.GetLength(1); y++)
        {
            for (int x = 0; x < plain.GetLength(0); x++)
            {
                int fromX = x - movedX;
                int fromY = y - movedY;
                float expected =
                    fromX >= 0 && fromX < plain.GetLength(0) && fromY >= 0 && fromY < plain.GetLength(1)
                        ? plain[fromX, fromY]
                        : 0;
                largest = Math.Max(largest, Math.Abs(shifted[x, y] - expected));
            }
        }

        Assert.That(largest, Is.LessThanOrEqualTo(2f / 255f));
    }

    // Red of two gradient rectangles in a group, so that neighbouring columns differ, where they lie on the frame.
    private static float[,] Red(FilterEffect? effect, float scale, Func<IRenderTargetFactory?> createFactory) =>
        RenderThread.Dispatcher.Invoke(() =>
        {
            var group = new DrawableGroup();
            foreach (float x in new[] { -9.3f, 7.7f })
            {
                var fill = new LinearGradientBrush
                {
                    StartPoint = { Value = new RelativePoint(0, 0, RelativeUnit.Relative) },
                    EndPoint = { Value = new RelativePoint(1, 1, RelativeUnit.Relative) },
                };
                fill.GradientStops.Add(new GradientStop(Color.FromArgb(255, 250, 80, 40), 0));
                fill.GradientStops.Add(new GradientStop(Color.FromArgb(255, 20, 120, 230), 1));
                group.Children.Add(
                    new RectShape
                    {
                        Width = { Value = 9.4f },
                        Height = { Value = 11.7f },
                        Fill = { Value = fill },
                        Transform = { Value = new TranslateTransform(x, 0.2f) },
                    }
                );
            }

            if (effect is not null)
                group.FilterEffect.Value = effect;

            using Drawable.Resource resource = group.ToResource(CompositionContext.Default);
            using var node = new DrawableRenderNode(resource);
            using (
                var context = new GraphicsContext2D(node, new Size(s_frame.Width, s_frame.Height), outputScale: scale)
            )
            {
                resource.Render(context);
            }

            using var renderer = new RenderNodeRenderer(
                node,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Delivery,
                    OutputScale = scale,
                    TargetDomain = new Rect(0, 0, s_frame.Width, s_frame.Height),
                    CacheOptions = RenderCacheOptions.Disabled,
                },
                createFactory()
            );
            using RenderNodeRasterization rasterization = renderer.Rasterize();
            Bitmap bitmap = rasterization.Bitmap!;
            int left = (int)MathF.Round(rasterization.Bounds.X * scale);
            int top = (int)MathF.Round(rasterization.Bounds.Y * scale);
            var red = new float[(int)(s_frame.Width * scale), (int)(s_frame.Height * scale)];
            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                {
                    if (x + left >= 0 && x + left < red.GetLength(0) && y + top >= 0 && y + top < red.GetLength(1))
                        red[x + left, y + top] = ImageMetrics.ReadPixel(bitmap, x, y).Red;
                }
            }

            return red;
        });
}
