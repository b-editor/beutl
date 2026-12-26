using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Graphics;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class MissingMediaFoldersTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"beutl_missing_folders_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Test]
    public void Groups_missing_media_by_an_absent_shared_folder_and_skips_project_and_present_folders()
    {
        string defaultRoot = Path.Combine(_root, "default");
        string absent = Path.Combine(_root, "absent-footage");
        string present = Path.Combine(_root, "present-footage");
        Directory.CreateDirectory(present);
        string projectDir = Path.Combine(_root, "project");
        string absentMedia = Path.Combine(absent, "Shared", "logo.png");
        string presentMedia = Path.Combine(present, "logo.png");
        string insideProject = Path.Combine(projectDir, "resources", "inside.png");
        string outside = Path.Combine(_root, "elsewhere", "logo.png");
        (Project project, Scene scene) = CreateProject(
            projectDir,
            defaultRoot,
            new SharedMediaFolders([new("footage", absent), new("present", present)], defaultRoot)
        );
        AddImage(scene, absentMedia);
        AddImage(scene, absentMedia);
        AddImage(scene, presentMedia);
        AddImage(scene, insideProject);
        AddImage(scene, outside);
        var service = new MissingMediaService(_ => false, new DecoderRegistry(new()));

        IReadOnlyList<MissingMedia> missing = service.FindMissing(scene);
        IReadOnlyList<MissingMediaFolder> folders = service.FindMissingFolders(scene, missing);

        MissingMediaFolder folder = folders.Single();
        Assert.Multiple(() =>
        {
            Assert.That(folder.Name, Is.EqualTo("footage"));
            Assert.That(folder.ExpectedLocation, Is.EqualTo(absent));
            Assert.That(folder.Missing.Select(media => media.ExpectedUri!.LocalPath), Is.All.EqualTo(absentMedia));
            Assert.That(folder.Missing, Has.Count.EqualTo(1), "The same missing file is reported once.");
        });
    }

    [Test]
    public void Includes_a_folder_under_the_default_root_when_no_location_was_set()
    {
        string defaultRoot = Path.Combine(_root, "default");
        string projectDir = Path.Combine(_root, "project");
        string defaultMedia = Path.Combine(defaultRoot, "footage", "logo.png");
        (Project project, Scene scene) = CreateProject(
            projectDir,
            defaultRoot,
            new SharedMediaFolders([], defaultRoot)
        );
        AddImage(scene, defaultMedia);
        var service = new MissingMediaService(_ => false, new DecoderRegistry(new()));

        MissingMediaFolder folder = service.FindMissingFolders(scene).Single();

        Assert.Multiple(() =>
        {
            Assert.That(folder.Name, Is.EqualTo("footage"));
            Assert.That(folder.ExpectedLocation, Is.EqualTo(Path.Combine(defaultRoot, "footage")));
            Assert.That(folder.Missing.Single().ExpectedUri!.LocalPath, Is.EqualTo(defaultMedia));
        });
    }

    [Test]
    public void A_folder_whose_location_exists_but_does_not_hold_the_file_is_not_reported()
    {
        string defaultRoot = Path.Combine(_root, "default");
        string footage = Directory.CreateDirectory(Path.Combine(_root, "footage")).FullName;
        string projectDir = Path.Combine(_root, "project");
        string media = Path.Combine(footage, "missing.png");
        (Project project, Scene scene) = CreateProject(
            projectDir,
            defaultRoot,
            new SharedMediaFolders([new("footage", footage)], defaultRoot)
        );
        AddImage(scene, media);
        var service = new MissingMediaService(_ => false, new DecoderRegistry(new()));

        Assert.That(service.FindMissingFolders(scene), Is.Empty);
    }

    [Test]
    public void The_remote_of_an_absent_folder_comes_from_the_project_without_credentials()
    {
        string defaultRoot = Path.Combine(_root, "default");
        string absent = Path.Combine(_root, "footage");
        string projectDir = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectDir, "Video.bep");
        string scenePath = Path.Combine(projectDir, "Scene", "Scene.scene");
        string elementPath = Path.Combine(projectDir, "Scene", "element.belm");
        var folders = new SharedMediaFolders([new("footage", absent)], defaultRoot);
        var project = new Project { Uri = UriHelper.CreateFromPath(projectPath), SharedMediaFolders = folders };
        var scene = new Scene(64, 64, "Scene") { Uri = UriHelper.CreateFromPath(scenePath) };
        project.Items.Add(scene);
        var element = new Element
        {
            Uri = UriHelper.CreateFromPath(elementPath),
            Length = { Value = MediaTime.FromSeconds(1) },
        };
        element.Objects.Add(
            new SourceImage { Source = { Value = ImageSource.Open(Path.Combine(absent, "logo.png")) } }
        );
        scene.Children.Add(element);
        CoreSerializer.StoreToUri(project, project.Uri!);
        JsonObject json = JsonNode.Parse(File.ReadAllText(projectPath))!.AsObject();
        json["sharedMediaFolders"] = new JsonObject { ["footage"] = "https://user:token@example.com/media.git" };
        File.WriteAllText(projectPath, json.ToJsonString());

        Project restored;
        using (SharedMediaFolders.Use(folders))
        {
            restored = CoreSerializer.RestoreFromUri<Project>(project.Uri!);
        }

        Scene restoredScene = restored.Items.OfType<Scene>().Single();
        var service = new MissingMediaService(_ => false, new DecoderRegistry(new()));
        MissingMediaFolder folder = service.FindMissingFolders(restoredScene).Single();

        Assert.Multiple(() =>
        {
            Assert.That(folder.Name, Is.EqualTo("footage"));
            Assert.That(folder.ExpectedLocation, Is.EqualTo(absent));
            Assert.That(folder.Remote, Is.EqualTo("https://example.com/media.git"));
        });
    }

    private static (Project Project, Scene Scene) CreateProject(
        string projectDir,
        string defaultRoot,
        SharedMediaFolders folders
    )
    {
        var project = new Project
        {
            Uri = UriHelper.CreateFromPath(Path.Combine(projectDir, "Video.bep")),
            SharedMediaFolders = folders,
        };
        var scene = new Scene(64, 64, "Scene")
        {
            Uri = UriHelper.CreateFromPath(Path.Combine(projectDir, "Scene", "Scene.scene")),
        };
        project.Items.Add(scene);
        return (project, scene);
    }

    private static void AddImage(Scene scene, string path)
    {
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(path) } });
        scene.Children.Add(element);
    }
}
