using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

public class WebPageCollectionTests
{
    private string _root = null!;
    private string _projectDirectory = null!;
    private string _pageDirectory = null!;
    private Project _project = null!;
    private ImageSource _image = null!;
    private HtmlSource _page = null!;
    private HtmlSource _otherPage = null!;

    [SetUp]
    public void SetUp()
    {
        _root = FilePathComparison.ResolveCanonicalPath(Directory.CreateTempSubdirectory("beutl-pages-").FullName);
        _projectDirectory = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        _pageDirectory = Directory.CreateDirectory(Path.Combine(_root, "site")).FullName;
        Directory.CreateDirectory(Path.Combine(_pageDirectory, "assets"));
        File.WriteAllText(Path.Combine(_pageDirectory, "assets", "style.css"), "body { color: red; }");
        File.WriteAllText(Path.Combine(_pageDirectory, "index.html"), "<link href=\"assets/style.css\"><img src=\"assets/a.png\">");
        File.WriteAllText(Path.Combine(_pageDirectory, "other.html"), "<p>other</p>");
        _image = TestImages.WriteImage(Path.Combine(_pageDirectory, "assets", "a.png"));
        _page = HtmlSource.Open(Path.Combine(_pageDirectory, "index.html"));
        _otherPage = HtmlSource.Open(Path.Combine(_pageDirectory, "other.html"));

        var sceneUri = new Uri(Path.Combine(_projectDirectory, "main.scene"));
        CoreSerializer.StoreToUri(new Scene(64, 64, "Main"), sceneUri);
        Scene scene = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        _project = new Project { Uri = new Uri(Path.Combine(_projectDirectory, "main.bep")) };
        _project.Items.Add(scene);
        // The image comes first, so that it must still join the copy of the page.
        Add(scene, new SourceImage { Source = { Value = _image } });
        Add(scene, new HtmlClip { Source = { Value = _page } });
        Add(scene, new HtmlClip { Source = { Value = _otherPage } });
        CoreSerializer.StoreToUri(_project, _project.Uri);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public async Task Relocating_a_page_keeps_its_files_around_it()
    {
        RelocationResult result = await new ResourceRelocationService().RelocateFileSourcesAsync(
            ExternalResourceCollector.Collect(_project, _projectDirectory).FileSources, _project, _projectDirectory);

        Assert.That(result.FailedResources, Is.Empty);
        Assert.That(result.SuccessCount, Is.EqualTo(3));
        AssertCopiedTogether();
    }

    [Test]
    public async Task Collecting_a_page_keeps_its_files_around_it_and_in_use()
    {
        var service = new ProjectAssetService(new DecoderRegistry(new()));
        var paths = new ProjectAssetPaths(_project);
        ProjectAssetService.Analysis analysis = Analyze();
        Assert.That(analysis.Preview.External, Has.Length.EqualTo(1));

        await service.ApplyAsync(_project, paths, analysis, ProjectAssetAction.Collect, analysis.Preview.External, CancellationToken.None);

        AssertCopiedTogether();
        ProjectAssetPreview after = Analyze().Preview;
        Assert.That(after.External, Is.Empty);
        Assert.That(after.Unused, Is.Empty);

        ProjectAssetService.Analysis Analyze()
            => service.Analyze(paths, ProjectAssetReferences.Capture(_project, [], [], CancellationToken.None), Guid.NewGuid(), CancellationToken.None);
    }

    [Test]
    public async Task Cleanup_leaves_the_images_that_only_a_collected_page_shows()
    {
        Scene scene = _project.Items.OfType<Scene>().Single();
        scene.Children.RemoveAt(0);
        File.Delete(Path.Combine(_projectDirectory, "0.belm"));
        CoreSerializer.StoreToUri(_project, _project.Uri!);
        var service = new ProjectAssetService(new DecoderRegistry(new()));
        var paths = new ProjectAssetPaths(_project);
        ProjectAssetService.Analysis analysis = Analyze();

        await service.ApplyAsync(_project, paths, analysis, ProjectAssetAction.Collect, analysis.Preview.External, CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(_page.Uri.LocalPath)!, "assets", "a.png")), Is.True);
        Assert.That(Analyze().Preview.Unused, Is.Empty);

        ProjectAssetService.Analysis Analyze()
            => service.Analyze(paths, ProjectAssetReferences.Capture(_project, [], [], CancellationToken.None), Guid.NewGuid(), CancellationToken.None);
    }

    private void AssertCopiedTogether()
    {
        string folder = Path.GetDirectoryName(_page.Uri.LocalPath)!;
        Assert.Multiple(() =>
        {
            Assert.That(Path.GetDirectoryName(folder), Is.EqualTo(Path.Combine(_projectDirectory, "resources")));
            Assert.That(Path.GetFileName(_page.Uri.LocalPath), Is.EqualTo("index.html"));
            Assert.That(_otherPage.Uri.LocalPath, Is.EqualTo(Path.Combine(folder, "other.html")));
            Assert.That(_image.Uri.LocalPath, Is.EqualTo(Path.Combine(folder, "assets", "a.png")));
            Assert.That(File.Exists(Path.Combine(folder, "assets", "style.css")), Is.True);
        });
    }

    private void Add(Scene scene, EngineObject obj)
    {
        var element = new Element
        {
            Uri = new Uri(Path.Combine(_projectDirectory, $"{scene.Children.Count}.belm")),
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = scene.Children.Count },
        };
        element.AddObject(obj);
        scene.Children.Add(element);
    }
}
