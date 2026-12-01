using System.Text;
using Beutl.Editor.VersionControl;
using Beutl.Editor.VersionControl.Changes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// Element files are grouped by scene; other files are listed as files.
[TestFixture]
public class ProjectChangeDetectorFileTests
{
    [Test]
    public void Other_files_are_listed_by_path_with_their_status()
    {
        var before = new Dictionary<string, byte[]?>
        {
            ["project.bep"] = Encoding.UTF8.GetBytes("{\"Items\":[]}"),
            ["audio/voice.wav"] = [1, 2, 3],
            ["image.png"] = null,
            ["unchanged.png"] = [7],
        };
        var after = new Dictionary<string, byte[]?>
        {
            ["project.bep"] = Encoding.UTF8.GetBytes("{\"Items\":[\"scene/main.scene\"]}"),
            ["image.png"] = [4, 5, 6],
            ["unchanged.png"] = [7],
        };

        ProjectChangeSet changes = Detect(before, after);

        Assert.Multiple(() =>
        {
            Assert.That(changes.Scenes, Is.Empty);
            Assert.That(changes.OtherFiles, Is.EqualTo(new[]
            {
                new OtherFileChange("audio/voice.wav", FileChangeStatus.Deleted, IsText: false),
                new OtherFileChange("image.png", FileChangeStatus.Added, IsText: false),
                new OtherFileChange("project.bep", FileChangeStatus.Modified, IsText: true),
            }));
        });
    }

    [TestCase("Project.BEP", true)]
    [TestCase("main.palettes.json", true)]
    [TestCase("scene/media-fingerprints.json", true)]
    [TestCase(".gitignore", true)]
    [TestCase("scene/.gitattributes", true)]
    [TestCase("notes.json", false)]
    [TestCase("video.mp4", false)]
    public void Text_files_are_the_ones_the_repository_marks_as_text(string path, bool isText)
    {
        ProjectChangeSet changes = Detect(
            new Dictionary<string, byte[]?>(),
            new Dictionary<string, byte[]?> { [path] = [1] });

        Assert.That(changes.OtherFiles.Single().IsText, Is.EqualTo(isText));
    }

    [Test]
    public void Utf8_text_files_outside_beutl_documents_are_marked_as_text_while_png_stays_binary()
    {
        var after = new Dictionary<string, byte[]?>
        {
            ["README.md"] = Encoding.UTF8.GetBytes("# Project\nNotes\n"),
            ["subtitles/en.srt"] = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nHello\n"),
            ["config.json"] = Encoding.UTF8.GetBytes("{\"fps\":30}\n"),
            ["thumb.png"] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        };

        ProjectChangeSet changes = Detect(new Dictionary<string, byte[]?>(), after);

        Assert.That(
            changes.OtherFiles.Select(file => (file.Path, file.IsText)),
            Is.EqualTo(new[]
            {
                ("config.json", true),
                ("README.md", true),
                ("subtitles/en.srt", true),
                ("thumb.png", false),
            }));
    }

    [Test]
    public void An_element_file_that_does_not_read_is_listed_as_a_text_file()
    {
        (Element element, _) = CreateElement();

        ProjectChangeSet conflicted = Detect(
            new Dictionary<string, byte[]?> { [ElementPath] = ToBytes(element) },
            new Dictionary<string, byte[]?> { [ElementPath] = Encoding.UTF8.GetBytes("<<<<<<< HEAD\n{}") },
            MainScene);
        ProjectChangeSet withoutId = Detect(
            new Dictionary<string, byte[]?>(),
            new Dictionary<string, byte[]?> { [ElementPath] = Encoding.UTF8.GetBytes("{\"Name\":\"x\"}") },
            MainScene);

        Assert.Multiple(() =>
        {
            Assert.That(conflicted.Scenes, Is.Empty);
            Assert.That(conflicted.OtherFiles, Is.EqualTo(new[]
            {
                new OtherFileChange(ElementPath, FileChangeStatus.Modified, IsText: true),
            }));
            Assert.That(withoutId.OtherFiles, Is.EqualTo(new[]
            {
                new OtherFileChange(ElementPath, FileChangeStatus.Added, IsText: true),
            }));
        });
    }

    [Test]
    public void A_scene_file_alone_groups_its_items_under_its_scene()
    {
        var scene = new Scene(1920, 1080, "Main") { Uri = new Uri("file:///project/scene/main.scene") };
        byte[] before = ToBytes(CoreSerializer.SerializeToJsonObject(scene));
        scene.Name.Value = "Edit";

        ProjectChangeSet changes = Detect(
            new Dictionary<string, byte[]?> { [MainScene.ScenePath] = before },
            new Dictionary<string, byte[]?> { [MainScene.ScenePath] = ToBytes(CoreSerializer.SerializeToJsonObject(scene)) },
            MainScene);

        SceneChanges group = changes.Scenes.Single();
        Assert.Multiple(() =>
        {
            Assert.That(group.ScenePath, Is.EqualTo(MainScene.ScenePath));
            Assert.That(group.SceneName, Is.EqualTo(MainScene.Name));
            Assert.That(group.Elements, Is.Empty);
            Assert.That(group.SceneItems.Select(item => (item.Kind, item.PropertyName)), Is.EqualTo(new[] { (ProjectChangeKind.SceneSettingChanged, "Name") }));
        });
    }

    // A scene that the project does not list, such as one a later version removed, groups its own elements.
    [Test]
    public void A_scene_file_the_context_does_not_list_groups_under_its_own_name()
    {
        var scene = new Scene(1920, 1080, "Removed") { Uri = new Uri("file:///project/old/old.scene") };
        (Element element, _) = CreateElement();

        ProjectChangeSet changes = Detect(
            new Dictionary<string, byte[]?>
            {
                ["old/old.scene"] = ToBytes(CoreSerializer.SerializeToJsonObject(scene)),
                ["old/clip.belm"] = ToBytes(element),
            },
            new Dictionary<string, byte[]?>(),
            MainScene);

        SceneChanges group = changes.Scenes.Single();
        Assert.Multiple(() =>
        {
            Assert.That(group.ScenePath, Is.EqualTo("old/old.scene"));
            Assert.That(group.SceneName, Is.EqualTo("Removed"));
            Assert.That(group.SceneItems, Is.Empty);
            Assert.That(group.Elements.Single().Status, Is.EqualTo(ElementChangeStatus.Removed));
        });
    }

    [Test]
    public void Elements_belong_to_the_scene_of_the_deepest_folder_and_are_sorted_by_start_and_layer()
    {
        var first = new SceneDescriptor("a/a.scene", "A");
        var nested = new SceneDescriptor("a/sub/nested.scene", "Nested");
        var other = new SceneDescriptor("b/b.scene", "B");
        var after = new Dictionary<string, byte[]?>
        {
            ["a/late.belm"] = CreateElementFile("late", start: 5, layer: 0),
            ["a/early-upper.belm"] = CreateElementFile("early upper", start: 1, layer: 2),
            ["a/early.belm"] = CreateElementFile("early", start: 1, layer: 0),
            // "a/sub2" is not inside "a/sub".
            ["a/sub2/sibling.belm"] = CreateElementFile("sibling", start: 3, layer: 0),
            ["a/sub/deep/deep.belm"] = CreateElementFile("deep", start: 0, layer: 0),
            ["b/other.belm"] = CreateElementFile("other", start: 0, layer: 0),
            ["c/d/orphan.belm"] = CreateElementFile("orphan", start: 0, layer: 0),
        };

        ProjectChangeSet changes = Detect(new Dictionary<string, byte[]?>(), after, other, first, nested);

        Assert.That(
            changes.Scenes.Select(scene => (scene.ScenePath, scene.SceneName)),
            Is.EqualTo(new[]
            {
                ("b/b.scene", "B"),
                ("a/a.scene", "A"),
                ("a/sub/nested.scene", "Nested"),
                ("c/d", "d"),
            }));
        Assert.Multiple(() =>
        {
            Assert.That(
                changes.Scenes[1].Elements.Select(element => element.Name),
                Is.EqualTo(new[] { "early", "early upper", "sibling", "late" }));
            Assert.That(changes.Scenes[2].Elements.Single().Name, Is.EqualTo("deep"));
            Assert.That(changes.Scenes[3].Elements.Single().ElementPath, Is.EqualTo("c/d/orphan.belm"));
            Assert.That(changes.Scenes.SelectMany(scene => scene.SceneItems), Is.Empty);
        });
    }

    [Test]
    public void A_canceled_detection_throws()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var files = new ProjectFileSnapshot(new Dictionary<string, byte[]?> { ["image.png"] = [1] });

        Assert.Throws<OperationCanceledException>(() => new ProjectChangeDetector().Detect(
            new ProjectFileSnapshot(new Dictionary<string, byte[]?>()),
            files,
            new ProjectChangeContext([]),
            cancellation.Token));
    }

    private static byte[] CreateElementFile(string name, double start, int layer)
    {
        (Element element, _) = CreateElement();
        element.Name.Value = name;
        element.Start.Value = MediaTime.FromSeconds(start);
        element.ZIndex.Value = layer;
        return ToBytes(element);
    }
}
