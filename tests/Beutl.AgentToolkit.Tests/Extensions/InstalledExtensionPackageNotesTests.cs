using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Tools;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Extensions;

// Which of the objects a project could not read belong to an installed extension package, and what is said about it.
[TestFixture]
public sealed class InstalledExtensionPackageNotesTests
{
    private static readonly InstalledExtensionPackage s_psd = new(
        "Beutl.Extensions.PsdTachie",
        "0.1.15",
        ["Beutl.Extensions.PsdTachie"],
        "it uses APIs this Beutl lacks"
    );

    private static readonly InstalledExtensionPackage s_lines = new(
        "Focus.Lines.Package",
        "1.2.0",
        ["FocusLinesAssembly", "FocusLinesHelpers"],
        null
    );

    [Test]
    public void Find_counts_the_type_names_of_each_package_in_the_order_they_first_appear()
    {
        string?[] names =
        [
            "[FocusLinesAssembly]FocusLines.Graphics:FocusLinesDrawable",
            "[Beutl.Extensions.PsdTachie]Beutl.Extensions.PsdTachie.Graphics:PsdTachieDrawable",
            "[FocusLinesHelpers]FocusLines:Helper",
            "[Beutl.Extensions.PsdTachie]Beutl.Extensions.PsdTachie.Graphics:PsdTachieDrawable",
        ];

        var found = InstalledExtensionPackageNotes.Find([s_psd, s_lines], names);

        Assert.That(found, Is.EqualTo(new[] { (s_lines, 2), (s_psd, 2) }));
    }

    [Test]
    public void Find_prefers_the_package_that_brings_the_assembly_to_one_whose_id_it_looks_like()
    {
        var alpha = new InstalledExtensionPackage("Alpha", "1.0.0", ["Other"], null);
        var zeta = new InstalledExtensionPackage("Zeta", "1.0.0", ["Alpha"], null);
        // A package whose assemblies are not known, because it could not be read, is still named by its id.
        var unread = new InstalledExtensionPackage("Unread", "1.0.0", [], "it could not be read");
        string?[] names = ["[Alpha]Alpha:Thing", "[Unread]Unread:Thing"];

        var found = InstalledExtensionPackageNotes.Find([alpha, zeta, unread], names);

        Assert.That(found, Is.EqualTo(new[] { (zeta, 1), (unread, 1) }));
    }

    [Test]
    public void FindUnresolved_puts_down_to_a_package_only_the_types_that_did_not_resolve()
    {
        RecoveryIncident[] incidents =
        [
            new(
                "scene",
                "Scene",
                "a.belm",
                nameof(FallbackReason.TypeNotFound),
                "[FocusLinesAssembly]FocusLines.Graphics:FocusLinesDrawable",
                null
            ),
            // Its type loaded and its saved values failed to read, which is not the package's doing.
            new(
                "scene",
                "Scene",
                "b.belm",
                nameof(FallbackReason.DeserializationFailed),
                "[FocusLinesAssembly]FocusLines.Graphics:FocusLinesDrawable",
                "bad value"
            ),
        ];

        var found = InstalledExtensionPackageNotes.FindUnresolved([s_psd, s_lines], incidents);

        Assert.That(found, Is.EqualTo(new[] { (s_lines, 1) }));
    }

    [Test]
    public void Find_names_the_package_by_the_assembly_of_the_type_and_ignores_names_it_does_not_know()
    {
        string?[] names =
        [
            // A package that is not installed.
            "[Beutl.Engine]Beutl.Graphics.Shapes:RectShape",
            "[Missing.Assembly]Missing.Namespace:Thing",
            // Not written with an assembly, or not written at all.
            "Beutl.Extensions.PsdTachie.Graphics:PsdTachieDrawable",
            "[]Nothing:Here",
            "[",
            "",
            null,
            // The assembly of the type itself decides, not one of a type argument.
            "[Beutl.Engine]Beutl:Wrapper<[Beutl.Extensions.PsdTachie]Beutl.Extensions.PsdTachie.Graphics:PsdTachieDrawable>",
            // As the editor writes a nested type, a name in another case, and a type argument of another package.
            "[beutl.extensions.psdtachie]Beutl.Extensions.PsdTachie.Graphics:Outer:Inner",
            "[Beutl.Extensions.PsdTachie]Beutl.Extensions.PsdTachie:Box<[Beutl.Engine]Beutl:Thing>",
        ];

        var found = InstalledExtensionPackageNotes.Find([s_psd], names);

        Assert.That(found, Is.EqualTo(new[] { (s_psd, 2) }));
    }

    [Test]
    public void Find_names_a_package_whose_assemblies_are_unknown_by_its_id()
    {
        var unreadable = new InstalledExtensionPackage("Beutl.Extensions.Unreadable", "2.0.0", [], "could not be read");

        var found = InstalledExtensionPackageNotes.Find(
            [unreadable],
            ["[Beutl.Extensions.Unreadable]Beutl.Extensions.Unreadable:Thing"]
        );

        Assert.That(found, Is.EqualTo(new[] { (unreadable, 1) }));
    }

    [Test]
    public void Find_without_installed_packages_finds_nothing()
    {
        Assert.That(InstalledExtensionPackageNotes.Find([], ["[Beutl.Extensions.PsdTachie]A:B"]), Is.Empty);
    }

    [Test]
    public void Describe_names_each_package_with_its_version_objects_and_why()
    {
        string text = InstalledExtensionPackageNotes.Describe([(s_psd, 19), (s_lines, 1)]);

        // A package that did not load says why; one that loaded says that its types did not.
        Assert.That(
            text,
            Is.EqualTo(
                "Beutl.Extensions.PsdTachie 0.1.15 (19 object(s); it uses APIs this Beutl lacks); "
                    + "Focus.Lines.Package 1.2.0 (1 object(s); its types could not be loaded here: they may need the editor's UI types, "
                    + "or this version of the package may not have them)"
            )
        );
    }
}
