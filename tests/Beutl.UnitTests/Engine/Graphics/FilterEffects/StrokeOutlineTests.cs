using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// Cutting a stroke to the pen's alignment took over 20 ms for a line of caption, every frame, while the caption stayed
// the same. StrokeEffect keeps the outline it traced while its target holds what it held, and the outline keeps the
// stroke the pen made around it until the pen changes.
[TestFixture]
public sealed class StrokeOutlineTests
{
    private static Bitmap Disc(float radius)
    {
        var skBitmap = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Alpha8, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(skBitmap))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
        {
            canvas.Clear(SKColors.Empty);
            canvas.DrawCircle(32, 32, radius, paint);
        }

        return new Bitmap(skBitmap);
    }

    private static Pen OutsidePen(float thickness)
    {
        var pen = new Pen();
        pen.Thickness.Value = thickness;
        pen.StrokeAlignment.Value = StrokeAlignment.Outside;
        return pen;
    }

    // A line of text as the effect sees it: its alpha, traced. Skia's path operation cut the stroke around these wrongly,
    // leaving most of it out or painting what should be open (#5511); the stroke must be the band within the outline, or
    // outside it.
    [TestCase("ー*n5ナI道ナ489", 133f, 15.7f, StrokeAlignment.Inside)]
    [TestCase("&IN3?9b&りJ", 67f, 6.9f, StrokeAlignment.Outside)]
    public void The_stroke_around_a_traced_line_of_text_is_the_band_within_or_outside_it(
        string chars,
        float size,
        float thickness,
        StrokeAlignment alignment
    )
    {
        _ = TypefaceProvider.Typeface();
        using var text = new FormattedText(TestFonts.Manager)
        {
            Text = chars,
            Font = new FontFamily("Noto Sans JP"),
            Size = size,
        };
        SKRect letters = text.GetFillPath().TightBounds;
        var skBitmap = new SKBitmap(
            new SKImageInfo((int)letters.Width + 8, (int)letters.Height + 8, SKColorType.Alpha8, SKAlphaType.Premul)
        );
        using (var canvas = new SKCanvas(skBitmap))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
        {
            canvas.Clear(SKColors.Empty);
            canvas.Translate(4 - letters.Left, 4 - letters.Top);
            canvas.DrawText(text.GetTextBlob()!, 0, 0, paint);
        }

        using var alpha = new Bitmap(skBitmap);
        using StrokeOutline outline = StrokeOutline.Trace(alpha, 1);
        Pen pen = OutsidePen(thickness);
        pen.StrokeAlignment.Value = alignment;
        using var penResource = (Pen.Resource)pen.ToResource(CompositionContext.Default);
        SKPath stroke = outline.GetStroke(penResource);
        using SKPath band = PenHelper.CreateUncutStrokePath(outline.Outline, penResource, outline.Bounds);

        Assert.That(PixelsOffTheBand(band, outline.Outline, stroke, alignment), Is.LessThan(40));
    }

    // Pixels where the stroke differs from the band erased by the outline, which needs no path operation, by more than
    // half their coverage: an edge differs by less, an area missing or painted by all of it.
    private static int PixelsOffTheBand(SKPath band, SKPath outline, SKPath stroke, StrokeAlignment alignment)
    {
        SKRect bounds = band.Bounds;
        var info = new SKImageInfo(
            (int)bounds.Width + 8,
            (int)bounds.Height + 8,
            SKColorType.Alpha8,
            SKAlphaType.Premul
        );
        using var expected = new SKBitmap(info);
        using var actual = new SKBitmap(info);
        using (var canvas = new SKCanvas(expected))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
        using (var erased = new SKPath(outline))
        {
            canvas.Clear(SKColors.Empty);
            canvas.Translate(4 - bounds.Left, 4 - bounds.Top);
            canvas.SaveLayer();
            canvas.DrawPath(band, paint);
            if (alignment == StrokeAlignment.Inside)
                erased.FillType = SKPathFillType.InverseWinding;
            paint.BlendMode = SKBlendMode.DstOut;
            canvas.DrawPath(erased, paint);
            canvas.Restore();
        }

        using (var canvas = new SKCanvas(actual))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
        {
            canvas.Clear(SKColors.Empty);
            canvas.Translate(4 - bounds.Left, 4 - bounds.Top);
            canvas.DrawPath(stroke, paint);
        }

        ReadOnlySpan<byte> e = expected.GetPixelSpan(),
            a = actual.GetPixelSpan();
        int off = 0;
        for (int i = 0; i < e.Length; i++)
        {
            if (Math.Abs(e[i] - a[i]) > 128)
                off++;
        }

        return off;
    }

    [Test]
    public void An_unchanged_pen_is_stroked_around_the_outline_once()
    {
        using Bitmap alpha = Disc(20);
        using StrokeOutline outline = StrokeOutline.Trace(alpha, 1);
        using var pen = (Pen.Resource)OutsidePen(4).ToResource(CompositionContext.Default);

        SKPath first = outline.GetStroke(pen);
        SKPath second = outline.GetStroke(pen);

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(outline.Strokes, Is.EqualTo(1));
            Assert.That(outline.Bounds.Width, Is.EqualTo(40).Within(1));
            Assert.That(
                first.TightBounds.Width,
                Is.EqualTo(outline.Bounds.Width + 8).Within(0.5),
                "the stroke lies outside the outline"
            );
        });
    }

    [Test]
    public void A_changed_pen_gets_a_new_stroke()
    {
        using Bitmap alpha = Disc(20);
        using StrokeOutline outline = StrokeOutline.Trace(alpha, 1);
        Pen pen = OutsidePen(4);
        using var resource = (Pen.Resource)pen.ToResource(CompositionContext.Default);

        float thinWidth = outline.GetStroke(resource).TightBounds.Width;
        pen.Thickness.Value = 8;
        bool changed = false;
        resource.Reconcile(pen, CompositionContext.Default, ref changed);
        SKPath thick = outline.GetStroke(resource);

        Assert.Multiple(() =>
        {
            Assert.That(thick.TightBounds.Width, Is.EqualTo(thinWidth + 8).Within(0.5));
            Assert.That(outline.Strokes, Is.EqualTo(2));
        });
    }

    [Test]
    public void Another_pen_gets_a_new_stroke()
    {
        using Bitmap alpha = Disc(20);
        using StrokeOutline outline = StrokeOutline.Trace(alpha, 1);
        using var thin = (Pen.Resource)OutsidePen(4).ToResource(CompositionContext.Default);
        using var thick = (Pen.Resource)OutsidePen(8).ToResource(CompositionContext.Default);

        float thinWidth = outline.GetStroke(thin).TightBounds.Width;
        float thickWidth = outline.GetStroke(thick).TightBounds.Width;

        Assert.Multiple(() =>
        {
            Assert.That(thickWidth, Is.EqualTo(thinWidth + 8).Within(0.5));
            Assert.That(outline.Strokes, Is.EqualTo(2));
        });
    }

    // The editor changes a pen's dash list in place; the pen's version still moves with it (#5503).
    [Test]
    public void A_dash_changed_in_place_gets_a_new_stroke()
    {
        using Bitmap alpha = Disc(20);
        using StrokeOutline outline = StrokeOutline.Trace(alpha, 1);
        Pen pen = OutsidePen(4);
        pen.DashArray.Value = [2, 2];
        using var resource = (Pen.Resource)pen.ToResource(CompositionContext.Default);

        string before = outline.GetStroke(resource).ToSvgPathData();
        pen.DashArray.Value![0] = 8;
        bool changed = false;
        resource.Reconcile(pen, CompositionContext.Default, ref changed);
        string after = outline.GetStroke(resource).ToSvgPathData();

        Assert.Multiple(() =>
        {
            Assert.That(after, Is.Not.EqualTo(before));
            Assert.That(outline.Strokes, Is.EqualTo(2));
        });
    }

    // The same alpha at twice the density is content of half the size, and so is its outline.
    [Test]
    public void An_outline_traced_at_twice_the_working_scale_is_half_the_size()
    {
        using Bitmap alpha = Disc(20);
        using StrokeOutline atOne = StrokeOutline.Trace(alpha, 1);
        using StrokeOutline atTwo = StrokeOutline.Trace(alpha, 2);

        Assert.That(atTwo.Bounds.Width, Is.EqualTo(atOne.Bounds.Width / 2).Within(0.01));
    }
}
