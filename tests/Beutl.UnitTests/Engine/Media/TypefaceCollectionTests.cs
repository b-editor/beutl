using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media;

[TestFixture]
public class TypefaceCollectionTests
{
    // A material package can ship a font the system already has, so the same
    // family/style/weight arrives twice. FontManager builds its map during static
    // initialization, so throwing here takes the whole process down at startup.
    [Test]
    public void Create_KeepsTheFirstEntry_WhenTwoTypefacesShareAKey()
    {
        SKTypeface first = SKTypeface.Default;
        SKTypeface second = SKTypeface.Default;

        var collection = TypefaceCollection.Create([first, second]);

        Assert.Multiple(() =>
        {
            Assert.That(collection, Has.Count.EqualTo(1));
            Assert.That(collection.Values[0], Is.SameAs(first));
        });
    }

    [TestCase(FontStyle.Italic, 1, ExpectedResult = "Italic 400")]
    [TestCase(FontStyle.Italic, 437, ExpectedResult = "Italic 400")]
    [TestCase(FontStyle.Italic, 550, ExpectedResult = "Italic 400")]
    [TestCase(FontStyle.Italic, 560, ExpectedResult = "Italic 700")]
    [TestCase(FontStyle.Italic, 575, ExpectedResult = "Italic 700")]
    [TestCase(FontStyle.Italic, 600, ExpectedResult = "Italic 700")]
    [TestCase(FontStyle.Italic, 1000, ExpectedResult = "Italic 700")]
    [TestCase(FontStyle.Normal, 490, ExpectedResult = "Normal 400")]
    [TestCase(FontStyle.Normal, 550, ExpectedResult = "Normal 600")]
    [TestCase(FontStyle.Oblique, 550, ExpectedResult = "Normal 600")]
    public string Get_KeepsTheStyle_WhereTheFamilyLacksTheWeight(FontStyle style, int weight)
    {
        var family = new FontFamily("Test");
        Dictionary<Typeface, string> faces = new (FontStyle Style, int Weight)[]
            { (FontStyle.Normal, 400), (FontStyle.Normal, 600), (FontStyle.Normal, 700), (FontStyle.Italic, 400), (FontStyle.Italic, 700) }
            .ToDictionary(face => new Typeface(family, face.Style, (FontWeight)face.Weight), face => $"{face.Style} {face.Weight}");

        return faces.Get(new Typeface(family, style, (FontWeight)weight));
    }
}
