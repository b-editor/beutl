using System.Text.Json;
using Beutl.Api.Services;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Media.Decoding;

namespace Beutl.UnitTests.Editor.FileBrowser;

// A package's templates and materials sit in a directory named after the package ID. The file tab
// shows the name the store has for the package in its place and keeps working on the directory by its real name.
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
        // A name is remembered per package for the whole run, so each test installs a package of its own.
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
    public void A_package_directory_shows_the_package_name_and_keeps_its_name_on_disk()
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
        // By ID the package comes first; by name it comes last.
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
                Is.EqualTo(new[] { _id + ".B", "Zebra Pack" })
            );
        }
        finally
        {
            foreach (FileSystemItemViewModel item in items)
                item.Dispose();
        }
    }

    [Test]
    public void A_listed_directory_takes_the_name_the_store_reports_later()
    {
        // The store has not answered yet, and the nuspec's title is the name of a release.
        string directory = InstallTemplates(_id, "1.0.0", storeName: null);
        using var item = new FileSystemItemViewModel(_thumbnails, directory, true);
        Assert.That(item.Name.Value, Is.EqualTo(_id));

        PackageDisplayNames.Default.Remember(_id, "Old Name");
        item.RefreshLoadedEntries(includeChildren: false);
        Assert.That(item.Name.Value, Is.EqualTo("Old Name"));

        PackageDisplayNames.Default.Remember(_id, "New Name");
        item.RefreshLoadedEntries(includeChildren: false);
        Assert.That(item.Name.Value, Is.EqualTo("New Name"));
    }

    // Lays the files out the way PackageInstaller leaves them: the extracted package with its nuspec, and
    // the payload directory with the marker that names the package and version it came from. The name is
    // the one the store answers with; the nuspec's title is what the store writes there, the release's name.
    private string InstallTemplates(string id, string version, string? storeName)
    {
        string installed = Path.Combine(Helper.InstallPath, $"{id}.{version}");
        Directory.CreateDirectory(installed);
        _directories.Add(installed);
        File.WriteAllText(Path.Combine(installed, $"{id}.{version}.nupkg"), "");
        File.WriteAllText(
            Path.Combine(installed, id + ".nuspec"),
            $"<package><metadata><id>{id}</id><version>{version}</version><title>New release</title><authors>tests</authors><description>tests</description><tags>{PackageKinds.TemplateTag}</tags></metadata></package>"
        );

        string directory = Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), id);
        Directory.CreateDirectory(directory);
        _directories.Add(directory);
        File.WriteAllText(
            Path.Combine(directory, ".beutl-package-owner"),
            JsonSerializer.Serialize(
                new
                {
                    Name = id,
                    Version = version,
                    DeploymentId = Guid.NewGuid().ToString("N"),
                }
            )
        );
        if (storeName is not null)
            PackageDisplayNames.Default.Remember(id, storeName);
        return directory;
    }
}
