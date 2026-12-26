using System.Diagnostics;
using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Tools;

namespace Beutl.HeadlessUITests;

// Two Beutl instances can run on one home, and each holds the output presets it read when it loaded them (#5235). A
// save writes the file as it is on disk with what its own instance changed since it last read or wrote the file, so
// neither undoes what the other added, changed or removed. An instance never takes the other's presets into its list.
[TestFixture]
public sealed class OutputPresetMergeOnSaveTests
{
    // The output of an extension that is not installed here, so its preset does not load.
    private const string NotInstalled = "[Not.Installed]Not.Installed:FancyOutputExtension";

    // Every platform preset of this build. A file that has them all, each already applying its frame size and rates,
    // is one a load neither adds to nor updates, whether or not FFmpeg is installed here.
    private static readonly string[] s_platformKeys =
    [
        "Platform.YouTube_1080p60",
        "Platform.YouTube_4K60",
        "Platform.Twitter_1080p",
        "Platform.Instagram_Reels",
        "Platform.Instagram_Feed",
        "Platform.TikTok",
        "Platform.Discord_8MB",
    ];

    private static readonly string s_sceneOutput = TypeFormat.ToString(typeof(SceneOutputExtension));

    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, OutputPresetService.FileName);

    private string LockPath => FilePath + ".lock";

    private string OtherPath => Path.Combine(_directory, "other.json");

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"output-presets-merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    // The key behavior, and what #5235 reported: B holds the presets as they were before A's save, and its own save
    // wrote them back over A's.
    [Test]
    public void A_preset_added_in_one_instance_survives_one_added_in_the_other()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));

        Add(a, "Mobile", "mobile");
        Add(b, "Archive", "archive");

        Assert.That(
            UserPresets(Start()),
            Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive") })
        );
    }

    // Taking the other's presets in would change the list under the user, and settings sync, which reads the presets
    // of its instance and follows its saves, would record them as edits made here.
    [Test]
    public void An_instance_keeps_its_own_list_and_raises_only_its_own_save()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        int saved = 0;
        b.Saved += () => saved++;

        Add(a, "Mobile", "mobile");
        Add(b, "Archive", "archive");

        Assert.Multiple(() =>
        {
            Assert.That(UserPresets(b), Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));
            Assert.That(UserEntries(b.ReadEntries()!), Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));
            Assert.That(saved, Is.EqualTo(1));
        });
    }

    // A load only reads the file, so it shares it for reading and can run while the other instance reads it too
    // (#5254). Before the fix it opened the file for writing with no sharing, which failed against another read and
    // left this instance with the default presets.
    [Test]
    public void A_load_reads_the_file_while_another_instance_reads_it()
    {
        Seed(Entry("Web", "web"));

        OutputPresetService service;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            service = Start();
        }

        Assert.That(service.ReadEntries(), Is.Not.Null, "the file was restored");
        Assert.That(UserPresets(service), Is.EqualTo(new[] { ("Web", "web") }));
    }

    [Test]
    public void A_preset_added_in_one_instance_survives_every_later_save_of_the_other()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");

        // B never holds the preset, so each of its saves has to find it in the file again.
        Add(b, "Archive", "archive");
        Add(b, "Master", "master");
        Rename(b, Find(b, "Archive"), "Archive 4K");
        Remove(b, Find(b, "Master"));

        Assert.That(
            UserPresets(Start()),
            Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive 4K", "archive") })
        );
    }

    [Test]
    public void A_preset_removed_in_one_instance_is_not_written_back_by_the_other()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        Remove(a, Find(a, "Archive"));
        Add(b, "Mobile", "mobile");

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile") }));
    }

    [Test]
    public void A_preset_removed_in_one_instance_while_the_other_added_one_is_removed()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        Add(a, "Mobile", "mobile");
        Remove(b, Find(b, "Archive"));

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile") }));
    }

    [Test]
    public void A_preset_both_instances_removed_is_gone()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        Remove(a, Find(a, "Archive"));
        Remove(b, Find(b, "Archive"));

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web") }));
    }

    [Test]
    public void A_preset_renamed_in_one_instance_keeps_its_place_among_what_the_other_saved()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(
            Entry("Web", "web"),
            Entry("Archive", "archive"),
            Entry("Master", "master")
        );

        Add(a, "Mobile", "mobile");
        Rename(b, Find(b, "Archive"), "Archive 4K");

        Assert.That(
            UserEntries(),
            Is.EqualTo(new[] { ("Web", "web"), ("Archive 4K", "archive"), ("Master", "master"), ("Mobile", "mobile") })
        );
    }

    // The file no longer has the preset as B knows it, so B's rename has to find what A made of it. It is the entry
    // B never had that differs from B's only in its name.
    [Test]
    public void When_both_instances_rename_one_preset_the_later_save_wins()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        Rename(a, Find(a, "Web"), "Web A");
        Rename(b, Find(b, "Web"), "Web B");

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web B", "web"), ("Archive", "archive") }));
    }

    [Test]
    public void A_rename_that_a_later_one_replaced_is_not_written_back()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Rename(a, Find(a, "Web"), "Web A");
        Rename(b, Find(b, "Web"), "Web B");

        Add(a, "Mobile", "mobile");

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web B", "web"), ("Mobile", "mobile") }));
    }

    // What A added is no version of the preset B renamed, though it is the only entry B does not know. A preset that
    // the other instance removed and this one changed comes back as this one has it.
    [Test]
    public void A_rename_never_replaces_another_preset_the_other_instance_added()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Remove(a, Find(a, "Web"));
        Add(a, "Mobile", "mobile");

        Rename(b, Find(b, "Web"), "Web B");

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Mobile", "mobile"), ("Web B", "web") }));
    }

    // Names are not unique in this store, as after "Convert to preset" twice, so an entry is found by all it holds.
    [Test]
    public void Of_two_presets_with_one_name_the_one_that_was_edited_changes()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "one"), Entry("Web", "two"));
        Add(a, "Mobile", "mobile");

        Rename(b, b.Items.First(item => Marker(item) == "two"), "Web 2");
        (string, string)[] renamed = UserEntries();
        Remove(b, Find(b, "Web"));

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(new[] { ("Web", "one"), ("Web 2", "two"), ("Mobile", "mobile") }));
            Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web 2", "two"), ("Mobile", "mobile") }));
        });
    }

    // Of two presets that hold the same, one added here is added although the file has an equal one.
    [Test]
    public void A_preset_the_user_has_twice_is_written_twice()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");

        Add(b, "Copy", "copy");
        Add(b, "Copy", "copy");
        (string, string)[] added = UserEntries();
        Remove(b, Find(b, "Copy"));

        Assert.Multiple(() =>
        {
            Assert.That(
                added,
                Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Copy", "copy"), ("Copy", "copy") })
            );
            Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Copy", "copy") }));
        });
    }

    // Both instances make the same edit when settings sync brings each the same change. The second save finds the
    // file without the entry it gave up, and the equal entry that is still there is the one both keep.
    [Test]
    public void Of_two_equal_presets_the_one_both_instances_kept_stays_when_both_rename_the_other()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Copy", "copy"), Entry("Copy", "copy"));

        Rename(a, a.Items.Last(item => item.Name.Value == "Copy"), "Renamed");
        Rename(b, b.Items.Last(item => item.Name.Value == "Copy"), "Renamed");

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Copy", "copy"), ("Renamed", "copy") }));
    }

    // A preset of an extension that is not installed is no preset in either list, and stays where the file has it.
    [Test]
    public void An_entry_that_did_not_load_survives_the_saves_of_both_instances()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(
            Entry("Fancy", "fancy", extension: NotInstalled),
            Entry("Web", "web")
        );

        Add(a, "Mobile", "mobile");
        Add(b, "Archive", "archive");
        Remove(b, Find(b, "Web"));
        Add(a, "Master", "master");

        Assert.Multiple(() =>
        {
            Assert.That(
                UserEntries(),
                Is.EqualTo(
                    new[] { ("Fancy", "fancy"), ("Mobile", "mobile"), ("Archive", "archive"), ("Master", "master") }
                )
            );
            Assert.That(
                FileEntries()[s_platformKeys.Length]!["Extension"]!.GetValue<string>(),
                Is.EqualTo(NotInstalled)
            );
        });
    }

    [Test]
    public void A_save_writes_the_whole_list_when_the_file_is_gone()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        File.Delete(FilePath);

        Add(b, "Archive", "archive");

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));
    }

    [TestCase("[{\"Name\": \"cut off", TestName = "{m}(cut off)")]
    [TestCase("{\"Name\": \"Web\"}", TestName = "{m}(not an array)")]
    [TestCase("[{\"Name\": \"A\", \"Name\": \"B\"}]", TestName = "{m}(repeated key)")]
    [TestCase("", TestName = "{m}(empty)")]
    public void A_save_writes_the_whole_list_when_the_file_cannot_be_read(string text)
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        File.WriteAllText(FilePath, text);

        Assert.DoesNotThrow(() => Add(b, "Archive", "archive"));

        Assert.That(UserPresets(Start()), Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));
    }

    // The other instance may be in the middle of its save. The file is read only once the lock is taken, or the
    // save would take the content from before the other's write for the file it knows and write its list over it.
    [Test]
    public void A_save_that_waited_for_the_lock_keeps_what_was_written_meanwhile()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        byte[] read = File.ReadAllBytes(FilePath);
        Add(a, "Mobile", "mobile");
        byte[] written = File.ReadAllBytes(FilePath);
        // Back to what both read, so that A's save falls into the time B waits.
        File.WriteAllBytes(FilePath, read);
        Task save;
        using (new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            save = Task.Run(() => Add(b, "Archive", "archive"));
            // Long enough for the save to reach the lock, and well within the time it waits for it.
            Thread.Sleep(100);
            File.WriteAllBytes(FilePath, written);
        }

        save.Wait();

        Assert.That(
            UserPresets(Start()),
            Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive") })
        );
    }

    // A save can run on the UI thread, so it waits for the lock only so long.
    [Test]
    public void A_save_goes_on_without_the_lock_when_another_holds_it_for_too_long()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        TimeSpan waited;
        using (new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            long started = Stopwatch.GetTimestamp();
            Add(b, "Archive", "archive");
            waited = Stopwatch.GetElapsedTime(started);
        }

        Assert.Multiple(() =>
        {
            Assert.That(
                UserPresets(Start()),
                Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive") })
            );
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(500)), "it waits for the lock first");
            Assert.That(waited, Is.LessThan(TimeSpan.FromSeconds(10)), "but not for as long as the lock is held");
        });
    }

    [Test]
    public void A_save_goes_on_without_the_lock_when_the_lock_file_cannot_be_created()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        // A directory in the way keeps the lock file from being opened, as a folder that cannot be written does.
        Directory.CreateDirectory(LockPath);

        Add(a, "Mobile", "mobile");
        Add(b, "Archive", "archive");

        Assert.That(
            UserPresets(Start()),
            Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive") })
        );
    }

    // Deleting it would let an instance that waits for it and one that creates it anew each hold a lock.
    [Test]
    public void A_save_leaves_its_lock_file_behind_and_free()
    {
        Seed();

        Add(Start(), "Mobile", "mobile");

        Assert.That(File.Exists(LockPath), Is.True);
        Assert.DoesNotThrow(() =>
            new FileStream(LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose()
        );
    }

    // Without the lock, a save can read the file before the other instance's save and replace it after.
    [Test]
    public void Two_instances_that_save_at_the_same_time_lose_no_preset()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo();

        // Few enough that neither instance waits for the other's whole run, which would outlast the wait for the lock.
        Parallel.Invoke(
            () =>
            {
                for (int i = 1; i <= 10; i++)
                    Add(a, $"A {i}", "a");
            },
            () =>
            {
                for (int i = 1; i <= 10; i++)
                    Add(b, $"B {i}", "b");
            }
        );

        (string Name, string Marker)[] saved = UserPresets(Start());
        Assert.Multiple(() =>
        {
            Assert.That(
                saved.Where(preset => preset.Marker == "a").Select(preset => preset.Name),
                Is.EqualTo(Enumerable.Range(1, 10).Select(i => $"A {i}"))
            );
            Assert.That(
                saved.Where(preset => preset.Marker == "b").Select(preset => preset.Name),
                Is.EqualTo(Enumerable.Range(1, 10).Select(i => $"B {i}"))
            );
        });
    }

    // Settings sync replaces the entries of its instance, which do not have what the other instance added.
    [Test]
    public void Entries_that_settings_sync_replaces_keep_what_the_other_instance_added()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        int saved = 0;
        b.Saved += () => saved++;

        JsonArray entries = b.ReadEntries()!;
        entries.Add(Entry("Synced", "synced"));
        bool replaced = b.ReplaceEntries(entries);

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.True);
            Assert.That(
                UserPresets(Start()),
                Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Synced", "synced") })
            );
            Assert.That(UserPresets(b), Is.EqualTo(new[] { ("Web", "web"), ("Synced", "synced") }));
            Assert.That(saved, Is.Zero, "what sync applies is no edit of the user's");
        });
    }

    // Both instances sync, so a change in the cloud reaches each of them, and the second one saves it into a file
    // that has it already.
    [Test]
    public void A_change_that_settings_sync_brings_to_both_instances_is_written_once()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        foreach (OutputPresetService service in new[] { a, b })
        {
            // A changed preset, a removed one and a new one.
            JsonArray entries = service.ReadEntries()!;
            entries[IndexOf(entries, "Web")] = Entry("Web", "web-from-the-cloud");
            entries.RemoveAt(IndexOf(entries, "Archive"));
            entries.Add(Entry("Synced", "synced"));
            Assert.That(service.ReplaceEntries(entries), Is.True);
        }

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web", "web-from-the-cloud"), ("Synced", "synced") }));
    }

    // A preset that changed under its name is found by the name, which is what settings sync takes a preset by.
    [Test]
    public void When_both_instances_change_one_preset_under_its_name_the_later_save_wins()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"), Entry("Archive", "archive"));

        foreach ((OutputPresetService service, string marker) in new[] { (a, "web-then"), (b, "web-now") })
        {
            JsonArray entries = service.ReadEntries()!;
            entries[IndexOf(entries, "Web")] = Entry("Web", marker);
            Assert.That(service.ReplaceEntries(entries), Is.True);
        }

        Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web", "web-now"), ("Archive", "archive") }));
    }

    // A preset made of an output keeps the output's destination file, which settings sync does not carry. So the
    // instance that made the preset saves it with the path, and the other one gets it from the cloud without.
    [Test]
    public void A_preset_that_comes_from_the_cloud_without_its_destination_file_is_the_one_the_file_has()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        a.Items.Add(
            new OutputPresetItem(
                SceneOutputExtension.Instance,
                new JsonObject { ["Marker"] = "mobile", ["DestinationFile"] = "/home/me/mobile.mp4" },
                "Mobile"
            )
        );
        a.SaveItems();

        JsonArray entries = b.ReadEntries()!;
        entries.Add(Entry("Mobile", "mobile"));
        Assert.That(b.ReplaceEntries(entries), Is.True);
        JsonArray applied = FileEntries();
        Rename(b, Find(b, "Mobile"), "Phone");

        Assert.Multiple(() =>
        {
            Assert.That(UserEntries(applied), Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile") }));
            Assert.That(
                applied[^1]!["Json"]!["DestinationFile"]!.GetValue<string>(),
                Is.EqualTo("/home/me/mobile.mp4")
            );
            Assert.That(UserEntries(), Is.EqualTo(new[] { ("Web", "web"), ("Phone", "mobile") }));
        });
    }

    // Every start on a home without presets creates the presets a home starts with, and the settings of each
    // start's presets have ids of their own. A's start and first save fall into B's start, after B found no file.
    [Test]
    public void Two_instances_that_start_on_a_home_without_presets_save_one_copy_of_each_preset()
    {
        OutputPresetService? a = null;
        var b = new OutputPresetService(
            FilePath,
            new InterruptingPreferences(() =>
            {
                a = new OutputPresetService(FilePath, new SettingsSyncOutputPresetsTests.MemoryPreferences());
                Add(a, "Mobile", "mobile");
            })
        );

        Add(b, "Archive", "archive");

        OutputPresetService next = Start();
        Assert.Multiple(() =>
        {
            Assert.That(next.Items.Select(item => item.Name.Value), Is.Unique);
            Assert.That(next.Items, Has.Count.EqualTo(a!.Items.Count + 1), "A's presets, and the one B added");
            Assert.That(
                next.Items.Select(item => item.Name.Value),
                Is.SupersetOf(new[] { "High Quality", "Mobile", "Archive" })
            );
            Assert.That(
                b.Items.Select(item => item.Name.Value),
                Does.Contain("High Quality").And.Not.Contain("Mobile")
            );
        });
    }

    // A file saved before the platform presets had keys: each start finds them by name, gives them their key and
    // saves. A's start falls into B's, after B read the file.
    [Test]
    public void Two_instances_that_update_a_platform_preset_at_their_start_save_it_once()
    {
        new JsonArray([
            Entry(Strings.Preset_YouTube_1080p60, "platform"),
            .. PlatformEntries().Skip(1),
            Entry("Web", "web"),
        ]).JsonSave(FilePath);
        OutputPresetService? a = null;
        var b = new OutputPresetService(
            FilePath,
            new InterruptingPreferences(() =>
                a = new OutputPresetService(FilePath, new SettingsSyncOutputPresetsTests.MemoryPreferences())
            )
        );

        Add(b, "Archive", "archive");

        JsonArray file = FileEntries();
        Assert.Multiple(() =>
        {
            Assert.That(a!.Items[0].PresetKey, Is.EqualTo(s_platformKeys[0]), "A updated the preset first");
            Assert.That(b.Items[0].PresetKey, Is.EqualTo(s_platformKeys[0]), "and so did B");
            Assert.That(
                file.Select(entry => entry!["PresetKey"]?.GetValue<string>()).Where(key => key is not null),
                Is.EqualTo(s_platformKeys)
            );
            Assert.That(UserEntries(file), Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));
        });
    }

    // Each instance that finds a platform preset missing at its start creates one, as when FFmpeg was installed since
    // the last start, and the settings of the two have ids of their own.
    [Test]
    public void A_platform_preset_the_other_instance_created_as_well_is_not_added_again()
    {
        JsonObject theirs = Entry("YouTube", "the-ids-of-the-other-instance", presetKey: s_platformKeys[0]);

        JsonArray merged = OutputPresetFileMerge.Apply(
            file: [Entry("Web", "web"), theirs.DeepClone()],
            baseline: [Entry("Web", "web")],
            memory: [Entry("Web", "web"), Entry("YouTube", "the-ids-of-this-instance", presetKey: s_platformKeys[0])]
        );

        Assert.That(merged.ToJsonString(), Is.EqualTo(new JsonArray(Entry("Web", "web"), theirs).ToJsonString()));
    }

    [Test]
    public void A_save_that_fails_leaves_its_edit_to_the_next_save()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        int saved = 0;
        b.Saved += () => saved++;

        WhileTheFileCannotBeWritten(() =>
        {
            b.Items.Add(NewItem("Archive", "archive"));
            Assert.That(b.SaveItems, Throws.Exception);
        });
        int savedByTheFailure = saved;
        Add(b, "Master", "master");

        Assert.Multiple(() =>
        {
            Assert.That(savedByTheFailure, Is.Zero);
            Assert.That(
                UserPresets(Start()),
                Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive"), ("Master", "master") })
            );
        });
    }

    [Test]
    public void Entries_from_settings_sync_that_cannot_be_written_are_not_taken()
    {
        (OutputPresetService a, OutputPresetService b) = StartTwo(Entry("Web", "web"));
        Add(a, "Mobile", "mobile");
        JsonArray entries = b.ReadEntries()!;
        entries.Add(Entry("Synced", "synced"));

        bool replaced = true;
        WhileTheFileCannotBeWritten(() => replaced = b.ReplaceEntries(entries));
        (string, string)[] kept = UserPresets(b);
        Add(b, "Archive", "archive");

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.False);
            Assert.That(kept, Is.EqualTo(new[] { ("Web", "web") }));
            Assert.That(
                UserPresets(Start()),
                Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile"), ("Archive", "archive") })
            );
        });
    }

    // A save of the only instance on a home writes its whole list, as every save did before #5235: the entries as a
    // load makes them, in the order of the list, without the entries that are null.
    [Test]
    public void One_instance_alone_writes_its_whole_list_as_before()
    {
        JsonObject legacy = Entry("Legacy", "legacy");
        // What a load reads one way and a save writes another.
        legacy["Unknown"] = new JsonObject { ["k"] = 1.0 };
        legacy["PresetKey"] = null;
        JsonObject oldPlatform = Entry("Old platform", "old-platform", presetKey: s_platformKeys[0]);
        oldPlatform["Json"]!.AsObject().Remove(OutputViewModel.AppliesFrameSizeAndRatesKey);
        JsonArray file =
        [
            oldPlatform,
            .. PlatformEntries().Skip(1),
            null,
            Entry("Fancy", "fancy", extension: NotInstalled),
            legacy,
            Entry("Web", "web"),
        ];
        File.WriteAllText(FilePath, file.ToJsonString());
        var saves = new List<(string Step, byte[] Written, byte[] Whole)>();

        // The load updates the old platform preset and saves.
        OutputPresetService service = Start();
        saves.Add(Saved("load", service));
        Add(service, "Mobile", "mobile");
        saves.Add(Saved("add", service));
        Rename(service, Find(service, "Web"), "Web 1080p");
        saves.Add(Saved("rename", service));
        Remove(service, Find(service, "Legacy"));
        saves.Add(Saved("remove", service));
        JsonArray replaced = service.ReadEntries()!;
        replaced.Add(Entry("Synced", "synced"));
        Assert.That(service.ReplaceEntries(replaced), Is.True);
        saves.Add(Saved("replace", service));
        // Only a save of the whole list writes a new order, which tells it from a save of an edit.
        MoveLastEntryFirst(service);
        saves.Add(Saved("reorder", service));

        Assert.Multiple(() =>
        {
            foreach ((string step, byte[] written, byte[] whole) in saves)
            {
                Assert.That(written, Is.EqualTo(whole), step);
            }

            Assert.That(
                UserPresets(Start()),
                Is.EqualTo(new[] { ("Synced", "synced"), ("Web 1080p", "web"), ("Mobile", "mobile") })
            );
        });
    }

    // The presets a home starts with hold what an encoder's settings do: numbers, nulls, ids and nested settings. A
    // save compares the file with what this instance wrote last, and one that took a value's form in the file for
    // another instance's change would write an edit, which leaves a new order out.
    [Test]
    public void One_instance_alone_on_a_new_home_writes_its_whole_list_as_before()
    {
        var saves = new List<(string Step, byte[] Written, byte[] Whole)>();

        var service = new OutputPresetService(FilePath, new SettingsSyncOutputPresetsTests.MemoryPreferences());
        Add(service, "Mobile", "mobile");
        saves.Add(Saved("add", service));
        MoveLastEntryFirst(service);
        saves.Add(Saved("reorder", service));
        Rename(service, Find(service, "Mobile"), "Phone");
        saves.Add(Saved("rename", service));
        // A start that reads what the first one wrote.
        service = Start();
        MoveLastEntryFirst(service);
        saves.Add(Saved("reorder after a restart", service));

        Assert.Multiple(() =>
        {
            foreach ((string step, byte[] written, byte[] whole) in saves)
            {
                Assert.That(written, Is.EqualTo(whole), step);
            }

            Assert.That(FileEntries()[1]!["Name"]!.GetValue<string>(), Is.EqualTo("Phone"));
            Assert.That(Start().Items.Select(item => item.Name.Value), Does.Contain("High Quality"));
        });
    }

    // An instance that loads the file as it is now.
    private OutputPresetService Start() => new(FilePath, Matched());

    // Two instances that load one file, which has the platform presets and then the entries.
    private (OutputPresetService A, OutputPresetService B) StartTwo(params JsonObject[] entries)
    {
        Seed(entries);
        return (Start(), Start());
    }

    private void Seed(params JsonObject[] entries) =>
        new JsonArray([.. PlatformEntries(), .. entries]).JsonSave(FilePath);

    private static JsonObject[] PlatformEntries() =>
        [.. s_platformKeys.Select(key => Entry(key, "platform", presetKey: key))];

    // The preferences of a home whose platform presets were matched by name already, as after its first start.
    private static SettingsSyncOutputPresetsTests.MemoryPreferences Matched()
    {
        var preferences = new SettingsSyncOutputPresetsTests.MemoryPreferences();
        preferences.Set(OutputPresetService.PlatformPresetNamesMatchedKey, true);
        return preferences;
    }

    private static JsonObject Entry(string name, string marker, string? presetKey = null, string? extension = null)
    {
        var json = new JsonObject { ["Marker"] = marker };
        var entry = new JsonObject
        {
            ["Extension"] = extension ?? s_sceneOutput,
            ["Json"] = json,
            ["Name"] = name,
        };
        if (presetKey != null)
        {
            // As a platform preset is saved: it applies the frame size and rates it is named after.
            json[OutputViewModel.AppliesFrameSizeAndRatesKey] = true;
            entry["PresetKey"] = presetKey;
        }

        return entry;
    }

    private static OutputPresetItem NewItem(string name, string marker) =>
        new(SceneOutputExtension.Instance, new JsonObject { ["Marker"] = marker }, name);

    // The three edits of the view: each changes Items and then saves.
    private static void Add(OutputPresetService service, string name, string marker)
    {
        service.Items.Add(NewItem(name, marker));
        service.SaveItems();
    }

    private static void Rename(OutputPresetService service, OutputPresetItem item, string name)
    {
        item.Name.Value = name;
        service.SaveItems();
    }

    private static void Remove(OutputPresetService service, OutputPresetItem item)
    {
        service.Items.Remove(item);
        service.SaveItems();
    }

    // A new order of the list, as settings sync can give it. No edit of the view makes one.
    private static void MoveLastEntryFirst(OutputPresetService service)
    {
        JsonArray entries = service.ReadEntries()!;
        JsonNode? last = entries[^1];
        entries.RemoveAt(entries.Count - 1);
        entries.Insert(0, last);
        Assert.That(service.ReplaceEntries(entries), Is.True);
    }

    // What the last save wrote, beside the whole list of the instance as a save wrote it before #5235.
    private (string Step, byte[] Written, byte[] Whole) Saved(string step, OutputPresetService service)
    {
        service.ReadEntries()!.JsonSave(OtherPath);
        return (step, File.ReadAllBytes(FilePath), File.ReadAllBytes(OtherPath));
    }

    // A directory in the file's place keeps a save from replacing the file, as a folder that cannot be written does.
    // Afterwards the file is as it was.
    private void WhileTheFileCannotBeWritten(Action action)
    {
        string aside = FilePath + ".aside";
        File.Move(FilePath, aside);
        Directory.CreateDirectory(FilePath);
        try
        {
            action();
        }
        finally
        {
            Directory.Delete(FilePath);
            File.Move(aside, FilePath);
        }
    }

    private static OutputPresetItem Find(OutputPresetService service, string name) =>
        service.Items.First(item => item.PresetKey == null && item.Name.Value == name);

    private static string Marker(OutputPresetItem item) => item.Json["Marker"]!.GetValue<string>();

    // The user's presets in an instance's list, each with what tells it apart.
    private static (string Name, string Marker)[] UserPresets(OutputPresetService service) =>
        [.. service.Items.Where(item => item.PresetKey == null).Select(item => (item.Name.Value, Marker(item)))];

    private JsonArray FileEntries() => JsonNode.Parse(File.ReadAllText(FilePath))!.AsArray();

    private (string Name, string Marker)[] UserEntries() => UserEntries(FileEntries());

    // The entries that are the user's, each with what tells it apart.
    private static (string Name, string Marker)[] UserEntries(JsonArray entries) =>
        [
            .. entries
                .Where(entry => entry is not null && entry["PresetKey"] is null)
                .Select(entry => (entry!["Name"]!.GetValue<string>(), entry["Json"]!["Marker"]!.GetValue<string>())),
        ];

    // Where the entries have the user's preset of a name.
    private static int IndexOf(JsonArray entries, string name)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i] is { } entry && entry["PresetKey"] is null && entry["Name"]!.GetValue<string>() == name)
                return i;
        }

        throw new InvalidOperationException($"The entries have no preset named {name}.");
    }

    // Preferences whose first read runs an action. A load reads them after it read the file and before it saves,
    // which is where the start or the save of another instance can fall.
    private sealed class InterruptingPreferences(Action interrupt) : IPreferences
    {
        private readonly SettingsSyncOutputPresetsTests.MemoryPreferences _values = new();
        private Action? _interrupt = interrupt;

        public void Set<T>(string key, T value) => _values.Set(key, value);

        public T Get<T>(string key, T defaultValue)
        {
            Interlocked.Exchange(ref _interrupt, null)?.Invoke();
            return _values.Get(key, defaultValue);
        }
    }
}
