using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.Serialization;

// Media in a shared folder saves as beutl-media:<name>/<path> and resolves through the folder this computer keeps
// for the name, so a project and its fingerprint keys read the same on every computer (#5767).
[TestFixture]
public class SharedMediaFolderReferenceTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"beutl_shared_media_reference_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Test]
    public void A_project_saves_media_in_a_named_folder_as_a_shared_reference()
    {
        string footage = Path.Combine(_root, "footage");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"));
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "MyVideo.bep");
        string scenePath = Path.Combine(projectFolder, "Scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string imagePath = Path.Combine(footage, "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, imagePath);
        scene.Children.Add(element);

        CoreSerializer.StoreToUri(project, project.Uri!);

        Assert.That(ImageReferences(elementPath), Is.EqualTo(new[] { "beutl-media:footage/Shared/logo.png" }));
    }

    [Test]
    public void A_project_copy_on_another_computer_resolves_to_that_computers_folder_and_saves_unchanged()
    {
        string footageA = Path.Combine(_root, "A", "footage");
        var foldersA = new SharedMediaFolders([new("footage", footageA)], Path.Combine(_root, "A", "default"));
        string projectA = Path.Combine(_root, "A", "project");
        string projectPathA = Path.Combine(projectA, "project.bep");
        string scenePathA = Path.Combine(projectA, "scene.scene");
        string elementPathA = Path.Combine(projectA, "clip.belm");
        string imagePathA = Path.Combine(footageA, "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPathA, scenePathA, foldersA);
        Element element = CreateElement(elementPathA, imagePathA);
        scene.Children.Add(element);
        scene.SetMediaFingerprints(
            new Dictionary<string, MediaFileFingerprint> { [FileUri(imagePathA).AbsoluteUri] = new(4, "AA") }
        );
        CoreSerializer.StoreToUri(project, project.Uri!);

        string footageB = Path.Combine(_root, "B", "footage");
        string imagePathB = Path.Combine(footageB, "Shared", "logo.png");
        CopyDirectory(projectA, Path.Combine(_root, "B", "project"));
        Directory.CreateDirectory(Path.GetDirectoryName(imagePathB)!);
        File.Copy(imagePathA, imagePathB);
        var foldersB = new SharedMediaFolders([new("footage", footageB)], Path.Combine(_root, "B", "default"));
        string projectPathB = Path.Combine(_root, "B", "project", "project.bep");
        string scenePathB = Path.Combine(_root, "B", "project", "scene.scene");
        string elementPathB = Path.Combine(_root, "B", "project", "clip.belm");
        string fingerprintPathB = MediaFingerprintFile.GetPath(scenePathB);
        byte[] sceneBefore = File.ReadAllBytes(scenePathB);
        byte[] elementBefore = File.ReadAllBytes(elementPathB);
        byte[] fingerprintsBefore = File.ReadAllBytes(fingerprintPathB);

        Project restored;
        string imageInCopy;
        using (SharedMediaFolders.Use(foldersB))
        {
            restored = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPathB));
            Element restoredElement = ((Scene)restored.Items.Single()).Children.Single();
            imageInCopy = ImagePath(restoredElement);
        }

        CoreSerializer.StoreToUri(restored, restored.Uri!);

        Assert.Multiple(() =>
        {
            Assert.That(imageInCopy, Is.EqualTo(imagePathB));
            Assert.That(File.ReadAllBytes(scenePathB), Is.EqualTo(sceneBefore));
            Assert.That(File.ReadAllBytes(elementPathB), Is.EqualTo(elementBefore));
            Assert.That(File.ReadAllBytes(fingerprintPathB), Is.EqualTo(fingerprintsBefore));
        });
    }

    [Test]
    public void Fingerprint_keys_use_the_shared_form_and_are_read_under_the_resolved_uri()
    {
        string footageA = Path.Combine(_root, "A", "footage");
        var foldersA = new SharedMediaFolders([new("footage", footageA)], Path.Combine(_root, "A", "default"));
        string projectPath = Path.Combine(_root, "A", "project", "project.bep");
        string scenePath = Path.Combine(_root, "A", "project", "scene.scene");
        string elementPath = Path.Combine(_root, "A", "project", "clip.belm");
        string imagePathA = Path.Combine(footageA, "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, foldersA);
        Element element = CreateElement(elementPath, imagePathA);
        scene.Children.Add(element);
        scene.SetMediaFingerprints(
            new Dictionary<string, MediaFileFingerprint> { [FileUri(imagePathA).AbsoluteUri] = new(4, "AA") }
        );
        CoreSerializer.StoreToUri(project, project.Uri!);
        JsonObject fingerprints = ReadJson(MediaFingerprintFile.GetPath(scenePath))["Fingerprints"]!.AsObject();

        string footageB = Path.Combine(_root, "B", "footage");
        string imagePathB = Path.Combine(footageB, "Shared", "logo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(imagePathB)!);
        File.Copy(imagePathA, imagePathB);
        var foldersB = new SharedMediaFolders([new("footage", footageB)], Path.Combine(_root, "B", "default"));
        Project restored;
        using (SharedMediaFolders.Use(foldersB))
        {
            restored = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPath));
        }
        Scene restoredScene = (Scene)restored.Items.Single();
        string resolved = FileUri(imagePathB).AbsoluteUri;

        Assert.Multiple(() =>
        {
            Assert.That(
                fingerprints.Select(pair => pair.Key),
                Is.EqualTo(new[] { "beutl-media:footage/Shared/logo.png" })
            );
            Assert.That(restoredScene.MediaFingerprints.Keys, Is.EqualTo(new[] { resolved }));
            Assert.That(restoredScene.MediaFingerprints[resolved], Is.EqualTo(new MediaFileFingerprint(4, "AA")));
        });
    }

    [Test]
    public void Media_inside_a_project_kept_in_a_named_folder_stays_relative_and_the_rest_is_shared()
    {
        string footage = Path.Combine(_root, "footage");
        string projectFolder = Path.Combine(footage, "MyProject");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"));
        string projectPath = Path.Combine(projectFolder, "MyProject.bep");
        string scenePath = Path.Combine(projectFolder, "scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string insideImage = Path.Combine(projectFolder, "resources", "inside.png");
        string outsideImage = Path.Combine(footage, "Shared", "elsewhere.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, insideImage, outsideImage);
        scene.Children.Add(element);

        CoreSerializer.StoreToUri(project, project.Uri!);

        Assert.Multiple(() =>
        {
            Assert.That(
                ImageReferences(elementPath),
                Is.EqualTo(new[] { "resources/inside.png", "beutl-media:footage/Shared/elsewhere.png" })
            );
        });
    }

    [Test]
    public void Media_in_a_named_folder_inside_the_project_stays_relative()
    {
        string projectFolder = Path.Combine(_root, "project");
        string footage = Path.Combine(projectFolder, "footage");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"));
        string projectPath = Path.Combine(projectFolder, "project.bep");
        string scenePath = Path.Combine(projectFolder, "scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string imagePath = Path.Combine(footage, "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, imagePath);
        scene.Children.Add(element);

        CoreSerializer.StoreToUri(project, project.Uri!);

        Assert.That(ImageReferences(elementPath), Is.EqualTo(new[] { "footage/logo.png" }));
    }

    // Laid out as Beutl lays a project out, with the scene and its elements in a folder of their own. The project's
    // folder is itself a folder of the default root, which must not turn the project's own files into shared ones.
    [Test]
    public void A_project_in_a_folder_of_the_default_root_keeps_its_own_references_relative_and_shares_the_rest()
    {
        string defaultRoot = Path.Combine(_root, "default");
        var folders = new SharedMediaFolders([], defaultRoot);
        string projectFolder = Path.Combine(defaultRoot, "MyProject");
        string projectPath = Path.Combine(projectFolder, "MyProject.bep");
        string scenePath = Path.Combine(projectFolder, "Scene", "Scene.scene");
        string elementPath = Path.Combine(projectFolder, "Scene", "clip.belm");
        string insideImage = Path.Combine(projectFolder, "resources", "inside.png");
        string sharedImage = Path.Combine(defaultRoot, "footage", "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, insideImage, sharedImage);
        scene.Children.Add(element);

        CoreSerializer.StoreToUri(project, project.Uri!);
        JsonObject projectJson = ReadJson(projectPath);
        JsonObject sceneJson = ReadJson(scenePath);

        Assert.Multiple(() =>
        {
            Assert.That(projectJson["items"]!.AsArray().Single()!.GetValue<string>(), Is.EqualTo("Scene/Scene.scene"));
            Assert.That(sceneJson.ToJsonString(), Does.Not.Contain("beutl-media:"));
            Assert.That(
                ImageReferences(elementPath),
                Is.EqualTo(new[] { "../resources/inside.png", "beutl-media:footage/Shared/logo.png" })
            );
        });
    }

    // A project file kept directly in the default root holds the default root's folders: they travel with it.
    [Test]
    public void A_project_directly_in_the_default_root_keeps_the_media_below_it_relative()
    {
        string defaultRoot = Path.Combine(_root, "default");
        var folders = new SharedMediaFolders([], defaultRoot);
        string projectPath = Path.Combine(defaultRoot, "MyProject.bep");
        string scenePath = Path.Combine(defaultRoot, "Scene", "Scene.scene");
        string elementPath = Path.Combine(defaultRoot, "Scene", "clip.belm");
        string imagePath = Path.Combine(defaultRoot, "footage", "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, imagePath);
        scene.Children.Add(element);

        CoreSerializer.StoreToUri(project, project.Uri!);
        JsonObject projectJson = ReadJson(projectPath);

        Assert.Multiple(() =>
        {
            Assert.That(projectJson["items"]!.AsArray().Single()!.GetValue<string>(), Is.EqualTo("Scene/Scene.scene"));
            Assert.That(ImageReferences(elementPath), Is.EqualTo(new[] { "../footage/Shared/logo.png" }));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Nested_named_folders_use_the_innermost_one(bool inInner)
    {
        string outer = Path.Combine(_root, "outer");
        string inner = Path.Combine(outer, "inner");
        var folders = new SharedMediaFolders(
            [new("outer", outer), new("inner", inner)],
            Path.Combine(_root, "default")
        );
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "project.bep");
        string scenePath = Path.Combine(projectFolder, "scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string imagePath = inInner ? Path.Combine(inner, "Shared", "logo.png") : Path.Combine(outer, "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, imagePath);
        scene.Children.Add(element);

        CoreSerializer.StoreToUri(project, project.Uri!);

        string expected = inInner ? "beutl-media:inner/Shared/logo.png" : "beutl-media:outer/logo.png";
        Assert.That(ImageReferences(elementPath), Is.EqualTo(new[] { expected }));
    }

    [Test]
    public void A_folder_that_only_shares_a_prefix_the_default_root_itself_and_a_top_level_file()
    {
        string parent = Path.Combine(_root, "parent");
        string footage = Path.Combine(parent, "footage");
        string footage2 = Path.Combine(parent, "footage2");
        string defaultRoot = Path.Combine(_root, "default");
        var folders = new SharedMediaFolders([new("footage", footage)], defaultRoot);
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "project.bep");
        string scenePath = Path.Combine(projectFolder, "scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string footage2Image = Path.Combine(footage2, "logo.png");
        string defaultRootImage = Path.Combine(defaultRoot, "direct.png");
        string footageImage = Path.Combine(footage, "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, footage2Image, defaultRootImage, footageImage);
        scene.Children.Add(element);

        CoreSerializer.StoreToUri(project, project.Uri!);

        Assert.That(
            ImageReferences(elementPath),
            Is.EqualTo(
                new[]
                {
                    RelativeReference(elementPath, footage2Image),
                    RelativeReference(elementPath, defaultRootImage),
                    "beutl-media:footage/logo.png",
                }
            )
        );
    }

    [Test]
    public void A_file_in_no_folder_saves_as_a_relative_path_as_before()
    {
        string defaultRoot = Path.Combine(_root, "default");
        var folders = new SharedMediaFolders([], defaultRoot);
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "project.bep");
        string scenePath = Path.Combine(projectFolder, "scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string imagePath = Path.Combine(_root, "media", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, imagePath);
        scene.Children.Add(element);

        CoreSerializer.StoreToUri(project, project.Uri!);

        Assert.That(ImageReferences(elementPath), Is.EqualTo(new[] { "../media/logo.png" }));
    }

    [TestCaseSource(nameof(SpecialNames))]
    public void Special_folder_and_file_names_survive_a_save_and_a_read(string folderName, string fileName)
    {
        if (fileName.Contains('?') && OperatingSystem.IsWindows())
            Assert.Ignore("A Windows file name cannot hold '?'.");

        string defaultRoot = Path.Combine(_root, "default");
        string location = Path.Combine(_root, "locations", folderName);
        string imagePath = Path.Combine(location, "Shared", fileName);
        var folders = new SharedMediaFolders([new(folderName, location)], defaultRoot);
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "project.bep");
        string scenePath = Path.Combine(projectFolder, "scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, imagePath);
        scene.Children.Add(element);
        CoreSerializer.StoreToUri(project, project.Uri!);
        string savedReference = ImageReferences(elementPath).Single();

        Project restored;
        using (SharedMediaFolders.Use(folders))
        {
            restored = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPath));
        }
        string readImage = ImagePath(((Scene)restored.Items.Single()).Children.Single());
        CoreSerializer.StoreToUri(restored, restored.Uri!);
        string savedAgain = ImageReferences(elementPath).Single();

        Assert.Multiple(() =>
        {
            Assert.That(savedReference, Does.StartWith("beutl-media:"));
            Assert.That(readImage, Is.EqualTo(imagePath));
            Assert.That(savedAgain, Is.EqualTo(savedReference));
        });
    }

    [Test]
    public void A_name_without_a_location_resolves_under_the_default_root_and_saves_the_same_reference()
    {
        string footageA = Path.Combine(_root, "A", "footage");
        var foldersA = new SharedMediaFolders([new("footage", footageA)], Path.Combine(_root, "A", "default"));
        string projectPath = Path.Combine(_root, "A", "project", "project.bep");
        string scenePath = Path.Combine(_root, "A", "project", "scene.scene");
        string elementPath = Path.Combine(_root, "A", "project", "clip.belm");
        string imagePathA = Path.Combine(footageA, "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, foldersA);
        Element element = CreateElement(elementPath, imagePathA);
        scene.Children.Add(element);
        CoreSerializer.StoreToUri(project, project.Uri!);
        string savedReference = ImageReferences(elementPath).Single();

        string defaultRootB = Path.Combine(_root, "B", "default");
        string expectedImageB = Path.Combine(defaultRootB, "footage", "Shared", "logo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(expectedImageB)!);
        File.Copy(imagePathA, expectedImageB);
        var foldersB = new SharedMediaFolders([], defaultRootB);
        Project restored;
        string readImage;
        using (SharedMediaFolders.Use(foldersB))
        {
            restored = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPath));
            readImage = ImagePath(((Scene)restored.Items.Single()).Children.Single());
        }
        CoreSerializer.StoreToUri(restored, restored.Uri!);

        Assert.Multiple(() =>
        {
            Assert.That(readImage, Is.EqualTo(expectedImageB));
            Assert.That(ImageReferences(elementPath).Single(), Is.EqualTo(savedReference));
            Assert.That(savedReference, Is.EqualTo("beutl-media:footage/Shared/logo.png"));
        });
    }

    [TestCase("beutl-media:")]
    [TestCase("beutl-media:footage")]
    [TestCase("beutl-media:footage/")]
    [TestCase("beutl-media:footage/../x.png")]
    [TestCase("beutl-media://footage/x.png")]
    [TestCase("beutl-media:a*b/x.png")]
    public void ResolvePersistedReference_rejects_an_invalid_shared_reference(string value)
    {
        Uri baseUri = FileUri(Path.Combine(_root, "scene.scene"));

        Assert.Throws<JsonException>(() => UriHelper.ResolvePersistedReference(value, baseUri));
    }

    [Test]
    public void A_scene_with_20_elements_reads_every_image_from_the_folder_in_parallel()
    {
        string footageA = Path.Combine(_root, "A", "footage");
        string footageB = Path.Combine(_root, "B", "footage");
        var foldersA = new SharedMediaFolders([new("footage", footageA)], Path.Combine(_root, "A", "default"));
        var foldersB = new SharedMediaFolders([new("footage", footageB)], Path.Combine(_root, "B", "default"));
        string projectPath = Path.Combine(_root, "project", "project.bep");
        string scenePath = Path.Combine(_root, "project", "scene.scene");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, foldersA);
        string[] expected = new string[20];
        for (int i = 0; i < expected.Length; i++)
        {
            string elementPath = Path.Combine(_root, "project", $"element{i}.belm");
            string imageA = Path.Combine(footageA, $"image{i}.png");
            string imageB = Path.Combine(footageB, $"image{i}.png");
            scene.Children.Add(CreateElement(elementPath, imageA));
            Directory.CreateDirectory(Path.GetDirectoryName(imageB)!);
            File.Copy(imageA, imageB);
            expected[i] = imageB;
        }
        CoreSerializer.StoreToUri(project, project.Uri!);

        Project restored;
        using (SharedMediaFolders.Use(foldersB))
        {
            restored = CoreSerializer.RestoreFromUri<Project>(FileUri(projectPath));
        }
        Scene restoredScene = (Scene)restored.Items.Single();
        string[] images = [.. restoredScene.Children.Select(ImagePath)];

        Assert.Multiple(() =>
        {
            Assert.That(restoredScene.Children, Has.Count.EqualTo(20));
            Assert.That(images, Is.EquivalentTo(expected));
        });
    }

    [Test]
    public void An_in_memory_copy_of_an_element_keeps_its_media_path()
    {
        string footage = Path.Combine(_root, "footage");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"));
        string imagePath = Path.Combine(footage, "Shared", "logo.png");
        Element element = CreateElement(Path.Combine(_root, "clip.belm"), imagePath);

        using (SharedMediaFolders.Use(folders))
        {
            ObjectRegenerator.Regenerate(element, out string json);
            ObjectRegenerator.Regenerate(element, out Element copy);

            Assert.Multiple(() =>
            {
                Assert.That(json, Does.Contain("beutl-media:footage/Shared/logo.png"));
                Assert.That(ImagePath(copy), Is.EqualTo(imagePath));
            });
        }
    }

    [Test]
    public void MediaFingerprintFile_Update_with_the_project_writes_the_scene_save_keys_and_skips_an_unchanged_file()
    {
        string footage = Path.Combine(_root, "footage");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"));
        string projectFolder = Path.Combine(_root, "project");
        string projectPath = Path.Combine(projectFolder, "project.bep");
        string scenePath = Path.Combine(projectFolder, "scene.scene");
        string elementPath = Path.Combine(projectFolder, "clip.belm");
        string imagePath = Path.Combine(footage, "Shared", "logo.png");
        (Project project, Scene scene) = CreateProject(projectPath, scenePath, folders);
        Element element = CreateElement(elementPath, imagePath);
        scene.Children.Add(element);
        string mediaUri = FileUri(imagePath).AbsoluteUri;
        var fingerprints = new Dictionary<string, MediaFileFingerprint> { [mediaUri] = new(4, "AA") };
        scene.SetMediaFingerprints(fingerprints);
        CoreSerializer.StoreToUri(project, project.Uri!);
        string fingerprintPath = MediaFingerprintFile.GetPath(scenePath);
        byte[] saved = File.ReadAllBytes(fingerprintPath);

        bool unchanged = MediaFingerprintFile.Update(scene.Uri!, scene.Id.Value, scene.MediaFingerprints, project);
        string savedKey = ReadJson(fingerprintPath)["Fingerprints"]!.AsObject().Single().Key;
        byte[] stillSaved = File.ReadAllBytes(fingerprintPath);
        var changedFingerprints = new Dictionary<string, MediaFileFingerprint> { [mediaUri] = new(5, "BB") };
        bool changed = MediaFingerprintFile.Update(scene.Uri!, scene.Id.Value, changedFingerprints, project);
        JsonObject afterUpdate = ReadJson(fingerprintPath);

        Assert.Multiple(() =>
        {
            Assert.That(savedKey, Is.EqualTo("beutl-media:footage/Shared/logo.png"));
            Assert.That(unchanged, Is.False);
            Assert.That(stillSaved, Is.EqualTo(saved));
            Assert.That(changed, Is.True);
            Assert.That(
                afterUpdate["Fingerprints"]!.AsObject().Single().Key,
                Is.EqualTo("beutl-media:footage/Shared/logo.png")
            );
            Assert.That(afterUpdate["Fingerprints"]![savedKey]!["Sha256"]!.GetValue<string>(), Is.EqualTo("BB"));
        });
    }

    private static readonly string[] s_folderNames = ["a#b", "a%41", "50%20off", "two words", "シーン", "シーン #1"];

    private static readonly string[] s_fileNames =
    [
        "a#b.png",
        "a?b.png",
        "50%20off.png",
        "a%41.png",
        "two words.png",
        "シーン.png",
        "シーン #1.png",
    ];

    private static IEnumerable<TestCaseData> SpecialNames()
    {
        foreach (string folder in s_folderNames)
        {
            foreach (string file in s_fileNames)
            {
                yield return new TestCaseData(folder, file);
            }
        }
    }

    private static (Project Project, Scene Scene) CreateProject(
        string projectPath,
        string scenePath,
        SharedMediaFolders folders
    )
    {
        var project = new Project { Uri = FileUri(projectPath), SharedMediaFolders = folders };
        var scene = new Scene(64, 64, "Scene") { Uri = FileUri(scenePath) };
        project.Items.Add(scene);
        return (project, scene);
    }

    private static Element CreateElement(string elementPath, params string[] imagePaths)
    {
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, Uri = FileUri(elementPath) };
        foreach (string imagePath in imagePaths)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
            File.WriteAllBytes(imagePath, [0x89, 0x50, 0x4E, 0x47]);
            var source = new ImageSource();
            source.ReadFrom(FileUri(imagePath));
            element.Objects.Add(new SourceImage { Source = { Value = source } });
        }

        return element;
    }

    private static string ImagePath(Element element) =>
        element.Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath;

    private static string[] ImageReferences(string elementPath)
    {
        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        return [.. json["Objects"]!.AsArray().OfType<JsonObject>().Select(item => item["Source"]!.GetValue<string>())];
    }

    private static string RelativeReference(string elementPath, string imagePath) =>
        Path.GetRelativePath(Path.GetDirectoryName(elementPath)!, imagePath).Replace('\\', '/');

    private static JsonObject ReadJson(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    private static Uri FileUri(string path) => UriHelper.CreateFromPath(path);

    private static void CopyDirectory(string source, string destination)
    {
        foreach (string directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
    }
}
