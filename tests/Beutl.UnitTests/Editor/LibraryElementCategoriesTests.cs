using System.Globalization;
using Beutl.Audio.Effects;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.Media;
using Beutl.Services;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class LibraryElementCategoriesTests
{
    private LibraryService _library = null!;

    [SetUp]
    public void SetUp() => _library = new LibraryService();

    [TearDown]
    public void TearDown() => _library.Dispose();

    [Test]
    public void Every_built_in_object_but_the_portal_has_a_category_and_nothing_is_left_over()
    {
        LibraryRegistrar.RegisterAll(_library);

        IReadOnlyList<LibraryElementCategory> categories = LibraryElementCategories.Collect(_library.Items);

        Assert.Multiple(() =>
        {
            Assert.That(categories.Select(category => category.Category.Title), Is.EqualTo(new[]
            {
                Strings.Library_Shapes, Strings.Library_TextAndMedia, Strings.Library_Generators,
                GraphicsStrings.LibraryGroup3D, Strings.Library_GroupsAndReferences,
            }));
            Assert.That(categories.SelectMany(category => category.Items).Select(LibraryElementCategories.FindType),
                Is.EquivalentTo(_library.GetTypesFromFormat(KnownLibraryItemFormats.EngineObject).Except([typeof(Beutl.ProjectSystem.PortalObject)])));
        });
    }

    // The categories are found by their IDs and types, so the language that the items were registered in does not matter.
    [TestCase("de")]
    [TestCase("ja")]
    public void The_language_of_the_registration_does_not_matter(string language)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            LibraryRegistrar.RegisterAll(_library);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }

        IReadOnlyList<LibraryElementCategory> categories = LibraryElementCategories.Collect(_library.Items);

        Assert.That(categories.Select(category => category.Category.Id), Has.None.Null);
        Assert.That(categories, Has.Count.EqualTo(5));
    }

    [Test]
    public void An_extension_has_its_groups_as_categories_and_the_rest_at_the_end()
    {
        _library.Register<StrokeTestObject>(KnownLibraryItemFormats.EngineObject, "Ungrouped");
        _library.RegisterGroup("Weather", "Rain and snow", "Test.Weather", group => group
            .Add<RainTestObject>(KnownLibraryItemFormats.EngineObject, "Rain")
            .Add<EllipseShape>(KnownLibraryItemFormats.EngineObject, "Sun")
            .AddGroup("Winter", winter => winter.Add<SnowTestObject>(KnownLibraryItemFormats.EngineObject, "Snow")));
        _library.RegisterGroup("Without an ID", group => group.Add<TextBlock>(KnownLibraryItemFormats.EngineObject, "Title"));
        _library.RegisterGroup(GraphicsStrings.LibraryGroup3D, null, KnownLibraryGroupIds.ThreeD, group => group
            .Add<Cube3D>(KnownLibraryItemFormats.EngineObject, "Cube"));

        IReadOnlyList<LibraryElementCategory> categories = LibraryElementCategories.Collect(_library.Items);

        Assert.Multiple(() =>
        {
            Assert.That(categories.Select(category => category.Category.Title),
                Is.EqualTo(new[] { GraphicsStrings.LibraryGroup3D, "Weather", "Without an ID", Strings.Others }));
            Assert.That(categories[1].Category.Description, Is.EqualTo("Rain and snow"));
            Assert.That(categories[1].Items.Select(item => item.DisplayName), Is.EqualTo(new[] { "Rain", "Sun", "Snow" }),
                "A shape of the editor stays in the group, and a group inside a group belongs to the outer one.");
            Assert.That(categories[3].Items.Select(item => item.DisplayName), Is.EqualTo(new[] { "Ungrouped" }));
        });
    }

    // What other tabs of the library show is not among the elements, but what only a drag can use, such as a brush, is.
    [Test]
    public void Effects_are_left_out_and_values_for_a_drag_stay()
    {
        _library.Register<Blur>(KnownLibraryItemFormats.FilterEffect, "Blur");
        _library.Register<DelayEffect>(KnownLibraryItemFormats.AudioEffect, "Delay");
        _library.Register<SolidColorBrush>(KnownLibraryItemFormats.Brush, "Brush");
        _library.AddMultiple("Shape and effect", item => item
            .Bind<Blur>(KnownLibraryItemFormats.FilterEffect)
            .Bind<EllipseShape>(KnownLibraryItemFormats.EngineObject));

        IReadOnlyList<LibraryElementCategory> categories = LibraryElementCategories.Collect(_library.Items);

        Assert.That(categories.SelectMany(category => category.Items).Select(item => (item.DisplayName, LibraryElementCategories.FindType(item))),
            Is.EquivalentTo(new[] { ("Brush", typeof(SolidColorBrush)), ("Shape and effect", typeof(EllipseShape)) }));
    }

    private sealed class StrokeTestObject;

    private sealed class RainTestObject;

    private sealed class SnowTestObject;
}
