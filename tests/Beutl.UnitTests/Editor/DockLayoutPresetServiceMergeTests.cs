using System.Diagnostics;
using System.Text.Json.Nodes;
using Beutl.Editor.Components.DockLayoutTab;

namespace Beutl.UnitTests.Editor;

// What two Beutl instances on one home need of dock-layout-presets.json (#5235): each has a store on the file, and an
// edit changes one preset in the file as it is now, so neither loses the presets the other saved.
[TestFixture]
public sealed class DockLayoutPresetServiceMergeTests
{
    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, "dock-layout-presets.json");

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("dock-layout-presets-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void Presets_saved_in_two_stores_on_one_file_are_both_kept()
    {
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();

        a.Save("Editing", Layout("a"));
        b.Save("Grading", Layout("b"));

        // In the file's order, the new preset at the end.
        Assert.That(Saved(), Is.EqualTo(new[] { "Editing=a", "Grading=b" }));
    }

    [Test]
    public void A_store_does_not_take_the_presets_the_other_saved()
    {
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();
        var edits = new List<string?>();
        b.Edited += edit => edits.Add(edit.Saved?.Name.Value);

        a.Save("Editing", Layout("a"));
        b.Save("Grading", Layout("b"));

        Assert.Multiple(() =>
        {
            Assert.That(b.Items.Select(item => item.Name.Value), Is.EqualTo(new[] { "Grading" }));
            Assert.That(edits, Is.EqualTo(new[] { "Grading" }), "only its own edit is raised");
        });
    }

    // Names are compared as Find compares them, so the two are one preset and the file keeps one entry for it.
    [Test]
    public void When_two_stores_save_one_name_the_later_one_wins()
    {
        Open().Save("First", Layout("first"));
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();

        a.Save("Editing", Layout("a"));
        b.Save(" editing ", Layout("b"));
        // The earlier store still holds its own layout, and must not write it back with another preset.
        a.Save("Grading", Layout("grading"));

        Assert.That(Saved(), Is.EqualTo(new[] { "First=first", "editing=b", "Grading=grading" }));
    }

    [Test]
    public void A_preset_one_store_removed_stays_removed_when_the_other_saves_another()
    {
        Seed("Editing", "Grading");
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();

        bool removed = a.Remove(a.Find("Editing")!);
        b.Save("Color", Layout("color"));

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(Saved(), Is.EqualTo(new[] { "Grading=grading", "Color=color" }));
        });
    }

    [Test]
    public void A_removal_keeps_the_presets_the_other_saved_and_removes_the_one_it_overwrote()
    {
        Seed("Editing", "Grading");
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();

        a.Save("Color", Layout("color"));
        a.Save("editing", Layout("overwritten"));
        bool removed = b.Remove(b.Find("Editing")!);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(Saved(), Is.EqualTo(new[] { "Grading=grading", "Color=color" }));
        });
    }

    [Test]
    public void A_rename_renames_the_preset_where_the_file_has_it_and_keeps_the_others()
    {
        Seed("Editing", "Grading");
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();
        var edits = new List<string>();
        b.Edited += edit => edits.Add($"{edit.RemovedName}>{edit.Saved?.Name.Value}");

        a.Save("Color", Layout("color"));
        bool renamed = b.Rename(b.Find("Editing")!, "Rough cut");

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.True);
            Assert.That(Saved(), Is.EqualTo(new[] { "Rough cut=editing", "Grading=grading", "Color=color" }));
            Assert.That(edits, Is.EqualTo(new[] { "Editing>Rough cut" }));
        });
    }

    // The entry in the file is the one that is renamed, so it keeps the layout the other instance saved for it.
    [Test]
    public void A_rename_keeps_the_layout_the_other_saved_under_the_old_name()
    {
        Seed("Editing");
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();

        a.Save("Editing", Layout("overwritten"));
        b.Rename(b.Find("Editing")!, "Rough cut");

        Assert.That(Saved(), Is.EqualTo(new[] { "Rough cut=overwritten" }));
    }

    [Test]
    public void A_rename_adds_the_preset_when_the_file_no_longer_has_the_old_name()
    {
        Seed("Editing", "Grading");
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();

        a.Remove(a.Find("Editing")!);
        bool renamed = b.Rename(b.Find("Editing")!, "Rough cut");

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.True);
            Assert.That(Saved(), Is.EqualTo(new[] { "Grading=grading", "Rough cut=editing" }));
        });
    }

    // The other instance added the new name, which this one did not know when it allowed the rename. Names stay
    // unique in the file: the renamed preset takes the place of both.
    [Test]
    public void A_rename_onto_a_name_the_other_added_leaves_one_preset_of_that_name()
    {
        Seed("Editing", "Grading");
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();

        a.Save("rough cut", Layout("other"));
        bool renamed = b.Rename(b.Find("Editing")!, "Rough cut");

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.True);
            Assert.That(Saved(), Is.EqualTo(new[] { "Rough cut=editing", "Grading=grading" }));
        });
    }

    [Test]
    public void A_rename_that_changes_only_the_case_keeps_the_preset()
    {
        Seed("Editing", "Grading");
        DockLayoutPresetService service = Open();

        bool renamed = service.Rename(service.Find("Editing")!, "EDITING");

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.True);
            Assert.That(Saved(), Is.EqualTo(new[] { "EDITING=editing", "Grading=grading" }));
        });
    }

    // Settings sync replaces every preset, so nothing of the file is kept.
    [Test]
    public void A_replacement_replaces_every_preset_the_file_has()
    {
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();
        a.Save("Editing", Layout("a"));
        int edits = 0;
        b.Edited += _ => edits++;

        bool replaced = b.ReplaceItems([new DockLayoutPresetItem("Synced", Layout("synced"))]);

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.True);
            Assert.That(Saved(), Is.EqualTo(new[] { "Synced=synced" }));
            Assert.That(edits, Is.Zero);
        });
    }

    // SaveItems writes the presets as the store holds them, such as after their names were set from outside, so it
    // has no single edit to add to the file.
    [Test]
    public void SaveItems_writes_the_presets_the_store_holds()
    {
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();
        a.Save("Editing", Layout("a"));
        b.Save("Grading", Layout("b"));
        a.Items[0].Name.Value = "Renamed";

        bool saved = a.SaveItems();

        Assert.Multiple(() =>
        {
            Assert.That(saved, Is.True);
            Assert.That(Saved(), Is.EqualTo(new[] { "Renamed=a" }));
        });
    }

    [TestCase(null, TestName = "{m}(missing)")]
    [TestCase("[{ \"Name\": ", TestName = "{m}(cut off)")]
    [TestCase("{ \"not\": \"an array\" }", TestName = "{m}(not an array)")]
    [TestCase("null", TestName = "{m}(null)")]
    [TestCase("", TestName = "{m}(empty)")]
    public void A_file_that_cannot_be_read_is_replaced_by_the_presets_the_store_holds(string? text)
    {
        DockLayoutPresetService service = Open();
        service.Save("Editing", Layout("editing"));
        if (text is null)
            File.Delete(FilePath);
        else
            File.WriteAllText(FilePath, text);

        DockLayoutPresetItem? saved = service.Save("Grading", Layout("grading"));

        Assert.Multiple(() =>
        {
            Assert.That(saved, Is.Not.Null);
            Assert.That(Saved(), Is.EqualTo(new[] { "Editing=editing", "Grading=grading" }));
        });
    }

    // What a store reading the file drops, a save drops too: an entry without a name or a layout, and a second entry
    // of one name.
    [Test]
    public void The_presets_of_the_file_are_read_as_a_store_reads_them_before_the_edit()
    {
        DockLayoutPresetService service = Open();
        File.WriteAllText(
            FilePath,
            new JsonArray(
                Entry("Editing", "first"),
                null,
                Entry("editing", "second"),
                new JsonObject { ["Name"] = "No layout" },
                new JsonObject { ["Layout"] = Layout("no name") },
                Entry("Grading", "grading")
            ).ToJsonString()
        );

        service.Save("Color", Layout("color"));

        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.Parse(File.ReadAllText(FilePath))!.AsArray(), Has.Count.EqualTo(3));
            Assert.That(Saved(), Is.EqualTo(new[] { "Editing=first", "Grading=grading", "Color=color" }));
        });
    }

    [Test]
    public void A_store_that_could_not_read_its_file_writes_nothing()
    {
        Seed("Editing");
        byte[] before = File.ReadAllBytes(FilePath);
        DockLayoutPresetService service;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            service = Open();
        }

        DockLayoutPresetItem? saved = service.Save("Grading", Layout("grading"));

        Assert.Multiple(() =>
        {
            Assert.That(service.IsRestored, Is.False);
            Assert.That(saved, Is.Null);
            Assert.That(service.SaveItems(), Is.False);
            Assert.That(File.ReadAllBytes(FilePath), Is.EqualTo(before));
        });
    }

    // The other instance may be in the middle of its save. The file is read only once the lock is taken, or the
    // save would change the content from before the other's write.
    [Test]
    public void A_save_that_waited_for_the_lock_keeps_what_was_written_meanwhile()
    {
        DockLayoutPresetService a = Open();
        DockLayoutPresetService b = Open();
        a.Save("Editing", Layout("a"));
        byte[] written = File.ReadAllBytes(FilePath);
        // Back to what both read, so that A's save falls into the time B waits.
        File.Delete(FilePath);
        Task save;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            save = Task.Run(() => b.Save("Grading", Layout("b")));
            // Long enough for the save to reach the lock, and well within the time it waits for it.
            Thread.Sleep(100);
            File.WriteAllBytes(FilePath, written);
        }

        save.Wait();

        Assert.That(Saved(), Is.EqualTo(new[] { "Editing=a", "Grading=b" }));
    }

    // A save can run on the UI thread, so it waits for the lock only so long.
    [Test]
    public void A_save_goes_on_without_the_lock_when_another_holds_it_for_too_long()
    {
        DockLayoutPresetService service = Open();
        TimeSpan waited;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            long started = Stopwatch.GetTimestamp();
            service.Save("Editing", Layout("editing"));
            waited = Stopwatch.GetElapsedTime(started);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Saved(), Is.EqualTo(new[] { "Editing=editing" }));
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(500)), "it waits for the lock first");
            Assert.That(waited, Is.LessThan(TimeSpan.FromSeconds(10)), "but not for as long as the lock is held");
        });
    }

    [Test]
    public void A_save_goes_on_without_the_lock_when_the_lock_file_cannot_be_created()
    {
        DockLayoutPresetService service = Open();
        // A directory in the way keeps the lock file from being opened, as a folder that cannot be written does.
        Directory.CreateDirectory(FilePath + ".lock");

        service.Save("Editing", Layout("editing"));

        Assert.That(Saved(), Is.EqualTo(new[] { "Editing=editing" }));
    }

    // With no other writer the file holds what the store does, and an edit of it must give the bytes that writing
    // the store's own presets gives. The second store finds no file at each save, so it writes its presets whole.
    [Test]
    public void With_no_other_writer_a_save_writes_the_bytes_of_the_stores_own_presets()
    {
        string wholePath = Path.Combine(_directory, "whole", "dock-layout-presets.json");
        Directory.CreateDirectory(Path.GetDirectoryName(wholePath)!);
        string seed = new JsonArray(
            Entry("Editing", "first"),
            null,
            Entry("editing", "second"),
            new JsonObject
            {
                ["Name"] = "Grading",
                ["Layout"] = Layout("grading"),
                ["Unknown"] = 1,
            }
        ).ToJsonString();
        File.WriteAllText(FilePath, seed);
        File.WriteAllText(wholePath, seed);
        var merged = new DockLayoutPresetService(FilePath);
        var whole = new DockLayoutPresetService(wholePath);
        Action<DockLayoutPresetService>[] edits =
        [
            service => service.Save("Color", Layout("color")),
            service => service.Save("EDITING", Layout("overwritten")),
            service => service.Rename(service.Find("Grading")!, "Rough cut"),
            service => service.Rename(service.Find("Rough cut")!, "ROUGH CUT"),
            service => service.Remove(service.Find("Editing")!),
            service => service.Save("Audio", Layout("audio")),
            service => service.ReplaceItems([service.Items[1], new DockLayoutPresetItem("Synced", Layout("synced"))]),
            service => service.SaveItems(),
        ];

        for (int i = 0; i < edits.Length; i++)
        {
            edits[i](merged);
            File.Delete(wholePath);
            edits[i](whole);

            Assert.That(File.ReadAllText(FilePath), Is.EqualTo(File.ReadAllText(wholePath)), $"after edit {i}");
        }
    }

    private DockLayoutPresetService Open() => new(FilePath);

    // Presets named so, each with a layout of its name in lower case.
    private void Seed(params string[] names)
    {
        DockLayoutPresetService service = Open();
        foreach (string name in names)
            service.Save(name, Layout(name.ToLowerInvariant()));
    }

    private static JsonObject Layout(string id) =>
        new()
        {
            ["DockLayout"] = new JsonObject { ["$type"] = "root", ["id"] = id },
        };

    private static JsonObject Entry(string name, string id) => new() { ["Name"] = name, ["Layout"] = Layout(id) };

    // The presets a store that starts now reads, each as "<name>=<its layout's id>".
    private string[] Saved() =>
        [.. Open().Items.Select(item => $"{item.Name.Value}={item.Layout["DockLayout"]!["id"]!.GetValue<string>()}")];
}
