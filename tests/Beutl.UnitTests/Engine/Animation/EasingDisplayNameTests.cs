using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Resources;
using Beutl.Animation.Easings;
using Beutl.Language;

namespace Beutl.UnitTests.Engine.Animation;

[TestFixture]
public class EasingDisplayNameTests
{
    private static readonly Type[] s_builtInEasings = typeof(Easing)
        .Assembly.GetTypes()
        .Where(type =>
            type.IsPublic
            && !type.IsAbstract
            && typeof(Easing).IsAssignableFrom(type)
            && type.GetConstructor(Type.EmptyTypes) is not null
        )
        .ToArray();

    [Test]
    public void Every_built_in_easing_has_a_readable_name_in_every_supported_culture()
    {
        (string Label, CultureInfo Culture)[] cultures =
        [
            ("neutral", CultureInfo.InvariantCulture),
            ("ja", CultureInfo.GetCultureInfo("ja")),
            ("es", CultureInfo.GetCultureInfo("es")),
            ("ko-KR", CultureInfo.GetCultureInfo("ko-KR")),
            ("zh-CN", CultureInfo.GetCultureInfo("zh-CN")),
        ];
        CultureInfo previous = CultureInfo.CurrentUICulture;
        var manager = new ResourceManager("Beutl.Language.GraphicsStrings", typeof(GraphicsStrings).Assembly);
        try
        {
            foreach ((string label, CultureInfo culture) in cultures)
            {
                CultureInfo.CurrentUICulture = culture;
                ResourceSet? resources = manager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
                Assert.That(resources, Is.Not.Null, $"GraphicsStrings has no resource set for {label}");

                foreach (Type type in s_builtInEasings)
                {
                    DisplayAttribute? display = type.GetCustomAttribute<DisplayAttribute>();
                    Assert.That(display, Is.Not.Null, $"{type.Name} has no DisplayAttribute");
                    Assert.That(
                        display!.ResourceType,
                        Is.EqualTo(typeof(GraphicsStrings)),
                        $"{type.Name} must read its name from GraphicsStrings"
                    );

                    string? name = display.GetName();
                    string? translated = resources!.GetString(display.Name!, ignoreCase: false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(name, Is.Not.Null.And.Not.Empty, $"{type.Name} has no name in {label}");
                        Assert.That(name, Is.Not.EqualTo(type.Name), $"{type.Name} shows its class name in {label}");
                        Assert.That(
                            translated,
                            Is.Not.Null.And.Not.Empty,
                            $"{type.Name} is missing from the {label} resource set"
                        );
                    });
                }
            }
        }
        finally
        {
            manager.ReleaseAllResources();
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
