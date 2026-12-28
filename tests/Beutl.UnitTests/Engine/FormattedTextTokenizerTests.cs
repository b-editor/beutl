using Beutl.Composition;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;

namespace Beutl.UnitTests.Engine;

public class FormattedTextTokenizerTests
{
    [TestCase("a<b>c</b>d", "a|<b>|c|</b>|d")]
    [TestCase("<b></b>", "<b>|</b>")]
    [TestCase("plain", "plain")]
    [TestCase("", "")]
    // A bracket that stands alone is a part of the text, and the tags after it still are tags.
    [TestCase("3 > 2 <b>c</b>", "3 > 2 |<b>|c|</b>")]
    [TestCase("2 < 3 <b>c</b>", "2 < 3 |<b>|c|</b>")]
    [TestCase("<b>c</b> <", "<b>|c|</b>| <")]
    [TestCase("<<b>>", "<|<b>|>")]
    [TestCase("a < b", "a < b")]
    public void Tokens(string text, string expected)
    {
        var tokenizer = new FormattedTextTokenizer(text);
        tokenizer.Tokenize();
        Assert.That(string.Join('|', tokenizer.Result.Select(token => token.ToString())), Is.EqualTo(expected));
    }

    [Test]
    public void TheClosingTagOfAFontThatIsNotInstalled_LeavesTheFontAroundIt()
    {
        _ = TypefaceProvider.Typeface();
        var block = new TextBlock { Text = { Value = "<font=Roboto><font='Not installed'>a</font>b</font>" }, Size = { Value = 20 } };
        using TextBlock.Resource text = block.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        Assert.That(text.GetTextElements().Select(element => element.FontFamily.Name), Is.EqualTo(new[] { "Roboto", "Roboto" }));
    }
}
