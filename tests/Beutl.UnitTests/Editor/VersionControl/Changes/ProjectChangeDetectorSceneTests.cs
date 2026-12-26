using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// A scene file's changes are scene items: settings, markers, layers, groups, and elements that left the scene or came
// back while their files stayed.
[TestFixture]
public class ProjectChangeDetectorSceneTests
{
    private static Scene CreateScene() => new(1920, 1080, "Main") { Uri = new Uri("file:///project/scene/main.scene") };

    private static JsonObject ToJson(Scene scene) => CoreSerializer.SerializeToJsonObject(scene);

    private static ProjectChangeSet DetectScene(
        JsonObject before,
        JsonObject after,
        Dictionary<string, byte[]?>? oldFiles = null,
        Dictionary<string, byte[]?>? newFiles = null
    )
    {
        oldFiles ??= new Dictionary<string, byte[]?>();
        newFiles ??= new Dictionary<string, byte[]?>();
        oldFiles[MainScene.ScenePath] = ToBytes(before);
        newFiles[MainScene.ScenePath] = ToBytes(after);
        return Detect(oldFiles, newFiles, MainScene);
    }

    private static IReadOnlyList<ProjectChange> DetectSceneItems(JsonObject before, JsonObject after)
    {
        ProjectChangeSet changes = DetectScene(before, after);
        if (changes.IsEmpty)
        {
            return [];
        }

        SceneChanges scene = changes.Scenes.Single();
        Assert.That(scene.ScenePath, Is.EqualTo(MainScene.ScenePath));
        Assert.That(scene.Elements, Is.Empty);
        return scene.SceneItems;
    }

    [Test]
    public void Markers_added_removed_moved_and_changed_are_in_time_order()
    {
        Scene scene = CreateScene();
        var intro = new SceneMarker(MediaTime.FromSeconds(1), "Intro", Colors.Yellow, "first");
        var middle = new SceneMarker(MediaTime.FromSeconds(2), "Middle");
        scene.Markers.Add(intro);
        scene.Markers.Add(middle);
        JsonObject before = ToJson(scene);
        intro.Time.Value = MediaTime.FromSeconds(1.5);
        intro.Note.Value = "second";
        scene.Markers.Remove(middle);
        var outro = new SceneMarker(MediaTime.FromSeconds(4), "Outro");
        scene.Markers.Add(outro);

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, ToJson(scene));

        Assert.That(
            items.Select(item => (item.Kind, item.PropertyName, item.MarkerId, item.Time)),
            Is.EqualTo(
                new (ProjectChangeKind, string?, Guid?, MediaTime?)[]
                {
                    (ProjectChangeKind.MarkerChanged, "Time", intro.Id.Value, MediaTime.FromSeconds(1.5)),
                    (ProjectChangeKind.MarkerChanged, "Note", intro.Id.Value, MediaTime.FromSeconds(1.5)),
                    (ProjectChangeKind.MarkerRemoved, "Markers", middle.Id.Value, MediaTime.FromSeconds(2)),
                    (ProjectChangeKind.MarkerAdded, "Markers", outro.Id.Value, MediaTime.FromSeconds(4)),
                }
            )
        );
        Assert.Multiple(() =>
        {
            Assert.That(items[0].OldValue?.Time, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(items[0].NewValue?.Time, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            Assert.That(items[1].OldValue?.Text, Is.EqualTo("first"));
            Assert.That(items[1].NewValue?.Text, Is.EqualTo("second"));
            Assert.That(items[0].Path, Is.EqualTo("Intro"));
        });
    }

    [Test]
    public void Layer_settings_are_changed_per_member_with_the_layer_number()
    {
        Scene scene = CreateScene();
        var layer = new TimelineLayer { ZIndex = { Value = 2 }, Name = { Value = "Background" } };
        scene.Layers.Add(layer);
        JsonObject before = ToJson(scene);
        layer.IsLocked.Value = true;
        layer.Color.Value = Colors.Red;

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, ToJson(scene));

        Assert.That(items.Select(item => item.PropertyName), Is.EquivalentTo(new[] { "Color", "IsLocked" }));
        ProjectChange locked = items.Single(item => item.PropertyName == "IsLocked");
        Assert.Multiple(() =>
        {
            Assert.That(items.Select(item => item.Kind), Is.All.EqualTo(ProjectChangeKind.LayerSettingChanged));
            Assert.That(locked.ObjectPath, Is.EqualTo(new[] { layer.Id.Value }));
            Assert.That(
                locked.Title,
                Is.EqualTo(
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionChange_LayerSettingChangedFormat,
                        "2",
                        Strings.Lock
                    )
                )
            );
            Assert.That(locked.NewValue?.Text, Is.EqualTo(Strings.VersionChange_On));
            Assert.That(items.Single(item => item.PropertyName == "Color").NewValue?.Color, Is.EqualTo(Colors.Red));
        });
    }

    [Test]
    public void A_layer_entry_on_one_side_is_compared_with_a_fresh_layer()
    {
        Scene scene = CreateScene();
        JsonObject before = ToJson(scene);
        var layer = new TimelineLayer { ZIndex = { Value = 1 }, IsSolo = { Value = true } };
        scene.Layers.Add(layer);

        IReadOnlyList<ProjectChange> added = DetectSceneItems(before, ToJson(scene));
        IReadOnlyList<ProjectChange> removed = DetectSceneItems(ToJson(scene), before);

        Assert.Multiple(() =>
        {
            Assert.That(
                added.Select(item => (item.Kind, item.PropertyName)),
                Is.EqualTo(new[] { (ProjectChangeKind.LayerSettingChanged, "IsSolo") })
            );
            Assert.That(added[0].NewValue?.Text, Is.EqualTo(Strings.VersionChange_On));
            Assert.That(removed.Select(item => item.PropertyName), Is.EqualTo(new[] { "IsSolo" }));
            Assert.That(removed[0].NewValue?.Text, Is.EqualTo(Strings.VersionChange_Off));
        });
    }

    [Test]
    public void Layer_entries_with_other_ids_are_matched_by_their_layer_number()
    {
        Scene scene = CreateScene();
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 3 }, IsLocked = { Value = true } });
        JsonObject before = ToJson(scene);
        scene.Layers.Clear();
        var layer = new TimelineLayer
        {
            ZIndex = { Value = 3 },
            IsLocked = { Value = true },
            Name = { Value = "Titles" },
        };
        scene.Layers.Add(layer);

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, ToJson(scene));

        Assert.That(items.Select(item => item.PropertyName), Is.EqualTo(new[] { "Name" }));
        Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { layer.Id.Value }));
    }

    [Test]
    public void A_layer_entry_matched_by_its_id_is_not_taken_by_another_entry_s_layer_number()
    {
        Scene scene = CreateScene();
        var moved = new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } };
        scene.Layers.Add(moved);
        JsonObject before = ToJson(scene);
        var added = new TimelineLayer { ZIndex = { Value = 2 }, IsSolo = { Value = true } };
        scene.Layers.Insert(0, added);
        moved.ZIndex.Value = 5;

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, ToJson(scene));

        Assert.That(
            items.Select(item => (item.PropertyName, item.ObjectPath.Single())),
            Is.EqualTo(new[] { ("IsSolo", added.Id.Value) })
        );
    }

    // Older versions saved the row number as the name of a colored layer without one, which reads as no name.
    [Test]
    public void A_layer_name_that_is_its_row_number_is_no_name()
    {
        Scene scene = CreateScene();
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 4 }, Color = { Value = Colors.Blue } });
        JsonObject after = ToJson(scene);
        JsonObject before = ToJson(scene);
        before["Layers"]![0]!["Name"] = "4";

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, after);

        Assert.That(items, Is.Empty);
    }

    [Test]
    public void Groups_added_removed_and_changed_show_their_member_counts()
    {
        Guid[] ids = [.. Enumerable.Range(0, 7).Select(_ => Guid.NewGuid())];
        Scene scene = CreateScene();
        scene.Groups.Add([ids[0], ids[1]]);
        scene.Groups.Add([ids[2], ids[3]]);
        scene.Groups.Add([ids[4], ids[5]]);
        JsonObject before = ToJson(scene);
        scene.Groups.Clear();
        scene.Groups.Add([ids[0], ids[1], ids[6]]);
        scene.Groups.Add([ids[4], ids[5]]);
        scene.Groups.Add(ImmutableHashSet.Create(Guid.NewGuid(), Guid.NewGuid()));

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, ToJson(scene));

        Assert.That(
            items.Select(item => (item.Kind, item.Title, item.OldValue?.Text, item.NewValue?.Text)),
            Is.EquivalentTo(
                new (ProjectChangeKind, string, string?, string?)[]
                {
                    (ProjectChangeKind.GroupChanged, Strings.VersionChange_GroupChanged, "2", "3"),
                    (ProjectChangeKind.GroupChanged, Strings.VersionChange_GroupRemoved, "2", null),
                    (ProjectChangeKind.GroupChanged, Strings.VersionChange_GroupAdded, null, "2"),
                }
            )
        );
    }

    [Test]
    public void Scene_settings_are_changed_once_each()
    {
        Scene scene = CreateScene();
        JsonObject before = ToJson(scene);
        scene.Name.Value = "Edit";
        scene.FrameRate.Value = new Rational(60, 1);
        scene.MasterVolume.Value = 50;
        scene.FrameSize.Value = new PixelSize(1280, 720);
        scene.Duration.Value = MediaTime.FromSeconds(10);
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1)));

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, ToJson(scene));

        Assert.That(
            items.Where(item => item.Kind == ProjectChangeKind.SceneSettingChanged).Select(item => item.PropertyName),
            Is.EquivalentTo(new[] { "Name", "FrameRate", "MasterVolume", "FrameSize", "Duration" })
        );
        Assert.Multiple(() =>
        {
            // The item with a time comes first.
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.MarkerAdded));
            Assert.That(
                items.Single(item => item.PropertyName == "Duration").NewValue?.Time,
                Is.EqualTo(MediaTime.FromSeconds(10))
            );
        });
    }

    [Test]
    public void Width_and_height_count_when_the_frame_size_is_on_one_side_only()
    {
        Scene scene = CreateScene();
        JsonObject before = ToJson(scene);
        Assert.That(before.Remove("FrameSize"), Is.True);
        scene.FrameSize.Value = new PixelSize(1280, 720);

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, ToJson(scene));

        Assert.That(items.Select(item => item.PropertyName), Is.EquivalentTo(new[] { "Width", "Height" }));
    }

    [Test]
    public void The_fingerprint_reference_and_the_version_fields_are_not_changes()
    {
        Scene scene = CreateScene();
        JsonObject before = ToJson(scene);
        JsonObject after = ToJson(scene);
        after["MediaFingerprintFile"] = "media-fingerprints.json";
        after["minAppVersion"] = "2.0.0";

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, after);

        Assert.That(items, Is.Empty);
    }

    // Removing an element adds a literal Exclude entry for its file; a save drops it once the file is deleted.
    [Test]
    public void An_exclusion_that_follows_a_deleted_file_is_not_a_change()
    {
        Scene scene = CreateScene();
        (Element element, _) = CreateElement();
        JsonObject before = ToJson(scene);
        JsonObject after = ToJson(scene);
        after["Elements"]!["Exclude"] = "clip.belm";

        ProjectChangeSet changes = DetectScene(
            before,
            after,
            new Dictionary<string, byte[]?> { [ElementPath] = ToBytes(element) },
            new Dictionary<string, byte[]?>()
        );

        SceneChanges sceneChanges = changes.Scenes.Single();
        Assert.Multiple(() =>
        {
            Assert.That(sceneChanges.SceneItems, Is.Empty);
            Assert.That(sceneChanges.Elements.Single().Status, Is.EqualTo(ElementChangeStatus.Removed));
        });
    }

    [Test]
    public void An_exclusion_for_a_file_that_stays_takes_the_element_out_of_the_scene()
    {
        Scene scene = CreateScene();
        (Element element, _) = CreateElement();
        byte[] file = ToBytes(element);
        JsonObject before = ToJson(scene);
        JsonObject after = ToJson(scene);
        after["Elements"]!["Exclude"] = new JsonArray("clip.belm", "./other/../kept.belm");

        ProjectChangeSet changes = DetectScene(
            before,
            after,
            new Dictionary<string, byte[]?> { [ElementPath] = file },
            new Dictionary<string, byte[]?> { [ElementPath] = file }
        );

        IReadOnlyList<ProjectChange> items = changes.Scenes.Single().SceneItems;
        ProjectChange known = items.Single(item => item.ObjectPath.Count == 1);
        ProjectChange unknown = items.Single(item => item.ObjectPath.Count == 0);
        Assert.Multiple(() =>
        {
            Assert.That(items.Select(item => item.Kind), Is.All.EqualTo(ProjectChangeKind.ElementInclusionChanged));
            Assert.That(known.ObjectPath, Is.EqualTo(new[] { element.Id.Value }));
            Assert.That(
                known.Title,
                Is.EqualTo(
                    string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_ElementExcludedFormat, "Clip")
                )
            );
            Assert.That(known.Time, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(
                known.Path,
                Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_LayerFormat, "1"))
            );
            // A file not in the snapshots did not change, so it is still there.
            Assert.That(
                unknown.Title,
                Is.EqualTo(
                    string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_ElementExcludedFormat, "kept.belm")
                )
            );
            Assert.That(unknown.Time, Is.Null);
        });
    }

    [Test]
    public void An_exclusion_removed_while_the_file_stays_brings_the_element_back()
    {
        Scene scene = CreateScene();
        JsonObject after = ToJson(scene);
        JsonObject before = ToJson(scene);
        before["Elements"]!["Exclude"] = "kept.belm";
        // An include that only follows a new file is not shown.
        after["Elements"]!["Include"] = new JsonArray("**/*.belm", "new.belm");

        IReadOnlyList<ProjectChange> items = DetectSceneItems(before, after);

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.ElementInclusionChanged));
            Assert.That(
                items[0].Title,
                Is.EqualTo(
                    string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_ElementIncludedFormat, "kept.belm")
                )
            );
        });
    }

    [Test]
    public void Empty_scene_added_and_removed_produce_scene_level_items()
    {
        var scene = new Scene(1920, 1080, "Intro") { Uri = new Uri("file:///project/intro/intro.scene") };
        string scenePath = "intro/intro.scene";
        byte[] bytes = ToBytes(ToJson(scene));

        ProjectChangeSet added = Detect(
            new Dictionary<string, byte[]?>(),
            new Dictionary<string, byte[]?> { [scenePath] = bytes }
        );
        ProjectChangeSet removed = Detect(
            new Dictionary<string, byte[]?> { [scenePath] = bytes },
            new Dictionary<string, byte[]?>()
        );

        Assert.Multiple(() =>
        {
            SceneChanges addedGroup = added.Scenes.Single();
            Assert.That(addedGroup.SceneName, Is.EqualTo("Intro"));
            Assert.That(addedGroup.Elements, Is.Empty);
            Assert.That(addedGroup.SceneItems.Single().Kind, Is.EqualTo(ProjectChangeKind.SceneAdded));
            Assert.That(addedGroup.SceneItems.Single().Title, Is.EqualTo(Strings.VersionChange_SceneAdded));

            SceneChanges removedGroup = removed.Scenes.Single();
            Assert.That(removedGroup.SceneName, Is.EqualTo("Intro"));
            Assert.That(removedGroup.Elements, Is.Empty);
            Assert.That(removedGroup.SceneItems.Single().Kind, Is.EqualTo(ProjectChangeKind.SceneRemoved));
            Assert.That(removedGroup.SceneItems.Single().Title, Is.EqualTo(Strings.VersionChange_SceneRemoved));
        });
    }
}
