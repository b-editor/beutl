using Beutl.Collections;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine;

// A stroke is cut to its alignment when it is first asked for, after the text has been measured without the cut. Clipper2
// cuts it, as Skia's path operation goes wrong for a few texts (#5316).
[TestFixture]
public class FormattedTextStrokeTests
{
    private const float FontSize = 72;

    public enum Style
    {
        Plain,
        Dash,
        Trim,
        Offset,
    }

    [OneTimeSetUp]
    public void RegisterFonts() => _ = TypefaceProvider.Typeface();

    private static Pen.Resource CreatePen(StrokeAlignment alignment, Style style)
    {
        var pen = new Pen { Thickness = { Value = 6 }, StrokeAlignment = { Value = alignment } };
        switch (style)
        {
            case Style.Dash:
                pen.DashArray.Value = new CoreList<float>([2, 1]);
                break;
            case Style.Trim:
                pen.TrimStart.Value = 20;
                pen.TrimEnd.Value = 70;
                break;
            case Style.Offset:
                pen.Offset.Value = 3;
                break;
        }

        return (Pen.Resource)pen.ToResource(CompositionContext.Default);
    }

    private static FormattedText CreateText(
        string text,
        float size,
        Pen.Resource? pen,
        FontWeight weight = FontWeight.Regular
    ) =>
        new(TestFonts.Manager)
        {
            Text = text,
            Font = new FontFamily("Noto Sans JP"),
            Weight = weight,
            Size = size,
            Pen = pen,
        };

    [Test]
    public void TheStroke_IsTheOneThePenDraws(
        [Values] StrokeAlignment alignment,
        [Values] Style style,
        [Values(1f, 2f)] float density
    )
    {
        using Pen.Resource pen = CreatePen(alignment, style);
        using FormattedText text = CreateText("永遠B8", FontSize, pen);
        // The letters as they are at that density.
        using FormattedText letters = CreateText("永遠B8", FontSize * density, null);
        SKPath fill = letters.GetFillPath();
        using SKPath expected = PenHelper.CreateStrokePathCutByClipper(
            fill,
            pen,
            fill.TightBounds.ToGraphicsRect(),
            density
        );

        SKPath stroke = text.GetStrokePath(density)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stroke.ToSvgPathData(), Is.EqualTo(expected.ToSvgPathData()));
            Assert.That(text.GetStrokePath(density), Is.SameAs(stroke));
            Assert.That(stroke.ToSvgPathData(), Is.EqualTo(expected.ToSvgPathData()), "It is cut once.");
        }
    }

    // Skia's path operation over the whole line went wrong for these: a part of the stroke was missing, or an area that
    // should be open was painted (#5316). The stroke must cover the band within the letters, or outside them.
    [TestCase("局ナ*@が#龍8ひ可", 48f, true, 3.1f, StrokeAlignment.Inside)]
    [TestCase("龍vぬ夏秋道", 100f, false, 7.3f, StrokeAlignment.Outside)]
    [TestCase("東り遠りaaxW4g&R", 160f, true, 11.1f, StrokeAlignment.Inside)]
    public void TheStrokeDrawn_IsTheBandWithinOrOutsideTheLetters(
        string chars,
        float size,
        bool bold,
        float thickness,
        StrokeAlignment alignment
    )
    {
        var pen = new Pen
        {
            Thickness = { Value = thickness },
            StrokeAlignment = { Value = alignment },
            Brush = { Value = Brushes.White },
        };
        using var penResource = (Pen.Resource)pen.ToResource(CompositionContext.Default);
        using FormattedText text = CreateText(chars, size, penResource, bold ? FontWeight.Bold : FontWeight.Regular);
        SKPath fill = text.GetFillPath();
        Rect actual = text.ActualBounds;
        const float Margin = 8;
        int width = (int)MathF.Ceiling(actual.Width + (Margin * 2));
        int height = (int)MathF.Ceiling(actual.Height + (Margin * 2));
        float dx = Margin - actual.X,
            dy = Margin - actual.Y;

        // The band less, or within, the letters by erasing, which needs no path operation.
        using var expected = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(expected))
        using (SKPath band = PenHelper.CreateUncutStrokePath(fill, penResource, fill.TightBounds.ToGraphicsRect()))
        using (var paint = new SKPaint { IsAntialias = true, Color = SKColors.White })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(dx, dy);
            canvas.SaveLayer();
            canvas.DrawPath(band, paint);
            // Erasing what lies outside the letters, or within them: DstIn would leave what the letters do not reach.
            using var erased = new SKPath(fill);
            if (alignment == StrokeAlignment.Inside)
                erased.FillType =
                    fill.FillType == SKPathFillType.EvenOdd
                        ? SKPathFillType.InverseEvenOdd
                        : SKPathFillType.InverseWinding;
            paint.BlendMode = SKBlendMode.DstOut;
            canvas.DrawPath(erased, paint);
            canvas.Restore();
        }

        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var target = RenderTarget.Create(width, height)!;
            using (var canvas = new ImmediateCanvas(target, RenderIntent.Preview, 1f))
            using (canvas.PushTransform(Matrix.CreateTranslation(dx, dy)))
            {
                canvas.Clear(Colors.Transparent);
                canvas.DrawText(text, null, penResource);
            }

            using Bitmap snapshot = target.Snapshot();
            using Bitmap drawn = snapshot.Convert(
                BitmapColorType.Bgra8888,
                BitmapAlphaType.Premul,
                BitmapColorSpace.Srgb
            );
            // An edge differs by less than half its coverage; an area missing or painted, by all of it. Skia's operation
            // left 358 to 1,124 such pixels on these.
            int wrong = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (Math.Abs(drawn.SKBitmap.GetPixel(x, y).Alpha - expected.GetPixel(x, y).Alpha) > 128)
                        wrong++;
                }
            }

            Assert.That(wrong, Is.LessThan(40), $"{wrong} pixels differ by more than an edge");
        });
    }

    [Test]
    public void TheBounds_AreTheOnesOfTheStroke([Values] StrokeAlignment alignment, [Values] Style style)
    {
        using Pen.Resource pen = CreatePen(alignment, style);
        using FormattedText text = CreateText("永遠B8", FontSize, pen);

        Rect bounds = text.ActualBounds;

        Rect stroke = text.GetStrokePath()!.TightBounds.ToGraphicsRect();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounds.X, Is.EqualTo(stroke.X).Within(1e-3));
            Assert.That(bounds.Y, Is.EqualTo(stroke.Y).Within(1e-3));
            Assert.That(bounds.Right, Is.EqualTo(stroke.Right).Within(1e-3));
            Assert.That(bounds.Bottom, Is.EqualTo(stroke.Bottom).Within(1e-3));
            Assert.That(text.ActualBounds, Is.EqualTo(bounds), "Cutting the stroke must not move the text.");
        }
    }

    // Cutting a stroke this thick to these letters loses the first ones, which must not make the text narrower.
    [Test]
    public void TheBoundsOfAStrokeInside_AreTheLetters()
    {
        var thick = new Pen
        {
            Thickness = { Value = 252.69f },
            StrokeAlignment = { Value = StrokeAlignment.Inside },
            StrokeJoin = { Value = StrokeJoin.Round },
        };
        using var pen = (Pen.Resource)thick.ToResource(CompositionContext.Default);
        using FormattedText text = CreateText("。R景歌タれ風龍東|な", 400, pen);

        Assert.That(text.ActualBounds, Is.EqualTo(text.GetFillPath().TightBounds.ToGraphicsRect()));
    }
}
