using System.Globalization;
using Beutl.Language;

namespace Beutl.UnitTests.Language;

[TestFixture]
public class LocalizeServiceTests
{
    [Test]
    public void SupportedCultures_returns_all_supported_cultures()
    {
        string[] names = LocalizeService.Instance.SupportedCultures().Select(x => x.Name).ToArray();

        Assert.That(
            names,
            Is.EquivalentTo(
                new[] { "en-US", "ja-JP", "zh-CN", "ko-KR", "es", "de", "fr", "it", "pl", "pt-BR", "ru", "tr", "vi" }
            )
        );
    }

    [TestCase("es-MX", "es")]
    [TestCase("es-ES", "es")]
    [TestCase("es", "es")]
    [TestCase("en-US", "en-US")]
    [TestCase("ja-JP", "ja-JP")]
    [TestCase("ko-KR", "ko-KR")]
    [TestCase("zh-CN", "zh-CN")]
    [TestCase("de-DE", "de")]
    [TestCase("fr-CA", "fr")]
    [TestCase("pt-BR", "pt-BR")]
    [TestCase("ru-RU", "ru")]
    [TestCase("vi-VN", "vi")]
    public void ResolveSupportedCulture_maps_a_culture_onto_the_entry_the_picker_holds(string name, string expected)
    {
        CultureInfo? resolved = LocalizeService.Instance.ResolveSupportedCulture(CultureInfo.GetCultureInfo(name));

        Assert.That(resolved?.Name, Is.EqualTo(expected));
        Assert.That(LocalizeService.Instance.SupportedCultures(), Does.Contain(resolved));
    }

    [TestCase("nl-NL")]
    [TestCase("sv-SE")]
    [TestCase("pt-PT")]
    [TestCase("en-GB")]
    [TestCase("")] // The invariant culture.
    public void ResolveSupportedCulture_returns_null_for_an_unsupported_culture(string name)
    {
        Assert.That(LocalizeService.Instance.ResolveSupportedCulture(CultureInfo.GetCultureInfo(name)), Is.Null);
    }
}
