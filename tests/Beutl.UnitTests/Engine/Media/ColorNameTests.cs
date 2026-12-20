using Beutl.Graphics;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Media;

public class ColorNameTests
{
    [TestCase("Red")]
    [TestCase("red")]
    [TestCase("RED")]
    [TestCase("rEd")]
    public void TryParse_MatchesANameWhateverItsCase(string name)
    {
        Assert.That(Color.TryParse(name, out Color color), Is.True);
        Assert.That(color, Is.EqualTo(Colors.Red));
    }

    [TestCase("red")]
    [TestCase("CORNFLOWERBLUE")]
    [TestCase("cornflowerblue")]
    public void TryParse_OfASpan_MatchesANameWhateverItsCase(string name)
    {
        Assert.That(Color.TryParse(name.AsSpan(), out Color color), Is.True);
        Assert.That(color, Is.EqualTo(Color.Parse(name.ToUpperInvariant())));
    }

    [Test]
    public void Parse_ReadsALowerCaseCssName()
    {
        Assert.That(Color.Parse("cornflowerblue"), Is.EqualTo(Colors.CornflowerBlue));
        Assert.That(Color.Parse("red".AsSpan()), Is.EqualTo(Colors.Red));
    }

    // A page writes CSS color names in lower case, for example as the default of a color variable.
    [TestCase("red")]
    [TestCase("Red")]
    public void HtmlColorVariable_ReadsACssColorName(string name)
    {
        Assert.That(HtmlColorVariable.TryParseCss(name, out Color color), Is.True);
        Assert.That(color, Is.EqualTo(Colors.Red));
    }

    [Test]
    public void TryParse_RejectsAnUnknownName()
    {
        Assert.That(Color.TryParse("notacolor", out _), Is.False);
    }

    [Test]
    public void ToString_StillWritesTheNameAsDeclared()
    {
        Assert.That(Colors.Red.ToString(), Is.EqualTo("Red"));
        Assert.That(Colors.CornflowerBlue.ToString(), Is.EqualTo("CornflowerBlue"));
    }
}
