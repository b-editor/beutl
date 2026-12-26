using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Api;
using Beutl.Api.Services;

namespace Beutl.UnitTests.Api;

// What two Beutl instances on one home need of keymap.json (#5235): each has a store on the file, and a save changes
// one command on one platform in the file as it is now, so neither loses the shortcuts the other saved.
[TestFixture]
public sealed class ContextCommandSettingsStoreMergeTests
{
    private const string LegacyDelete = "Beutl.Services.PrimitiveImpls.TimelineTabExtension.Delete";
    private const string RemovedExclude = "Beutl.Services.PrimitiveImpls.TimelineTabExtension.Exclude";
    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, "keymap.json");

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("keymap-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void Shortcuts_saved_in_two_stores_on_one_file_are_both_kept()
    {
        ContextCommandSettingsStore a = Open();
        ContextCommandSettingsStore b = Open();

        a.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        b.Save("b.command", Keys("Ctrl+B"), OSPlatform.Windows);

        Assert.Multiple(() =>
        {
            Assert.That(Saved("a.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+A" }), "the shortcut A saved");
            Assert.That(Saved("b.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+B" }), "the shortcut B saved");
        });
    }

    [Test]
    public void A_store_does_not_take_the_shortcuts_the_other_saved()
    {
        ContextCommandSettingsStore a = Open();
        ContextCommandSettingsStore b = Open();
        int edits = 0;
        b.OverridesChanged += (_, _) => edits++;

        a.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        b.Save("b.command", Keys("Ctrl+B"), OSPlatform.Windows);

        Assert.Multiple(() =>
        {
            Assert.That(b.Restore("a.command"), Is.Empty);
            Assert.That(b.Contains("a.command", OSPlatform.Windows), Is.False);
            Assert.That(edits, Is.EqualTo(1), "only its own edit is raised");
        });
    }

    [Test]
    public void When_two_stores_save_one_command_the_later_one_wins()
    {
        ContextCommandSettingsStore a = Open();
        ContextCommandSettingsStore b = Open();

        a.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        b.Save("a.command", Keys("Ctrl+B", null), OSPlatform.Windows);
        // The earlier store still holds its own gesture, and must not write it back with another command.
        a.Save("other.command", Keys("Ctrl+O"), OSPlatform.Windows);

        Assert.That(Saved("a.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+B", null }));
    }

    [Test]
    public void One_command_saved_for_two_platforms_keeps_both()
    {
        ContextCommandSettingsStore a = Open();
        ContextCommandSettingsStore b = Open();

        a.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        b.Save("a.command", Keys("Cmd+A"), OSPlatform.OSX);

        Assert.Multiple(() =>
        {
            Assert.That(Saved("a.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+A" }));
            Assert.That(Saved("a.command", OSPlatform.OSX), Is.EqualTo(new[] { "Cmd+A" }));
        });
    }

    [Test]
    public void A_shortcut_one_store_reset_stays_reset_when_the_other_saves_another()
    {
        Open().Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        ContextCommandSettingsStore a = Open();
        ContextCommandSettingsStore b = Open();

        bool cleared = a.Clear("a.command", OSPlatform.Windows);
        b.Save("b.command", Keys("Ctrl+B"), OSPlatform.Windows);

        Assert.Multiple(() =>
        {
            Assert.That(cleared, Is.True);
            Assert.That(Open().Contains("a.command", OSPlatform.Windows), Is.False);
            Assert.That(Saved("b.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+B" }));
        });
    }

    [Test]
    public void A_reset_keeps_the_shortcuts_the_other_saved()
    {
        Open().Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        ContextCommandSettingsStore a = Open();
        ContextCommandSettingsStore b = Open();

        a.Save("b.command", Keys("Ctrl+B"), OSPlatform.Windows);
        bool cleared = b.Clear("a.command", OSPlatform.Windows);

        Assert.Multiple(() =>
        {
            Assert.That(cleared, Is.True);
            Assert.That(Open().Contains("a.command", OSPlatform.Windows), Is.False);
            Assert.That(Saved("b.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+B" }));
        });
    }

    // An older file may spell a platform in another case, and a reset removes the command from every spelling.
    [Test]
    public void A_reset_removes_the_command_from_every_spelling_of_the_platform_the_file_has()
    {
        Open().Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        ContextCommandSettingsStore store = Open();
        // What another writer left since this store read the file.
        File.WriteAllText(
            FilePath,
            new JsonObject
            {
                ["windows"] = new JsonObject { ["a.command"] = "F1" },
                ["Windows"] = new JsonObject
                {
                    ["a.command"] = new JsonArray("F2"),
                    ["b.command"] = new JsonArray("F3"),
                },
            }.ToJsonString()
        );

        bool cleared = store.Clear("a.command", OSPlatform.Windows);

        Assert.Multiple(() =>
        {
            Assert.That(cleared, Is.True);
            Assert.That(Open().Contains("a.command", OSPlatform.Windows), Is.False);
            Assert.That(Saved("b.command", OSPlatform.Windows), Is.EqualTo(new[] { "F3" }));
        });
    }

    [TestCase(null, TestName = "{m}(missing)")]
    [TestCase("{\"Windows\": ", TestName = "{m}(cut off)")]
    [TestCase("[\"Windows\"]", TestName = "{m}(not an object)")]
    [TestCase("{\"Windows\": {}, \"Windows\": {}}", TestName = "{m}(a repeated key)")]
    [TestCase("null", TestName = "{m}(null)")]
    [TestCase("", TestName = "{m}(empty)")]
    public void A_file_that_cannot_be_read_is_replaced_by_the_shortcuts_the_store_holds(string? text)
    {
        ContextCommandSettingsStore store = Open();
        store.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        if (text is null)
            File.Delete(FilePath);
        else
            File.WriteAllText(FilePath, text);

        store.Save("b.command", Keys("Ctrl+B"), OSPlatform.Windows);

        Assert.Multiple(() =>
        {
            Assert.That(Saved("a.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+A" }));
            Assert.That(Saved("b.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+B" }));
        });
    }

    // The other instance may be in the middle of its save. The file is read only once the lock is taken, or the
    // save would change the content from before the other's write.
    [Test]
    public void A_save_that_waited_for_the_lock_keeps_what_was_written_meanwhile()
    {
        ContextCommandSettingsStore a = Open();
        ContextCommandSettingsStore b = Open();
        a.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        byte[] written = File.ReadAllBytes(FilePath);
        // Back to what both read, so that A's save falls into the time B waits.
        File.Delete(FilePath);
        Task save;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            save = Task.Run(() => b.Save("b.command", Keys("Ctrl+B"), OSPlatform.Windows));
            // Long enough for the save to reach the lock, and well within the time it waits for it.
            Thread.Sleep(100);
            File.WriteAllBytes(FilePath, written);
        }

        save.Wait();

        Assert.Multiple(() =>
        {
            Assert.That(
                Saved("a.command", OSPlatform.Windows),
                Is.EqualTo(new[] { "Ctrl+A" }),
                "written while B waited"
            );
            Assert.That(Saved("b.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+B" }), "the shortcut B saved");
        });
    }

    // A save can run on the UI thread, so it waits for the lock only so long.
    [Test]
    public void A_save_goes_on_without_the_lock_when_another_holds_it_for_too_long()
    {
        ContextCommandSettingsStore store = Open();
        TimeSpan waited;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            long started = Stopwatch.GetTimestamp();
            store.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
            waited = Stopwatch.GetElapsedTime(started);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Saved("a.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+A" }));
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(500)), "it waits for the lock first");
            Assert.That(waited, Is.LessThan(TimeSpan.FromSeconds(10)), "but not for as long as the lock is held");
        });
    }

    [Test]
    public void A_save_goes_on_without_the_lock_when_the_lock_file_cannot_be_created()
    {
        ContextCommandSettingsStore store = Open();
        // A directory in the way keeps the lock file from being opened, as a folder that cannot be written does.
        Directory.CreateDirectory(FilePath + ".lock");

        store.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);

        Assert.That(Saved("a.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+A" }));
    }

    // A store that was given its JSON did not read the file, so it has nothing to tell another instance's shortcuts
    // by and writes what it holds.
    [Test]
    public void A_store_that_was_given_its_JSON_writes_all_it_holds_over_the_file()
    {
        string path = Path.Combine(Helper.AppRoot, "keymap.json");
        byte[]? original = File.Exists(path) ? File.ReadAllBytes(path) : null;
        try
        {
            File.WriteAllText(
                path,
                new JsonObject
                {
                    ["Windows"] = new JsonObject { ["other.command"] = new JsonArray("Ctrl+O") },
                }.ToJsonString()
            );
            var store = new ContextCommandSettingsStore([], persist: true);

            store.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);

            var saved = new ContextCommandSettingsStore(path);
            Assert.Multiple(() =>
            {
                Assert.That(saved.Contains("a.command", OSPlatform.Windows), Is.True);
                Assert.That(saved.Contains("other.command", OSPlatform.Windows), Is.False);
            });
        }
        finally
        {
            if (original is null)
                File.Delete(path);
            else
                File.WriteAllBytes(path, original);
        }
    }

    // A reset of a command must also reach the gesture an older file keeps under the command's legacy key, or the
    // next start would move that gesture to the command and undo the reset.
    [Test]
    public void The_legacy_keys_the_file_has_by_then_move_to_the_ids_before_the_edit()
    {
        Open().Save("timeline.delete", Keys("Ctrl+D"), OSPlatform.Windows);
        ContextCommandSettingsStore store = Open();
        File.WriteAllText(
            FilePath,
            new JsonObject
            {
                ["Windows"] = new JsonObject
                {
                    [LegacyDelete] = new JsonArray("Shift+Delete"),
                    [RemovedExclude] = "Shift+X",
                    ["b.command"] = new JsonArray("Ctrl+B"),
                },
            }.ToJsonString()
        );

        bool cleared = store.Clear("timeline.delete", OSPlatform.Windows);

        Assert.Multiple(() =>
        {
            Assert.That(cleared, Is.True);
            Assert.That(Open().Contains("timeline.delete", OSPlatform.Windows), Is.False);
            Assert.That(File.ReadAllText(FilePath), Does.Not.Contain(LegacyDelete).And.Not.Contain(RemovedExclude));
            Assert.That(Saved("b.command", OSPlatform.Windows), Is.EqualTo(new[] { "Ctrl+B" }));
        });
    }

    [Test]
    public void A_file_from_before_command_ids_is_saved_with_the_ids_when_it_is_read()
    {
        File.WriteAllText(
            FilePath,
            new JsonObject
            {
                ["Windows"] = new JsonObject
                {
                    [LegacyDelete] = new JsonArray("Shift+Delete"),
                    [RemovedExclude] = "Shift+X",
                },
                ["FREEBSD"] = new JsonObject { ["a.command"] = new JsonArray("Ctrl+F") },
            }.ToJsonString()
        );

        _ = Open();

        Assert.That(
            JsonNode.Parse(File.ReadAllText(FilePath))!.ToJsonString(),
            Is.EqualTo(
                new JsonObject
                {
                    ["Windows"] = new JsonObject { ["timeline.delete"] = new JsonArray("Shift+Delete") },
                    ["FREEBSD"] = new JsonObject { ["a.command"] = new JsonArray("Ctrl+F") },
                }.ToJsonString()
            )
        );
    }

    // Settings sync replaces the synced platforms' shortcuts. Whatever else the file holds by then is not its to
    // replace.
    [Test]
    public void Replacing_the_synced_shortcuts_keeps_what_else_the_file_has_by_then()
    {
        ContextCommandSettingsStore a = Open();
        ContextCommandSettingsStore b = Open();
        a.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        a.Save("a.command", Keys("Ctrl+F"), OSPlatform.FreeBSD);
        int edits = 0;
        b.OverridesChanged += (_, _) => edits++;

        b.ReplaceSyncedOverrides(
            new Dictionary<string, JsonArray>
            {
                [ContextCommandSettingsStore.SyncKey(OSPlatform.Linux, "b.command")] = new JsonArray("Ctrl+L"),
            }
        );

        JsonObject file = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(
                file.Select(pair => pair.Key),
                Is.EqualTo(new[] { OSPlatform.FreeBSD.ToString(), OSPlatform.Linux.ToString() })
            );
            Assert.That(
                JsonNode.DeepEquals(
                    file[OSPlatform.FreeBSD.ToString()],
                    new JsonObject { ["a.command"] = new JsonArray("Ctrl+F") }
                ),
                Is.True
            );
            Assert.That(Saved("b.command", OSPlatform.Linux), Is.EqualTo(new[] { "Ctrl+L" }));
            Assert.That(
                b.GetSyncedOverrides().Keys,
                Is.EqualTo(new[] { ContextCommandSettingsStore.SyncKey(OSPlatform.Linux, "b.command") })
            );
            Assert.That(edits, Is.Zero);
        });
    }

    [Test]
    public void A_write_that_fails_puts_back_what_a_reset_or_a_replacement_changed()
    {
        ContextCommandSettingsStore store = Open();
        store.Save("a.command", Keys("Ctrl+A"), OSPlatform.Windows);
        // A folder in the file's place makes every write fail.
        File.Delete(FilePath);
        Directory.CreateDirectory(FilePath);

        Assert.Multiple(() =>
        {
            Assert.That(() => store.Clear("a.command", OSPlatform.Windows), Throws.Exception);
            Assert.That(() => store.ReplaceSyncedOverrides(new Dictionary<string, JsonArray>()), Throws.Exception);
            Assert.That(
                store.GetSyncedOverrides().Keys,
                Is.EqualTo(new[] { ContextCommandSettingsStore.SyncKey(OSPlatform.Windows, "a.command") })
            );
        });
    }

    // With no other writer the file holds what the store does, and an edit of it must give the bytes that writing
    // the store's own content gives. The second store finds no file at each save, so it writes its content whole.
    [Test]
    public void With_no_other_writer_a_save_writes_the_bytes_of_the_stores_own_content()
    {
        string wholePath = Path.Combine(_directory, "whole", "keymap.json");
        Directory.CreateDirectory(Path.GetDirectoryName(wholePath)!);
        string seed = new JsonObject
        {
            ["windows"] = new JsonObject { ["a.command"] = "F1", [LegacyDelete] = "Shift+Delete" },
            ["FREEBSD"] = new JsonObject { ["a.command"] = new JsonArray("Ctrl+F") },
        }.ToJsonString();
        File.WriteAllText(FilePath, seed);
        File.WriteAllText(wholePath, seed);
        var merged = new ContextCommandSettingsStore(FilePath);
        var whole = new ContextCommandSettingsStore(wholePath);
        Action<ContextCommandSettingsStore>[] edits =
        [
            store => store.Save("a.command", Keys("Ctrl+A", null), OSPlatform.Windows),
            store => store.Save("b.command", Keys("Cmd+B"), OSPlatform.OSX),
            store => store.Save("a.command", Keys("Ctrl+Shift+A"), OSPlatform.Windows),
            store => store.Save("timeline.delete", Keys("Ctrl+D"), OSPlatform.Windows),
            store => store.Clear("a.command", OSPlatform.Windows),
            store =>
                store.ReplaceSyncedOverrides(
                    new Dictionary<string, JsonArray>
                    {
                        [ContextCommandSettingsStore.SyncKey(OSPlatform.Linux, "c.command")] = new JsonArray("Ctrl+L"),
                        [ContextCommandSettingsStore.SyncKey(OSPlatform.Windows, "b.command")] = new JsonArray(
                            "Ctrl+B",
                            null
                        ),
                    }
                ),
            store => store.Save("a.command", Keys("Ctrl+A"), OSPlatform.Linux),
            store => store.Clear("b.command", OSPlatform.Windows),
        ];

        Assert.That(File.ReadAllBytes(FilePath), Is.EqualTo(File.ReadAllBytes(wholePath)), "after the read");
        for (int i = 0; i < edits.Length; i++)
        {
            edits[i](merged);
            File.Delete(wholePath);
            edits[i](whole);

            Assert.That(File.ReadAllText(FilePath), Is.EqualTo(File.ReadAllText(wholePath)), $"after edit {i}");
        }
    }

    private ContextCommandSettingsStore Open() => new(FilePath);

    private static KeyGesture?[] Keys(params string?[] gestures) =>
        [.. gestures.Select(gesture => gesture is null ? null : KeyGesture.Parse(gesture))];

    // The gestures a store that starts now reads for the command, or null when the file has none for it.
    private string?[]? Saved(string command, OSPlatform platform)
    {
        foreach ((OSPlatform saved, IReadOnlyList<KeyGesture?> gestures) in Open().Restore(command))
        {
            if (saved == platform)
                return [.. gestures.Select(gesture => gesture?.ToString())];
        }

        return null;
    }
}
