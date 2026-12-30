using System.Globalization;
using Beutl.Utilities;

namespace Beutl.UnitTests.Utilities;

public class TokenizerHelperTests
{
    [Test]
    public void GetSeparator_NullProvider_ReturnsComma()
    {
        char c = TokenizerHelper.GetSeparatorFromFormatProvider(null);
        Assert.That(c, Is.EqualTo(','));
    }

    [Test]
    public void GetSeparator_InvariantCulture_ReturnsComma()
    {
        char c = TokenizerHelper.GetSeparatorFromFormatProvider(CultureInfo.InvariantCulture);
        Assert.That(c, Is.EqualTo(','));
    }

    [TestCase("en-US", ',')]
    [TestCase("de-DE", ';')]
    [TestCase("fr-FR", ';')]
    public void GetSeparator_FollowsTheCulture(string culture, char separator)
    {
        char c = TokenizerHelper.GetSeparatorFromFormatProvider(CultureInfo.GetCultureInfo(culture));
        Assert.That(c, Is.EqualTo(separator));
    }

    [Test]
    public void GetSeparator_NumberFormatInfoDirect_ReturnsComma()
    {
        var nfi = NumberFormatInfo.InvariantInfo;
        char c = TokenizerHelper.GetSeparatorFromFormatProvider(nfi);
        Assert.That(c, Is.EqualTo(','));
    }
}
