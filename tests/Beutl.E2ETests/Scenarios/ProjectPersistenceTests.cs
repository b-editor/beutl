using System.Text.Json.Nodes;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.E2ETests.Scenarios;

[TestFixture]
public class ProjectPersistenceTests
{
    private string _baseDir = null!;

    [SetUp]
    public void SetUp()
    {
        _baseDir = Path.Combine(Path.GetTempPath(), $"beutl-e2e-project_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_baseDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_baseDir)) Directory.Delete(_baseDir, recursive: true);
    }

    [Test]
    public void Project_with_scene_and_rates_round_trips_through_disk()
    {
        var projectUri = new Uri(Path.Combine(_baseDir, "demo.bproj"));
        var sceneUri = new Uri(Path.Combine(_baseDir, "scene0", "scene0.scene"));
        var elementUri = new Uri(Path.Combine(_baseDir, "scene0", "clip.belm"));

        var project = new Project { Uri = projectUri };

        var scene = new Scene(1920, 1080, "scene0")
        {
            Uri = sceneUri,
            FrameRate = { Value = new Rational(30000, 1001) },
            SampleRate = { Value = 48000 },
            ChannelLayout = { Value = SpeakerLayout.Surround51 },
        };
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 1 },
            Uri = elementUri,
        };
        scene.Children.Add(element);
        element.Objects.Add(new RectShape());
        project.Items.Add(scene);

        CoreSerializer.StoreToUri(project, projectUri);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(projectUri.LocalPath), Is.True);
            Assert.That(File.Exists(sceneUri.LocalPath), Is.True);
            Assert.That(File.Exists(elementUri.LocalPath), Is.True);
        });

        var restored = CoreSerializer.RestoreFromUri<Project>(projectUri);

        Assert.That(restored.Items, Has.Count.EqualTo(1));

        var restoredScene = (Scene)restored.Items[0];
        Assert.Multiple(() =>
        {
            Assert.That(restoredScene.FrameSize.Value, Is.EqualTo(new PixelSize(1920, 1080)));
            Assert.That(restoredScene.FrameRate.Value, Is.EqualTo(new Rational(30000, 1001)));
            Assert.That(restoredScene.SampleRate.Value, Is.EqualTo(48000));
            Assert.That(restoredScene.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Surround51));
            Assert.That(restoredScene.Name.Value, Is.EqualTo("scene0"));
            Assert.That(restoredScene.Children, Has.Count.EqualTo(1));
        });

        Element restoredElement = restoredScene.Children[0];
        Assert.Multiple(() =>
        {
            Assert.That(restoredElement.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(restoredElement.Length.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(restoredElement.ZIndex.Value, Is.EqualTo(1));
            Assert.That(restoredElement.Objects.OfType<RectShape>().Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public void Project_with_multiple_scenes_preserves_item_order_and_ids()
    {
        var projectUri = new Uri(Path.Combine(_baseDir, "multi.bproj"));
        var project = new Project { Uri = projectUri };

        var first = new Scene(800, 600, "first")
        {
            Uri = new Uri(Path.Combine(_baseDir, "a", "a.scene")),
        };
        var second = new Scene(400, 300, "second")
        {
            Uri = new Uri(Path.Combine(_baseDir, "b", "b.scene")),
        };
        project.Items.Add(first);
        project.Items.Add(second);

        CoreSerializer.StoreToUri(project, projectUri);
        var restored = CoreSerializer.RestoreFromUri<Project>(projectUri);

        Assert.That(restored.Items, Has.Count.EqualTo(2));
        var restoredFirst = (Scene)restored.Items[0];
        var restoredSecond = (Scene)restored.Items[1];

        Assert.Multiple(() =>
        {
            Assert.That(restoredFirst.Id.Value, Is.EqualTo(first.Id.Value));
            Assert.That(restoredFirst.FrameSize.Value, Is.EqualTo(new PixelSize(800, 600)));
            Assert.That(restoredSecond.Id.Value, Is.EqualTo(second.Id.Value));
            Assert.That(restoredSecond.FrameSize.Value, Is.EqualTo(new PixelSize(400, 300)));
        });
    }

    [Test]
    public void Restored_project_persists_again_with_identical_scene_state()
    {
        var projectUri = new Uri(Path.Combine(_baseDir, "resave.bproj"));
        var sceneUri = new Uri(Path.Combine(_baseDir, "s", "s.scene"));
        var elementUri = new Uri(Path.Combine(_baseDir, "s", "e.belm"));

        var project = new Project { Uri = projectUri };
        var scene = new Scene(1024, 768, "s") { Uri = sceneUri };
        scene.Children.Add(new Element { Length = { Value = MediaTime.FromSeconds(3) }, Uri = elementUri });
        project.Items.Add(scene);
        CoreSerializer.StoreToUri(project, projectUri);

        var firstRestore = CoreSerializer.RestoreFromUri<Project>(projectUri);
        CoreSerializer.StoreToUri(firstRestore, projectUri);
        var secondRestore = CoreSerializer.RestoreFromUri<Project>(projectUri);

        var secondScene = (Scene)secondRestore.Items[0];
        Assert.Multiple(() =>
        {
            Assert.That(secondRestore.Items, Has.Count.EqualTo(1));
            Assert.That(secondScene.FrameSize.Value, Is.EqualTo(new PixelSize(1024, 768)));
            Assert.That(secondScene.Children, Has.Count.EqualTo(1));
            Assert.That(secondScene.Children[0].Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    // 2.0.0-preview.25 is the last release that reads what a diagonal clipping keeps from the sign of its width, so a save asks for a
    // later version.
    [TestCase("2.0.0-alpha.1", FileFormat.Floor)]
    [TestCase("2.0.0-preview.2", FileFormat.Floor)]
    [TestCase("2.0.0-preview.16", FileFormat.Floor)]
    [TestCase("2.0.0-preview.24", FileFormat.Floor)]
    [TestCase("2.0.0-preview.25", FileFormat.Floor)]
    [TestCase("2.1.0", "2.1.0")]
    public void A_save_records_the_higher_of_the_recorded_minimum_and_the_floor(
        string recordedMinAppVersion,
        string expectedMinAppVersion)
    {
        string path = SaveProjectRecording(recordedMinAppVersion);

        Project restored = CoreSerializer.RestoreFromUri<Project>(new Uri(path));
        string loadedMinAppVersion = restored.MinAppVersion;
        CoreSerializer.StoreToUri(restored, new Uri(path));
        JsonObject saved = JsonNode.Parse(File.ReadAllText(path))!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(loadedMinAppVersion, Is.EqualTo(recordedMinAppVersion));
            Assert.That((string?)saved["minAppVersion"], Is.EqualTo(expectedMinAppVersion));
            Assert.That((string?)saved["appVersion"], Is.EqualTo(BeutlApplication.Version));
            Assert.That(restored.MinAppVersion, Is.EqualTo(expectedMinAppVersion));
            Assert.That(restored.AppVersion, Is.EqualTo(BeutlApplication.Version));
        });
    }

    // The message names a version only in its safe display form, and never repeats text that is not a version.
    [TestCase("10.0.0", "10.0.0")]
    [TestCase("unknown-version", null)]
    [TestCase("1.0.0+", null)]
    [TestCase("1.0.0-alpha..1", null)]
    public void A_project_recording_a_minimum_this_build_does_not_meet_is_refused(
        string recordedMinAppVersion,
        string? displayVersion)
    {
        string path = SaveProjectRecording(recordedMinAppVersion);

        UnsupportedFileVersionException? refused = Assert.Throws<UnsupportedFileVersionException>(() =>
            CoreSerializer.RestoreFromUri<Project>(new Uri(path)));

        Assert.Multiple(() =>
        {
            Assert.That(refused!.RequiredVersion, Is.EqualTo(recordedMinAppVersion));
            Assert.That(refused.DisplayVersion, Is.EqualTo(displayVersion));
            Assert.That(refused.Uri.LocalPath, Is.EqualTo(path));
            Assert.That(
                refused.Message,
                displayVersion is null
                    ? Does.Contain(path).And.Not.Contain(recordedMinAppVersion)
                    : Does.Contain(path).And.Contain(displayVersion));
        });
    }

    // A project file an older build saved, recording its own version and the given minimum.
    private string SaveProjectRecording(string minAppVersion)
    {
        string path = Path.Combine(_baseDir, "recorded.bep");
        CoreSerializer.StoreToUri(new Project(), new Uri(path));
        JsonObject json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["appVersion"] = "1.1.0";
        json["minAppVersion"] = minAppVersion;
        json.JsonSave(path);
        return path;
    }
}
