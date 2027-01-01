using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.PropertyAdapters;
using Beutl.Services;

namespace Beutl.UnitTests.Editor;

// Effects whose defaults change nothing, or leave nothing to see, start with other values when they are added. Files, scripts and agents keep the defaults.
[TestFixture]
public sealed class InitialValuesTests
{
    private static readonly string[] s_effects =
    [
        "Blur: Sigma 10, 10",
        "ColorShift: RedOffset -8, 0; BlueOffset 8, 0",
        "Dilate: RadiusX 5; RadiusY 5",
        "DropShadow: Position 10, 10; Sigma 10, 10; Color #99000000",
        "Erode: RadiusX 5; RadiusY 5",
        "FlatShadow: Angle 45; Length 60",
        "InnerShadow: Position 8, 8; Sigma 6, 6; Color #99000000",
        "Negaposi: Red 255; Green 255; Blue 255",
    ];

    private static IEnumerable<Type> Effects()
        => typeof(FilterEffect).Assembly.GetTypes()
            .Where(type => type.IsAssignableTo(typeof(FilterEffect)) && !type.IsAbstract && type.GetConstructor([]) is not null);

    [Test, SetCulture("en-US")]
    public void Effects_that_would_show_nothing_start_with_other_values_when_they_are_added()
        => Assert.That(Effects().Select(Describe).OfType<string>().Order(), Is.EqualTo(s_effects));

    [Test]
    public void A_reset_goes_back_to_the_values_an_effect_is_added_with()
        => Assert.Multiple(() =>
        {
            foreach (Type type in Effects().Where(type => type.IsAssignableTo(typeof(IHasInitialValues))))
            {
                var loaded = (FilterEffect)Activator.CreateInstance(type)!;
                var added = (FilterEffect)LibraryItemFactory.CreateInstance(null, null, type);
                foreach ((IProperty property, IProperty initial) in Settings(loaded).Zip(Settings(added)))
                {
                    object? reset = PropertyAdapterFactory.CreateAdapter(property, loaded).GetDefaultValue();
                    Assert.That(reset, Is.EqualTo(initial.Value), $"{type.Name}.{property.Name}");
                }
            }
        });

    // Without what each object has of its own, such as its brush and its ID.
    private static IEnumerable<IProperty> Settings(object effect)
        => ((EngineObject)effect).Properties.Where(property => property.ValueType.IsValueType && property.ValueType != typeof(Guid));

    private static string? Describe(Type type)
    {
        IEnumerable<IProperty> before = Settings(Activator.CreateInstance(type)!);
        IEnumerable<IProperty> after = Settings(LibraryItemFactory.CreateInstance(null, null, type));
        string[] changes = [.. before.Zip(after)
            .Where(pair => !Equals(pair.First.Value, pair.Second.Value))
            .Select(pair => $"{pair.Second.Name} {pair.Second.Value}")];
        return changes.Length == 0 ? null : $"{type.Name}: {string.Join("; ", changes)}";
    }
}
