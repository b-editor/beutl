using System.Reflection;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.UnitTests.Engine;

// A text drawn at another density measures itself there again. Without a stroke it leaves its fill path out when every
// outline lies inside its glyph's mask, which must leave what it measures as the fill path made it.
[TestFixture]
public class FormattedTextScaledMeasureTests
{
    private static readonly FieldInfo s_scaledCache = typeof(FormattedText).GetField(
        "_scaledCache",
        BindingFlags.NonPublic | BindingFlags.Instance
    )!;

    [OneTimeSetUp]
    public void RegisterFonts()
    {
        _ = TypefaceProvider.Typeface();
    }

    private static IEnumerable<TestCaseData> Texts()
    {
        foreach (float density in new[] { 1.5f, 2f, 2.71f })
        {
            yield return new TestCaseData("Noto Sans JP", "吾輩は猫である。名前はまだ無い。", 48f, density);
            yield return new TestCaseData("Roboto", "AV glyph jog, ffi!", 37f, density);
            // Color glyphs with no outline.
            yield return new TestCaseData("Beutl Test Color Emoji", "😀😁", 64f, density);
            // Glyphs with neither outline nor mask.
            yield return new TestCaseData("Noto Sans JP", "  ", 48f, density);
        }
    }

    // At density d a text lays out as one d times its size does at density 1, which always makes its fill path.
    [TestCaseSource(nameof(Texts))]
    public void AScaledMeasureBoundsTheRasterAsAFullOneDoes(string family, string content, float size, float density)
    {
        using FormattedText text = Create(family, content, size);
        using FormattedText full = Create(family, content, size * density);
        _ = text.GetRasterBounds(density);

        Rect expected = full.RasterBounds;
        expected = new Rect(
            expected.X / density,
            expected.Y / density,
            expected.Width / density,
            expected.Height / density
        );
        Rect actual = ((ScaledTextCache)s_scaledCache.GetValue(text)!).Get(density).RasterBounds;

        Assert.That(Bits(actual), Is.EqualTo(Bits(expected)));
    }

    [Test]
    public void AScaledTextWithAStrokeStillOutlinesItsLetters()
    {
        using Pen.Resource pen = new Pen { Thickness = { Value = 3f }, Brush = { Value = Brushes.White } }.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager }
        );
        using FormattedText text = Create("Noto Sans JP", "吾輩は猫", 48f);
        text.Pen = pen;

        SKRect logical = text.GetStrokePath()!.TightBounds;
        SKRect scaled = text.GetStrokePath(2f)!.TightBounds;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scaled.Width, Is.EqualTo(logical.Width * 2).Within(1f));
            Assert.That(scaled.Height, Is.EqualTo(logical.Height * 2).Within(1f));
        }
    }

    [TestCase(10f, 10f, 20f, 20f, ExpectedResult = true)]
    [TestCase(9.6f, 9.6f, 20.4f, 20.4f, ExpectedResult = true)]
    [TestCase(9.4f, 10f, 20f, 20f, ExpectedResult = false)]
    [TestCase(10f, 9.4f, 20f, 20f, ExpectedResult = false)]
    [TestCase(10f, 10f, 20.6f, 20f, ExpectedResult = false)]
    [TestCase(10f, 10f, 20f, 20.6f, ExpectedResult = false)]
    // Too thin to tell its tight bounds from a point.
    [TestCase(15f, 10f, 15.1f, 20f, ExpectedResult = false)]
    [TestCase(10f, 15f, 20f, 15.1f, ExpectedResult = false)]
    public bool AnOutlineLiesInsideItsMaskOnlyWithinHalfAPixel(float left, float top, float right, float bottom)
    {
        return FormattedText.LiesInside(new SKRect(left, top, right, bottom), new SKRect(10, 10, 20, 20));
    }

    [Test]
    public void NoOutlineLiesInsideAGlyphWithoutAMask()
    {
        Assert.That(FormattedText.LiesInside(new SKRect(10, 10, 20, 20), SKRect.Empty), Is.False);
    }

    private static FormattedText Create(string family, string content, float size) =>
        new(TestFonts.Manager)
        {
            Font = new FontFamily(family),
            Size = size,
            Text = content,
        };

    private static string Bits(Rect rect) =>
        FormattableString.Invariant(
            $"{BitConverter.SingleToInt32Bits(rect.X):X8} {BitConverter.SingleToInt32Bits(rect.Y):X8} {BitConverter.SingleToInt32Bits(rect.Width):X8} {BitConverter.SingleToInt32Bits(rect.Height):X8} ({rect})"
        );
}
