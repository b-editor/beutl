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

    [Test]
    public async Task Cleanup_leaves_every_file_of_a_collected_page_however_large_its_folder_grows()
    {
        Scene scene = _project.Items.OfType<Scene>().Single();
        scene.Children.RemoveAt(0);
        File.Delete(Path.Combine(_projectDirectory, "0.belm"));
        CoreSerializer.StoreToUri(_project, _project.Uri!);
        File.WriteAllText(_page.Uri.LocalPath, "<script>new Image().src = 'assets/' + name + '.png';</script>");
        var service = new ProjectAssetService(new DecoderRegistry(new()));
        var paths = new ProjectAssetPaths(_project);
        ProjectAssetService.Analysis analysis = Analyze();
        await service.ApplyAsync(_project, paths, analysis, ProjectAssetAction.Collect, analysis.Preview.External, CancellationToken.None);

        string folder = Path.GetDirectoryName(_page.Uri.LocalPath)!;
        Assert.That(File.Exists(Path.Combine(folder, "assets", "a.png")), Is.True);
        for (int i = 0; i <= 2000; i++) File.WriteAllBytes(Path.Combine(folder, "assets", $"{i}.bin"), []);
        string loose = Path.Combine(_projectDirectory, "resources", "loose.png");
        TestImages.WriteImage(loose);

        Assert.That(Analyze().Preview.Unused.Select(item => item.Path), Is.EqualTo(new[] { loose }));

        ProjectAssetService.Analysis Analyze()
            => service.Analyze(paths, ProjectAssetReferences.Capture(_project, [], [], CancellationToken.None), Guid.NewGuid(), CancellationToken.None);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_file_moved_aside_can_return_to_the_folder_of_a_page_in_use(bool retainedOnly)
    {
        var service = new ProjectAssetService(new DecoderRegistry(new()));
        var paths = new ProjectAssetPaths(_project);
        string page = Path.Combine(paths.Resources, "site", "index.html");
        string image = Path.Combine(paths.Resources, "site", "images", "bg.png");
        Directory.CreateDirectory(Path.GetDirectoryName(image)!);
        File.WriteAllText(page, "<img src=\"images/bg.png\">");
        TestImages.WriteImage(image);
        ProjectAssetService.Analysis analysis = Analyze(inUse: false);
        await service.ApplyAsync(_project, paths, analysis, ProjectAssetAction.Quarantine, analysis.Preview.Unused, CancellationToken.None);

        analysis = Analyze(inUse: true);
        ProjectAssetItem item = analysis.Preview.Quarantined.Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.CanApply(ProjectAssetAction.Restore), Is.True);
            Assert.That(item.CanApply(ProjectAssetAction.Delete), Is.False);
        });

        await service.ApplyAsync(_project, paths, analysis, ProjectAssetAction.Restore, [item], CancellationToken.None);

        Assert.That(File.Exists(image), Is.True);
        Assert.That(Analyze(inUse: true).Preview.Unused.Where(unused => unused.CanApply(ProjectAssetAction.Quarantine)), Is.Empty);

        ProjectAssetService.Analysis Analyze(bool inUse) => AnalyzeWithPage(service, paths, inUse ? page : null, retainedOnly);
    }

    [Test]
    public void A_file_moved_aside_from_a_page_folder_cannot_replace_another_but_can_be_deleted()
    {
        var service = new ProjectAssetService(new DecoderRegistry(new()));
        var paths = new ProjectAssetPaths(_project);
        string page = Path.Combine(paths.Resources, "site", "index.html");
        string image = Path.Combine(paths.Resources, "site", "images", "bg.png");
        string aside = Path.Combine(paths.Trash, Guid.NewGuid().ToString("N"), "site", "images", "bg.png");
        Directory.CreateDirectory(Path.GetDirectoryName(image)!);
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        File.WriteAllText(page, "<img src=\"images/bg.png\">");
        TestImages.WriteImage(image);
        TestImages.WriteImage(aside);

        ProjectAssetItem item = AnalyzeWithPage(service, paths, page, retainedOnly: false).Preview.Quarantined.Single();

        Assert.Multiple(() =>
        {
            Assert.That(item.Issue, Is.EqualTo(ProjectAssetIssue.DestinationExists));
            Assert.That(item.CanApply(ProjectAssetAction.Restore), Is.False);
            Assert.That(item.CanApply(ProjectAssetAction.Delete), Is.True);
        });
    }

    [Test]
    public void A_file_moved_aside_that_is_itself_in_use_stays_where_it_is()
    {
        var service = new ProjectAssetService(new DecoderRegistry(new()));
        var paths = new ProjectAssetPaths(_project);
        string page = Path.Combine(paths.Resources, "site", "index.html");
        string aside = Path.Combine(paths.Trash, Guid.NewGuid().ToString("N"), "site", "images", "bg.png");
        Directory.CreateDirectory(Path.GetDirectoryName(page)!);
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        File.WriteAllText(page, "<img src=\"images/bg.png\">");
        TestImages.WriteImage(aside);
        ProjectAssetReferences references = ProjectAssetReferences.Capture(_project, [], [], CancellationToken.None);
        references.InUse.UnionWith([page, aside]);

        ProjectAssetItem item = service.Analyze(paths, references, Guid.NewGuid(), CancellationToken.None).Preview.Quarantined.Single();

        Assert.Multiple(() =>
        {
            Assert.That(item.Issue, Is.EqualTo(ProjectAssetIssue.InUse));
            Assert.That(item.CanApply(ProjectAssetAction.Restore), Is.False);
            Assert.That(item.CanApply(ProjectAssetAction.Delete), Is.False);
        });
    }

    private ProjectAssetService.Analysis AnalyzeWithPage(ProjectAssetService service, ProjectAssetPaths paths, string? page, bool retainedOnly)
    {
        ProjectAssetReferences references = ProjectAssetReferences.Capture(_project, [], [], CancellationToken.None);
        if (page != null) (retainedOnly ? references.RetainedByHistory : references.InUse).Add(page);
        return service.Analyze(paths, references, Guid.NewGuid(), CancellationToken.None);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_page_above_the_project_keeps_the_files_that_it_names_in_the_project(bool relocate)
    {
        Directory.CreateDirectory(Path.Combine(_projectDirectory, "resources"));
        TestImages.WriteImage(Path.Combine(_projectDirectory, "resources", "logo.png"));
        File.WriteAllText(Path.Combine(_projectDirectory, "unrelated.txt"), "");
        string page = Path.Combine(_root, "above.html");
        File.WriteAllText(page, "<img src=\"project/resources/logo.png\">");
        _page.ReadFrom(new Uri(page));

        if (relocate)
        {
            RelocationResult result = await new ResourceRelocationService().RelocateFileSourcesAsync(
                ExternalResourceCollector.Collect(_project, _projectDirectory).FileSources, _project, _projectDirectory);
            Assert.That(result.FailedResources, Is.Empty);
        }
        else
        {
            var service = new ProjectAssetService(new DecoderRegistry(new()));
            var paths = new ProjectAssetPaths(_project);
            ProjectAssetService.Analysis analysis = service.Analyze(
                paths, ProjectAssetReferences.Capture(_project, [], [], CancellationToken.None), Guid.NewGuid(), CancellationToken.None);
            await service.ApplyAsync(_project, paths, analysis, ProjectAssetAction.Collect, analysis.Preview.External, CancellationToken.None);
        }

        string folder = Path.GetDirectoryName(_page.Uri.LocalPath)!;
        Assert.Multiple(() =>
        {
            Assert.That(Path.GetDirectoryName(folder), Is.EqualTo(Path.Combine(_projectDirectory, "resources")));
            Assert.That(File.Exists(Path.Combine(folder, "project", "resources", "logo.png")), Is.True);
            Assert.That(File.Exists(Path.Combine(folder, "project", "unrelated.txt")), Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_file_named_through_a_link_outside_the_page_folder_is_not_copied_outside_the_copy(bool relocate)
    {
        // With packages in its folder, the page is searched for the files that it names.
        Directory.CreateDirectory(Path.Combine(_pageDirectory, "node_modules"));
        File.WriteAllText(Path.Combine(_pageDirectory, "node_modules", "package.js"), "");
        SymbolicLinks.CreateOrIgnore(Path.Combine(_root, "x"), _pageDirectory, directory: true);
        File.WriteAllText(_page.Uri.LocalPath, "<link href=\"assets/style.css\"><img src=\"../x/assets/a.png\">");
        string outside = Path.Combine(_projectDirectory, "resources", "x", "assets", "a.png");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "kept");

        if (relocate)
        {
            RelocationResult result = await new ResourceRelocationService().RelocateFileSourcesAsync(
                ExternalResourceCollector.Collect(_project, _projectDirectory).FileSources, _project, _projectDirectory);
            Assert.That(result.FailedResources, Is.Empty);
        }
        else
        {
            var service = new ProjectAssetService(new DecoderRegistry(new()));
            var paths = new ProjectAssetPaths(_project);
            ProjectAssetService.Analysis analysis = service.Analyze(
                paths, ProjectAssetReferences.Capture(_project, [], [], CancellationToken.None), Guid.NewGuid(), CancellationToken.None);
            ProjectAssetItem[] pages = [.. analysis.Preview.External.Where(item => item.Path == _page.Uri.LocalPath)];
            await service.ApplyAsync(_project, paths, analysis, ProjectAssetAction.Collect, pages, CancellationToken.None);
        }

        string folder = Path.GetDirectoryName(_page.Uri.LocalPath)!;
        Assert.Multiple(() =>
        {
            Assert.That(Path.GetDirectoryName(folder), Is.EqualTo(Path.Combine(_projectDirectory, "resources")));
            Assert.That(File.Exists(Path.Combine(folder, "assets", "style.css")), Is.True);
            Assert.That(File.ReadAllText(outside), Is.EqualTo("kept"));
        });
    }

    [Test]
    public void The_copy_of_a_page_file_stays_in_the_folder_of_the_copy()
    {
        string copy = Path.Combine(_projectDirectory, "resources", "site");
        Assert.That(WebPageFiles.GetCopyPath(_pageDirectory, Path.Combine(_pageDirectory, "..a.png"), copy),
            Is.EqualTo(Path.Combine(copy, "..a.png")));
        Assert.Throws<IOException>(() => WebPageFiles.GetCopyPath(_pageDirectory, Path.Combine(_root, "site2", "a.png"), copy));
    }

    [TestCase("resources/index.html", "logo.png", "logo.png", false)]
    [TestCase("resources/index.html", "logo.png", "logo.png", true)]
    [TestCase("index.html", "resources/images/logo.png", "images/logo.png", false)]
    public async Task A_file_moved_aside_that_a_page_in_a_shared_folder_names_can_return_but_not_be_deleted(
        string pagePath, string name, string imagePath, bool retainedOnly)
    {
        var service = new ProjectAssetService(new DecoderRegistry(new()));
        var paths = new ProjectAssetPaths(_project);
        string page = Path.GetFullPath(Path.Combine(_projectDirectory, pagePath));
        string image = Path.GetFullPath(Path.Combine(paths.Resources, imagePath));
        string other = Path.Combine(paths.Resources, "other.png");
        Directory.CreateDirectory(Path.GetDirectoryName(image)!);
        File.WriteAllText(page, $"<img src=\"{name}\">");
        TestImages.WriteImage(image);
        TestImages.WriteImage(other);
        ProjectAssetService.Analysis analysis = AnalyzeWithPage(service, paths, null, retainedOnly);
        await service.ApplyAsync(_project, paths, analysis, ProjectAssetAction.Quarantine, analysis.Preview.Unused, CancellationToken.None);

        analysis = AnalyzeWithPage(service, paths, page, retainedOnly);
        ProjectAssetItem item = analysis.Preview.Quarantined.Single(item => item.Destination == image);
        ProjectAssetItem unnamed = analysis.Preview.Quarantined.Single(item => item.Destination == other);
        Assert.Multiple(() =>
        {
            Assert.That(item.DeleteIssue, Is.EqualTo(retainedOnly ? ProjectAssetIssue.EditHistory : ProjectAssetIssue.InUse));
            Assert.That(item.CanApply(ProjectAssetAction.Restore), Is.True);
            Assert.That(item.CanApply(ProjectAssetAction.Delete), Is.False);
            Assert.That(unnamed.CanApply(ProjectAssetAction.Delete), Is.True);
        });

        await service.ApplyAsync(_project, paths, analysis, ProjectAssetAction.Restore, [item], CancellationToken.None);

        Assert.That(File.Exists(image), Is.True);
        Assert.That(AnalyzeWithPage(service, paths, page, retainedOnly).Preview.Unused
            .Where(unused => unused.CanApply(ProjectAssetAction.Quarantine)), Is.Empty);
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
