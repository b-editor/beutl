using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Beutl.Audio.Effects;
using Beutl.Engine;

namespace Beutl.UnitTests.Engine;

// A percent or degree sign, seconds and milliseconds stand after the number, which the unit of the setting brings, and not in its name.
[TestFixture]
public sealed class UnitNameTests
{
    private static readonly string[] s_languages =
        ["en", "ja", "de", "es", "fr", "it", "ko-KR", "pl", "pt-BR", "ru", "tr", "vi", "zh-CN"];

    // A place between two ends, and a frequency.
    private static readonly string[] s_notPercent = ["SurroundPan", "BaseFrequencyX", "BaseFrequencyY"];

    private static readonly string[] s_signedTimes = ["Interval"];

    private static readonly Regex s_timeUnit = new(@"[（(]\s*(ms|s|sec|seconds?|мс|с|секунды|秒|毫秒|초|giây|sn|saniye|segundos|secondes|secondi|sekundy|Sekunden)\s*[)）]");

    private static IEnumerable<PropertyInfo> Settings()
        => typeof(EngineObject).Assembly.GetTypes().Concat(typeof(DuckingEffect).Assembly.GetTypes())
            .Where(type => type.IsAssignableTo(typeof(EngineObject)))
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(property => property.PropertyType.IsAssignableTo(typeof(IProperty))
                && property.IsDefined(typeof(DisplayAttribute), inherit: false));

    [TestCaseSource(nameof(s_languages))]
    public void No_name_holds_a_percent_or_degree_sign(string language)
    {
        CultureInfo before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            Assert.That(
                Settings().Where(property => property.GetCustomAttribute<DisplayAttribute>()!.GetName() is { } name && (name.Contains('%') || name.Contains('°')))
                    .Select(property => $"{property.DeclaringType!.Name}.{property.Name}"),
                Is.Empty);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    // The echo's interval is a signed time, whose name says what the sign means.
    [TestCaseSource(nameof(s_languages))]
    public void No_name_holds_a_unit_of_time(string language)
    {
        CultureInfo before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            Assert.That(
                Settings().Where(property => property.GetCustomAttribute<DisplayAttribute>()!.GetName() is { } name
                        && s_timeUnit.IsMatch(name) && !s_signedTimes.Contains(property.Name))
                    .Select(property => $"{property.DeclaringType!.Name}.{property.Name}: {property.GetCustomAttribute<DisplayAttribute>()!.GetName()}"),
                Is.Empty);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [Test]
    public void A_number_from_0_to_100_has_a_unit()
        => Assert.That(
            Settings().Where(property => property.PropertyType.IsAssignableTo(typeof(IProperty<float>))
                    && property.GetCustomAttribute<System.ComponentModel.DataAnnotations.RangeAttribute>() is { } range
                    && Convert.ToDouble(range.Minimum) == 0 && Convert.ToDouble(range.Maximum) == 100
                    && !property.IsDefined(typeof(UnitAttribute), inherit: false)
                    && !s_notPercent.Contains(property.Name))
                .Select(property => $"{property.DeclaringType!.Name}.{property.Name}"),
            Is.Empty);
}
