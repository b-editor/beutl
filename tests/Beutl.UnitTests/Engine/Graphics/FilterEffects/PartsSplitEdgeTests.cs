using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// Parts drawn back where they were cut from are the picture they were cut from, edges included.
[TestFixture]
public sealed class PartsSplitEdgeTests
{
    private const int Width = 64;
    private const int Height = 48;

    // Half transparent, so that a part that also took another's pixels would show by drawing them twice.
    private static readonly SKColor s_color = new(255, 255, 255, 160);

    private static IEnumerable<TestCaseData> Contents()
    {
        yield return Case("two rectangles", 2, static (canvas, paint) =>
        {
            canvas.DrawRect(SKRect.Create(4.3f, 5.6f, 12.4f, 9.7f), paint);
            canvas.DrawRect(SKRect.Create(30.7f, 20.2f, 15.4f, 11.7f), paint);
        });
        yield return Case("a ring with a dot in its hole", 2, static (canvas, paint) =>
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 4;
            canvas.DrawCircle(24.3f, 23.6f, 15, paint);
            paint.Style = SKPaintStyle.Fill;
            canvas.DrawCircle(24.3f, 23.6f, 4.5f, paint);
        });
        yield return Case("diagonal edges", 3, static (canvas, paint) =>
        {
            using var diamond = new SKPath();
            diamond.MoveTo(14, 4);
            diamond.LineTo(25, 15);
            diamond.LineTo(14, 26);
            diamond.LineTo(3, 15);
            diamond.Close();
            canvas.DrawPath(diamond, paint);
            using var triangle = new SKPath();
            triangle.MoveTo(30.4f, 8.2f);
            triangle.LineTo(55.7f, 17.9f);
            triangle.LineTo(36.1f, 33.3f);
            triangle.Close();
            canvas.DrawPath(triangle, paint);
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 1;
            canvas.DrawLine(5, 32, 18, 45, paint);
        });
        yield return Case("a part one pixel wide", 2, static (canvas, paint) =>
        {
            canvas.DrawRect(SKRect.Create(10, 8, 1, 20), paint);
            canvas.DrawRect(SKRect.Create(30, 20, 15, 11), paint);
        });
        // Their outlines are a single point and a line there and back.
        yield return Case("a pixel alone and a part one pixel high", 3, static (canvas, paint) =>
        {
            canvas.DrawRect(SKRect.Create(10, 8, 1, 1), paint);
            canvas.DrawRect(SKRect.Create(8, 40, 20, 1), paint);
            canvas.DrawRect(SKRect.Create(30, 20, 15, 11), paint);
        });

        static TestCaseData Case(string name, int parts, Action<SKCanvas, SKPaint> draw) =>
            new TestCaseData(parts, draw).SetArgDisplayNames(name);
    }

    [TestCaseSource(nameof(Contents))]
    public void Parts_keep_every_pixel_on_the_cpu(int parts, Action<SKCanvas, SKPaint> draw) =>
        AssertPartsMakeUpTheContent(parts, draw, static size => new CpuRenderTarget(size));

    [TestCaseSource(nameof(Contents))]
    public void Parts_keep_every_pixel_on_the_gpu(int parts, Action<SKCanvas, SKPaint> draw)
    {
        TestGpu.RequireAnyDevice();
        AssertPartsMakeUpTheContent(parts, draw, static size => RenderTarget.Create(size.Width, size.Height)!);
    }

    private static void AssertPartsMakeUpTheContent(
        int parts,
        Action<SKCanvas, SKPaint> draw,
        Func<PixelSize, RenderTarget> createSource
    ) =>
        RenderThread.Dispatcher.Invoke(() =>
        {
            var size = new PixelSize(Width, Height);
            using RenderTarget source = createSource(size);
            source.Value.Canvas.Clear();
            using (var paint = new SKPaint { Color = s_color, IsAntialias = true })
                draw(source.Value.Canvas, paint);

            var bounds = new Rect(0, 0, Width, Height);
            using var targets = new EffectTargets { new EffectTarget(source, bounds) };
            using var context = new FilterEffectContext(bounds);
            using FilterEffect.Resource resource = new PartsSplitEffect().ToResource(CompositionContext.Default);
            context.Apply(resource);
            using var builder = new SKImageFilterBuilder();
            using var executor = new FilterEffectExecutor(
                targets,
                builder,
                RenderIntent.Delivery,
                RenderRequestPurpose.Auxiliary,
                drawableBrushMaterializer: null
            );
            executor.Apply(context);
            executor.Flush(false);

            using RenderTarget drawn = createSource(size);
            using (var canvas = new ImmediateCanvas(drawn, RenderIntent.Delivery))
            {
                canvas.Clear();
                foreach (EffectTarget part in targets)
                {
                    using (canvas.PushTransform(Matrix.CreateTranslation(part.Bounds.X, part.Bounds.Y)))
                        part.Draw(canvas);
                }
            }

            using Bitmap expected = source.Snapshot();
            using Bitmap actual = drawn.Snapshot();
            float largest = 0;
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    largest = Math.Max(
                        largest,
                        Math.Abs(
                            ImageMetrics.ReadPixel(expected, x, y).Alpha - ImageMetrics.ReadPixel(actual, x, y).Alpha
                        )
                    );
                }
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(targets, Has.Count.EqualTo(parts));
                Assert.That(largest, Is.LessThanOrEqualTo(2f / 255f));
            }
        });
}
