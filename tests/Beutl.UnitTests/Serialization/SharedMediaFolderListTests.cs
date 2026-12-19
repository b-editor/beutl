using System.Text.Json.Nodes;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.Serialization;

// The project file records the shared media folders its files use and the remote each folder comes from (#5767).
[TestFixture]
public class SharedMediaFolderListTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"beutl_shared_media_list_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Test]
    public void A_project_saved_with_an_image_in_footage_lists_the_folder_without_a_remote()
    {
        string footage = Path.Combine(_root, "footage");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"));
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "MyVideo.bep");
        string scenePath = Path.Combine(projectFolder, "Scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string imagePath = Path.Combine(footage, "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        scene.Children.Add(CreateElement(elementPath, imagePath));

        CoreSerializer.StoreToUri(project, project.Uri!);

        JsonObject projectJson = ReadJson(projectPath);
        JsonObject sharedMediaFolders = projectJson["sharedMediaFolders"]!.AsObject();
        string[] keys = [.. projectJson.Select(pair => pair.Key)];
        Assert.Multiple(() =>
        {
            Assert.That(sharedMediaFolders.Select(pair => pair.Key), Is.EqualTo(new[] { "footage" }));
            Assert.That(sharedMediaFolders["footage"], Is.Null);
            Assert.That(keys.IndexOf("sharedMediaFolders"), Is.GreaterThan(keys.IndexOf("variables")));
        });
    }

    [Test]
    public void A_project_saved_with_an_image_in_footage_writes_this_computers_remote()
    {
        string footage = Path.Combine(_root, "footage");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"))
            .WithRemotes([new("footage", "https://example.com/media.git")]);
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "MyVideo.bep");
        string scenePath = Path.Combine(projectFolder, "Scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string imagePath = Path.Combine(footage, "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        scene.Children.Add(CreateElement(elementPath, imagePath));

        CoreSerializer.StoreToUri(project, project.Uri!);

        JsonObject sharedMediaFolders = ReadJson(projectPath)["sharedMediaFolders"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(sharedMediaFolders.Select(pair => pair.Key), Is.EqualTo(new[] { "footage" }));
            Assert.That(sharedMediaFolders["footage"]!.GetValue<string>(),
                Is.EqualTo("https://example.com/media.git"));
        });
    }

    [Test]
    public void A_project_with_no_shared_media_writes_no_shared_media_folders_key()
    {
        var folders = new SharedMediaFolders([], Path.Combine(_root, "default"));
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "MyVideo.bep");
        string scenePath = Path.Combine(projectFolder, "Scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string imagePath = Path.Combine(_root, "media", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        scene.Children.Add(CreateElement(elementPath, imagePath));

        CoreSerializer.StoreToUri(project, project.Uri!);

        JsonObject projectJson = ReadJson(projectPath);
        Assert.That(projectJson.ContainsKey("sharedMediaFolders"), Is.False);
    }

    [Test]
    public void A_listed_folder_that_is_not_used_stays_listed_with_its_remote()
    {
        string footage = Path.Combine(_root, "footage");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"));
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "MyVideo.bep");
        string scenePath = Path.Combine(projectFolder, "Scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string imagePath = Path.Combine(footage, "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        scene.Children.Add(CreateElement(elementPath, imagePath));
        CoreSerializer.StoreToUri(project, project.Uri!);
        SetSharedMediaFolders(
            projectPath,
            new JsonObject
            {
                ["archive"] = "https://example.com/archive.git",
                ["footage"] = null,
            });

        Project restored;
        using (SharedMediaFolders.Use(folders))
        {
            restored = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPath));
        }

        Assert.Multiple(() =>
        {
            Assert.That(restored.ListedSharedMediaFolders.Keys, Is.EquivalentTo(new[] { "archive", "footage" }));
            Assert.That(restored.ListedSharedMediaFolders["archive"],
                Is.EqualTo("https://example.com/archive.git"));
            Assert.That(restored.ListedSharedMediaFolders["footage"], Is.Null);
        });

        CoreSerializer.StoreToUri(restored, restored.Uri!);

        JsonObject rewritten = ReadJson(projectPath)["sharedMediaFolders"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(rewritten.Select(pair => pair.Key), Is.EqualTo(new[] { "archive", "footage" }));
            Assert.That(rewritten["archive"]!.GetValue<string>(),
                Is.EqualTo("https://example.com/archive.git"));
            Assert.That(rewritten["footage"], Is.Null);
        });
    }

    [Test]
    public void This_computers_remote_wins_and_the_listed_remote_is_kept_without_one()
    {
        var folders = new SharedMediaFolders([], Path.Combine(_root, "default"));
        string projectPath = Path.Combine(_root, "project", "MyVideo.bep");
        var project = new Project { Uri = FileUri(projectPath), SharedMediaFolders = folders };
        CoreSerializer.StoreToUri(project, project.Uri!);
        SetSharedMediaFolders(
            projectPath,
            new JsonObject
            {
                ["footage"] = "https://old.example/media.git",
            });

        Project restoredWithoutRemote;
        using (SharedMediaFolders.Use(folders))
        {
            restoredWithoutRemote = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPath));
        }

        CoreSerializer.StoreToUri(restoredWithoutRemote, restoredWithoutRemote.Uri!);
        JsonObject kept = ReadJson(projectPath)["sharedMediaFolders"]!.AsObject();
        Assert.That(kept["footage"]!.GetValue<string>(), Is.EqualTo("https://old.example/media.git"));

        var foldersWithRemote = new SharedMediaFolders([], Path.Combine(_root, "default"))
            .WithRemotes([new("footage", "https://new.example/media.git")]);
        Project restoredWithRemote;
        using (SharedMediaFolders.Use(foldersWithRemote))
        {
            restoredWithRemote = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPath));
        }

        CoreSerializer.StoreToUri(restoredWithRemote, restoredWithRemote.Uri!);
        JsonObject replaced = ReadJson(projectPath)["sharedMediaFolders"]!.AsObject();
        Assert.That(replaced["footage"]!.GetValue<string>(),
            Is.EqualTo("https://new.example/media.git"));
    }

    [Test]
    public void A_non_string_value_reads_as_null_and_an_invalid_name_is_dropped()
    {
        var folders = new SharedMediaFolders([], Path.Combine(_root, "default"));
        string projectPath = Path.Combine(_root, "project", "MyVideo.bep");
        var project = new Project { Uri = FileUri(projectPath), SharedMediaFolders = folders };
        CoreSerializer.StoreToUri(project, project.Uri!);
        SetSharedMediaFolders(
            projectPath,
            new JsonObject
            {
                ["archive"] = 42,
                ["footage"] = "https://example.com/media.git",
                ["bad/name"] = "https://example.com/bad.git",
            });

        Project restored;
        using (SharedMediaFolders.Use(folders))
        {
            restored = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPath));
        }

        Assert.Multiple(() =>
        {
            Assert.That(restored.ListedSharedMediaFolders.Keys, Is.EquivalentTo(new[] { "archive", "footage" }));
            Assert.That(restored.ListedSharedMediaFolders["archive"], Is.Null);
            Assert.That(restored.ListedSharedMediaFolders["footage"],
                Is.EqualTo("https://example.com/media.git"));
        });
    }

    [Test]
    public void Opening_a_project_records_the_names_of_every_reference_read_in_parallel()
    {
        string defaultRootA = Path.Combine(_root, "A", "default");
        string defaultRootB = Path.Combine(_root, "B", "default");
        string[] names = ["footage", .. Enumerable.Range(0, 19).Select(i => $"folder{i}")];
        KeyValuePair<string, string>[] locationsA =
            [.. names.Select(name => new KeyValuePair<string, string>(name, Path.Combine(_root, "A", name)))];
        KeyValuePair<string, string>[] locationsB =
            [.. names.Select(name => new KeyValuePair<string, string>(name, Path.Combine(_root, "B", name)))];
        var foldersA = new SharedMediaFolders(locationsA, defaultRootA);
        var foldersB = new SharedMediaFolders(locationsB, defaultRootB);
        string projectPath = Path.Combine(_root, "project", "project.bep");
        string scenePath = Path.Combine(_root, "project", "scene.scene");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, foldersA);
        for (int i = 0; i < names.Length; i++)
        {
            string elementPath = Path.Combine(_root, "project", $"element{i}.belm");
            string imageA = Path.Combine(_root, "A", names[i], $"image{i}.png");
            string imageB = Path.Combine(_root, "B", names[i], $"image{i}.png");
            scene.Children.Add(CreateElement(elementPath, imageA));
            Directory.CreateDirectory(Path.GetDirectoryName(imageB)!);
            File.Copy(imageA, imageB);
        }

        CoreSerializer.StoreToUri(project, project.Uri!);

        Project restored;
        using (SharedMediaFolders.Use(foldersB))
        {
            restored = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPath));
        }

        Assert.Multiple(() =>
        {
            Assert.That(restored.SharedMediaFolderUsage.Names, Is.EquivalentTo(names));
            Assert.That(restored.SharedMediaFolderUsage.Names, Does.Contain("footage"));
        });
    }

    private static (Project Project, Scene Scene) CreateProject(
        string projectPath,
        string scenePath,
        SharedMediaFolders folders)
    {
        var project = new Project { Uri = FileUri(projectPath), SharedMediaFolders = folders };
        var scene = new Scene(64, 64, "Scene") { Uri = FileUri(scenePath) };
        project.Items.Add(scene);
        return (project, scene);
    }

    private static Element CreateElement(string elementPath, string imagePath)
    {
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = FileUri(elementPath),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
        File.WriteAllBytes(imagePath, [0x89, 0x50, 0x4E, 0x47]);
        var source = new ImageSource();
        source.ReadFrom(FileUri(imagePath));
        element.Objects.Add(new SourceImage { Source = { Value = source } });
        return element;
    }

    private static void SetSharedMediaFolders(string projectPath, JsonObject sharedMediaFolders)
    {
        JsonObject json = ReadJson(projectPath);
        json["sharedMediaFolders"] = sharedMediaFolders;
        File.WriteAllText(projectPath, json.ToJsonString(JsonHelper.SerializerOptions));
    }

    private static JsonObject ReadJson(string path)
        => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    private static Uri FileUri(string path) => UriHelper.CreateFromPath(path);
}
