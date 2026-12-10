using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media;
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
            Assert.That(first.TightBounds.Width, Is.EqualTo(outline.Bounds.Width + 8).Within(0.5),
                "the stroke lies outside the outline");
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
