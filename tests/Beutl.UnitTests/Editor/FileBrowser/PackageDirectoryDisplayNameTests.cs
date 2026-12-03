using System.Text.Json;
using Beutl.Api.Services;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Media.Decoding;

namespace Beutl.UnitTests.Editor.FileBrowser;

// A package's templates and materials sit in a directory named after the package ID. The file tab
// shows the package's title in its place and keeps working on the directory by its real name.
[TestFixture]
[NonParallelizable]
public class PackageDirectoryDisplayNameTests
{
    private readonly List<string> _directories = [];
    private FileThumbnailService _thumbnails = null!;
    private ObjectTemplateService _templates = null!;
    private string _id = null!;

    [SetUp]
    public void SetUp()
    {
        // A title is remembered per package version, so each test installs a package of its own.
        _id = $"Beutl.Package.FileBrowserTest.{Guid.NewGuid():N}";
        _templates = new ObjectTemplateService(TestFonts.RenderServices, BeutlEnvironment.GetTemplatesDirectoryPath());
        _thumbnails = new FileThumbnailService(new DecoderRegistry(new()), _templates);
    }

    [TearDown]
    public void TearDown()
    {
        _thumbnails.Dispose();
        _templates.Dispose();
        foreach (string directory in _directories.Where(Directory.Exists))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void A_package_directory_shows_the_package_title_and_keeps_its_name_on_disk()
    {
        string directory = InstallTemplates(_id, "1.0.0", "Neon Titles");

        using var item = new FileSystemItemViewModel(_thumbnails, directory, true);

        Assert.Multiple(() =>
        {
            Assert.That(item.Name.Value, Is.EqualTo("Neon Titles"));
            Assert.That(item.FileName, Is.EqualTo(_id));
            Assert.That(FileBrowserTabViewModel.CreateHeader(directory), Is.EqualTo("Neon Titles"));
        });
    }

    [Test]
    public void A_directory_without_a_package_shows_its_own_name()
    {
        string directory = Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), _id);
        Directory.CreateDirectory(directory);
        _directories.Add(directory);

        using var item = new FileSystemItemViewModel(_thumbnails, directory, true);

        Assert.Multiple(() =>
        {
            Assert.That(item.Name.Value, Is.EqualTo(_id));
            Assert.That(item.FileName, Is.EqualTo(_id));
            Assert.That(FileBrowserTabViewModel.CreateHeader(directory), Is.EqualTo(_id));
        });
    }

    [Test]
    public void Directories_are_listed_in_the_order_of_the_names_they_show()
    {
        // By ID the package comes first; by title it comes last.
        string first = InstallTemplates(_id + ".A", "1.0.0", "Zebra Pack");
        string second = Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), _id + ".B");
        Directory.CreateDirectory(second);
        _directories.Add(second);

        FileSystemItemViewModel[] items = FileSystemEnumerator
            .EnumerateDirectory(_thumbnails, BeutlEnvironment.GetTemplatesDirectoryPath())
            .ToArray();
        try
        {
            Assert.That(
                items.Where(item => item.FullPath == first || item.FullPath == second).Select(item => item.Name.Value),
                Is.EqualTo(new[] { _id + ".B", "Zebra Pack" }));
        }
        finally
        {
            foreach (FileSystemItemViewModel item in items)
                item.Dispose();
        }
    }

    [Test]
    public void A_listed_directory_takes_the_title_of_the_version_that_replaces_it()
    {
        string directory = InstallTemplates(_id, "1.0.0", "Old Title");
        using var item = new FileSystemItemViewModel(_thumbnails, directory, true);
        Assert.That(item.Name.Value, Is.EqualTo("Old Title"));

        InstallTemplates(_id, "2.0.0", "New Title");
        item.RefreshLoadedEntries(includeChildren: false);

        Assert.That(item.Name.Value, Is.EqualTo("New Title"));
    }

    // Lays the files out the way PackageInstaller leaves them: the extracted package with its nuspec, and
    // the payload directory with the marker that names the package and version it came from.
    private string InstallTemplates(string id, string version, string title)
    {
        string installed = Path.Combine(Helper.InstallPath, $"{id}.{version}");
        Directory.CreateDirectory(installed);
        _directories.Add(installed);
        File.WriteAllText(Path.Combine(installed, $"{id}.{version}.nupkg"), "");
        File.WriteAllText(
            Path.Combine(installed, id + ".nuspec"),
            $"<package><metadata><id>{id}</id><version>{version}</version><title>{title}</title><authors>tests</authors><description>tests</description><tags>{PackageKinds.TemplateTag}</tags></metadata></package>");

        string directory = Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), id);
        Directory.CreateDirectory(directory);
        _directories.Add(directory);
        File.WriteAllText(
            Path.Combine(directory, ".beutl-package-owner"),
            JsonSerializer.Serialize(new { Name = id, Version = version, DeploymentId = Guid.NewGuid().ToString("N") }));
        return directory;
    }
}
