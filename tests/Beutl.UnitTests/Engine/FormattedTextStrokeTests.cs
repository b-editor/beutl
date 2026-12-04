using Beutl.Collections;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.UnitTests.Engine;

// A stroke is cut to its alignment when it is first asked for, after the text has been measured without the cut.
[TestFixture]
public class FormattedTextStrokeTests
{
    private const float FontSize = 72;

    public enum Style { Plain, Dash, Trim, Offset }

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

    private static FormattedText CreateText(string text, float size, Pen.Resource? pen) => new(TestFonts.Manager)
    {
        Text = text,
        Font = new FontFamily("Noto Sans JP"),
        Size = size,
        Pen = pen,
    };

    [Test]
    public void TheStroke_IsTheOneThePenDraws(
        [Values] StrokeAlignment alignment, [Values] Style style, [Values(1f, 2f)] float density)
    {
        using Pen.Resource pen = CreatePen(alignment, style);
        using FormattedText text = CreateText("永遠B8", FontSize, pen);
        // The letters as they are at that density.
        using FormattedText letters = CreateText("永遠B8", FontSize * density, null);
        SKPath fill = letters.GetFillPath();
        using SKPath expected = PenHelper.CreateStrokePath(fill, pen, fill.TightBounds.ToGraphicsRect(), density);

        SKPath stroke = text.GetStrokePath(density)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stroke.ToSvgPathData(), Is.EqualTo(expected.ToSvgPathData()));
            Assert.That(text.GetStrokePath(density), Is.SameAs(stroke));
            Assert.That(stroke.ToSvgPathData(), Is.EqualTo(expected.ToSvgPathData()), "It is cut once.");
        }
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
