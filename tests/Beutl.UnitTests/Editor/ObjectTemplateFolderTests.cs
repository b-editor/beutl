using System.Text.Json.Nodes;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class ObjectTemplateFolderTests
{
    private static readonly string s_root = Path.Combine(Path.GetTempPath(), "beutl-template-folders", "templates");

    [Test]
    public void Templates_of_the_root_stay_at_the_top_and_each_directory_becomes_a_folder()
    {
        ObjectTemplateItem mine = Template("Mine");
        ObjectTemplateItem neon = Template("Neon", "Pack.Neon");
        ObjectTemplateItem glow = Template("Glow", "Pack.Neon", "Lower thirds");
        ObjectTemplateItem intro = Template("Intro", "own folder");

        ObjectTemplateFolder root = Create(mine, neon, glow, intro);

        Assert.Multiple(() =>
        {
            Assert.That(root.Templates, Is.EqualTo(new[] { mine }));
            Assert.That(root.Folders.Select(folder => folder.Name), Is.EqualTo(new[] { "own folder", "Pack.Neon" }));
            ObjectTemplateFolder pack = root.Folders[1];
            Assert.That(pack.Templates, Is.EqualTo(new[] { neon }));
            Assert.That(pack.Folders.Select(folder => folder.Name), Is.EqualTo(new[] { "Lower thirds" }));
            Assert.That(pack.Folders[0].Templates, Is.EqualTo(new[] { glow }));
            Assert.That(root.SkipSingleFolders(), Is.SameAs(root));
        });
    }

    [Test]
    public void A_folder_takes_the_display_name_and_is_ordered_by_it()
    {
        ObjectTemplateItem neon = Template("Neon", "Pack.Zzz");
        ObjectTemplateItem intro = Template("Intro", "Middle");
        string packDirectory = Path.Combine(s_root, "Pack.Zzz");
        var asked = new List<string>();

        ObjectTemplateFolder root = ObjectTemplateFolder.Create(s_root, [neon, intro], directory =>
        {
            asked.Add(directory);
            return directory == packDirectory ? "Alpha Titles" : null;
        });

        Assert.Multiple(() =>
        {
            Assert.That(root.Folders.Select(folder => folder.Name), Is.EqualTo(new[] { "Alpha Titles", "Middle" }));
            Assert.That(asked, Is.EquivalentTo(new[] { packDirectory, Path.Combine(s_root, "Middle") }));
        });
    }

    [Test]
    public void Templates_keep_the_order_they_were_given_in()
    {
        ObjectTemplateItem second = Template("B", "Pack");
        ObjectTemplateItem first = Template("A", "Pack");
        ObjectTemplateItem top = Template("Top");

        ObjectTemplateFolder root = Create(second, top, first);

        Assert.That(root.Folders.Single().Templates, Is.EqualTo(new[] { second, first }));
    }

    // Nothing sets the templates apart, so a menu lists them without a submenu.
    [Test]
    public void Templates_that_share_one_directory_need_no_folder()
    {
        ObjectTemplateItem neon = Template("Neon", "Pack", "Titles");
        ObjectTemplateItem glow = Template("Glow", "Pack", "Titles");

        ObjectTemplateFolder menu = Create(neon, glow).SkipSingleFolders();

        Assert.Multiple(() =>
        {
            Assert.That(menu.Templates, Is.EqualTo(new[] { neon, glow }));
            Assert.That(menu.Folders, Is.Empty);
        });
    }

    [Test]
    public void A_single_package_with_two_directories_shows_those_directories()
    {
        ObjectTemplateItem neon = Template("Neon", "Pack", "Titles");
        ObjectTemplateItem glow = Template("Glow", "Pack", "Lower thirds");

        ObjectTemplateFolder menu = Create(neon, glow).SkipSingleFolders();

        Assert.Multiple(() =>
        {
            Assert.That(menu.Templates, Is.Empty);
            Assert.That(menu.Folders.Select(folder => folder.Name), Is.EqualTo(new[] { "Lower thirds", "Titles" }));
        });
    }

    [Test]
    public void A_template_that_is_not_a_file_below_the_root_belongs_to_the_root()
    {
        var unsaved = new ObjectTemplateItem(
            Guid.NewGuid(),
            typeof(Element),
            typeof(Element),
            new JsonObject(),
            "Unsaved",
            "",
            null
        );
        var outside = new ObjectTemplateItem(
            Guid.NewGuid(),
            typeof(Element),
            typeof(Element),
            new JsonObject(),
            "Outside",
            "",
            Path.Combine(Path.GetDirectoryName(s_root)!, "elsewhere", "Outside.json")
        );

        ObjectTemplateFolder root = Create(unsaved, outside);

        Assert.Multiple(() =>
        {
            Assert.That(root.Templates, Is.EqualTo(new[] { unsaved, outside }));
            Assert.That(root.Folders, Is.Empty);
        });
    }

    [Test]
    public void Flatten_names_the_directories_that_lead_to_each_template()
    {
        ObjectTemplateItem mine = Template("Mine");
        ObjectTemplateItem neon = Template("Neon", "Pack");
        ObjectTemplateItem glow = Template("Glow", "Pack", "Lower thirds");

        (ObjectTemplateItem Template, string? Path)[] flat = Create(mine, neon, glow).Flatten().ToArray();

        Assert.That(
            flat,
            Is.EqualTo(
                new (ObjectTemplateItem, string?)[] { (glow, "Pack / Lower thirds"), (neon, "Pack"), (mine, null) }
            )
        );
    }

    private static ObjectTemplateFolder Create(params ObjectTemplateItem[] templates) =>
        ObjectTemplateFolder.Create(s_root, templates, _ => null);

    private static ObjectTemplateItem Template(string name, params string[] directories)
    {
        string path = Path.Combine([s_root, .. directories, name + ".json"]);
        return new ObjectTemplateItem(
            Guid.NewGuid(),
            typeof(Element),
            typeof(Element),
            new JsonObject(),
            name,
            "",
            path
        );
    }
}
