using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// The "dock-layouts" document (#5191) end to end against the in-memory server: the dock layout presets, keyed by name
// as the store compares names.
[TestFixture]
public sealed class SettingsSyncDockLayoutsTests
{
    private const string Account = "user-1";
    private const string DockLayouts = SettingsSyncDockLayoutsDocument.DocumentName;

    private readonly List<LayoutProcess> _processes = [];
    private readonly List<string> _homes = [];
    private FakeSettingsSyncServer _server = null!;

    [SetUp]
    public void SetUp() => _server = new FakeSettingsSyncServer();

    [TearDown]
    public void TearDown()
    {
        foreach (LayoutProcess process in _processes)
            process.Dispose();

        _processes.Clear();
        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }

        _homes.Clear();
    }

    [Test]
    public async Task Turning_sync_on_uploads_each_preset_under_its_name_as_the_store_compares_names()
    {
        LayoutProcess process = Launch(NewHome(), "PC-1");
        process.Layouts.Save("  Editing ", Layout("editing"));
        process.Layouts.Save("Color grading", Layout("grading"));

        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        JsonObject cloud = CloudPresets();
        Assert.Multiple(() =>
        {
            Assert.That(
                cloud.Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "preset/EDITING", "preset/COLOR GRADING" })
            );
            Assert.That(cloud["preset/EDITING"]!["Name"]!.GetValue<string>(), Is.EqualTo("Editing"));
            Assert.That(JsonNode.DeepEquals(cloud["preset/EDITING"]!["Layout"], Layout("editing")), Is.True);
            Assert.That(
                _server.Read(Account, DockLayouts)!.Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "schema", "presets" })
            );
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // The key behavior: what is done to a preset on one environment is done to it on the others.
    [Test]
    public async Task A_saved_a_renamed_and_a_removed_preset_travel()
    {
        LayoutProcess first = Launch(NewHome(), "PC-1");
        first.Layouts.Save("Editing", Layout("editing"));
        first.Layouts.Save("Grading", Layout("grading"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        LayoutProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        Assert.That(second.Names, Is.EqualTo(new[] { "Editing", "Grading" }));

        first.Layouts.Save("Audio", Layout("audio"));
        first.Layouts.Save("editing", Layout("editing-2"));
        first.Layouts.Rename(first.Layouts.Find("Editing")!, "Rough cut");
        first.Layouts.Remove(first.Layouts.Find("Grading")!);
        Assert.That(
            first.Outbox.Select(entry => (entry.Key, entry.Removed)),
            Is.EquivalentTo(
                new[]
                {
                    ("preset/AUDIO", false),
                    ("preset/EDITING", true),
                    ("preset/ROUGH CUT", false),
                    ("preset/GRADING", true),
                }
            )
        );
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                CloudPresets().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "preset/AUDIO", "preset/ROUGH CUT" })
            );
            Assert.That(second.Names, Is.EquivalentTo(new[] { "Rough cut", "Audio" }));
            Assert.That(
                JsonNode.DeepEquals(second.Layouts.Find("rough cut")!.Layout, Layout("editing-2")),
                Is.True,
                "A save under an existing name replaces that preset's layout."
            );
            Assert.That(JsonNode.DeepEquals(second.Layouts.Find("Audio")!.Layout, Layout("audio")), Is.True);
            // Saved: a process starting now reads them from the file.
            Assert.That(
                second.Reopen().Items.Select(item => item.Name.Value),
                Is.EquivalentTo(new[] { "Rough cut", "Audio" })
            );
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    // A rename that only changes the case is the same preset to the store, so it is one key with a new name.
    [Test]
    public async Task A_rename_that_only_changes_the_case_keeps_the_key()
    {
        LayoutProcess first = Launch(NewHome(), "PC-1");
        first.Layouts.Save("Editing", Layout("editing"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        LayoutProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        first.Layouts.Rename(first.Layouts.Items[0], "EDITING");
        Assert.That(
            first.Outbox.Select(entry => (entry.Key, entry.Removed)),
            Is.EqualTo(new[] { ("preset/EDITING", false) })
        );
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudPresets().Select(pair => pair.Key), Is.EqualTo(new[] { "preset/EDITING" }));
            Assert.That(second.Names, Is.EqualTo(new[] { "EDITING" }));
        });
    }

    // CollectionChanged is what an open layout menu rebuilds on.
    [Test]
    public async Task An_apply_changes_the_list_saves_the_file_and_is_not_recorded()
    {
        LayoutProcess first = Launch(NewHome(), "PC-1");
        first.Layouts.Save("Editing", Layout("editing"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        LayoutProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        DockLayoutPresetItem untouched = second.Layouts.Items[0];
        int changes = 0;
        second.Layouts.Items.CollectionChanged += (_, _) => changes++;

        first.Layouts.Save("Grading", Layout("grading"));
        await first.SyncAsync();
        int puts = Puts();
        await second.SyncAsync();
        // Read before the next cycle, which would send a recorded apply and leave the outbox empty again.
        IReadOnlyList<SettingsSyncOutboxEntry> recorded = second.Outbox;
        // The same presets again change nothing.
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Names, Is.EqualTo(new[] { "Editing", "Grading" }));
            Assert.That(
                second.Layouts.Items[0],
                Is.SameAs(untouched),
                "A preset that did not change stays the same object."
            );
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(
                second.Reopen().Items.Select(item => item.Name.Value),
                Is.EqualTo(new[] { "Editing", "Grading" })
            );
            Assert.That(recorded, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(Puts(), Is.EqualTo(puts));
        });
    }

    // The cycle applies the presets it pushed. One saved during the push is in the outbox, so it stays as it is here,
    // and the next cycle sends it.
    [Test]
    public async Task A_preset_saved_while_a_push_is_in_flight_survives_the_apply()
    {
        LayoutProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        bool edited = false;
        _server.BeforePut = (_, name) =>
        {
            if (name == DockLayouts && !edited)
            {
                edited = true;
                process.Layouts.Save("Grading", Layout("grading"));
            }

            return Task.CompletedTask;
        };

        process.Layouts.Save("Editing", Layout("editing"));
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudPresets().Select(pair => pair.Key), Is.EqualTo(new[] { "preset/EDITING" }));
            Assert.That(process.Names, Is.EqualTo(new[] { "Editing", "Grading" }));
            Assert.That(process.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "preset/GRADING" }));
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                CloudPresets().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "preset/EDITING", "preset/GRADING" })
            );
            Assert.That(process.Names, Is.EqualTo(new[] { "Editing", "Grading" }));
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // Presets merge by key, so edits of different presets on two environments do not overwrite each other.
    [Test]
    public async Task Edits_of_different_presets_on_two_environments_merge()
    {
        LayoutProcess first = Launch(NewHome(), "PC-1");
        first.Layouts.Save("Editing", Layout("editing"));
        first.Layouts.Save("Grading", Layout("grading"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        LayoutProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        first.Layouts.Save("Editing", Layout("editing-wide"));
        second.Layouts.Remove(second.Layouts.Find("Grading")!);
        second.Layouts.Save("Audio", Layout("audio"));
        await first.SyncAsync();
        await second.SyncAsync();
        await first.SyncAsync();

        foreach (LayoutProcess process in new[] { first, second })
        {
            Assert.Multiple(() =>
            {
                Assert.That(process.Names, Is.EquivalentTo(new[] { "Editing", "Audio" }));
                Assert.That(
                    JsonNode.DeepEquals(process.Layouts.Find("Editing")!.Layout, Layout("editing-wide")),
                    Is.True
                );
                Assert.That(process.Outbox, Is.Empty);
            });
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Turning_sync_on_unions_the_presets_and_the_choice_settles_a_name_both_have(bool replaceCloud)
    {
        SettingsSyncEnableChoice choice = replaceCloud
            ? SettingsSyncEnableChoice.ReplaceCloud
            : SettingsSyncEnableChoice.UseCloud;
        LayoutProcess first = Launch(NewHome(), "PC-1");
        first.Layouts.Save("Editing", Layout("first"));
        first.Layouts.Save("Grading", Layout("grading"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        LayoutProcess second = Launch(NewHome(), "PC-2");
        // The same name to the store, whatever the case.
        second.Layouts.Save("editing", Layout("second"));
        second.Layouts.Save("Audio", Layout("audio"));
        await second.Service.EnableAsync(choice);
        await first.SyncAsync();

        string name = replaceCloud ? "editing" : "Editing";
        JsonObject layout = Layout(replaceCloud ? "second" : "first");
        foreach (LayoutProcess process in new[] { first, second })
        {
            Assert.Multiple(() =>
            {
                Assert.That(process.Names, Is.EquivalentTo(new[] { name, "Grading", "Audio" }));
                Assert.That(JsonNode.DeepEquals(process.Layouts.Find("Editing")!.Layout, layout), Is.True);
                Assert.That(process.Outbox, Is.Empty);
            });
        }

        Assert.That(
            CloudPresets().Select(pair => pair.Key),
            Is.EquivalentTo(new[] { "preset/EDITING", "preset/GRADING", "preset/AUDIO" })
        );
    }

    // The store puts an edit back when its file cannot be written, and such an edit must not reach the others.
    [Test]
    public async Task An_edit_that_could_not_be_written_is_not_recorded()
    {
        LayoutProcess process = Launch(NewHome(), "PC-1");
        process.Layouts.Save("Editing", Layout("editing"));
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        // A directory in the file's place makes every write fail.
        File.Delete(process.LayoutsPath);
        Directory.CreateDirectory(process.LayoutsPath);
        DockLayoutPresetItem editing = process.Layouts.Items[0];

        Assert.Multiple(() =>
        {
            Assert.That(process.Layouts.Save("Grading", Layout("grading")), Is.Null);
            Assert.That(process.Layouts.Save("Editing", Layout("other")), Is.Null);
            Assert.That(process.Layouts.Rename(editing, "Rough cut"), Is.False);
            Assert.That(process.Layouts.Remove(editing), Is.False);
            Assert.That(process.Names, Is.EqualTo(new[] { "Editing" }));
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // A floating window's position and size belong to the layout, and a tab of an extension that is not installed here
    // is skipped when the layout is applied, not when it is stored.
    [Test]
    public async Task A_layout_travels_whole()
    {
        var layout = new JsonObject
        {
            ["_dockVersion"] = 3,
            ["DockLayout"] = new JsonObject
            {
                ["$type"] = "root",
                ["proportion"] = 0.25,
                ["tools"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = "tool",
                        ["extension"] = new JsonObject { ["$type"] = "[Not.Installed]Not.Installed:SomeTabExtension" },
                    }
                ),
                ["windows"] = new JsonArray(
                    new JsonObject
                    {
                        ["x"] = -1920,
                        ["y"] = 140.5,
                        ["width"] = 640,
                        ["height"] = 480,
                        ["topmost"] = true,
                    }
                ),
            },
        };
        LayoutProcess first = Launch(NewHome(), "PC-1");
        first.Layouts.Save("Two monitors", layout);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        LayoutProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(SettingsSyncJson.DeepEquals(second.Layouts.Find("Two monitors")!.Layout, layout), Is.True);
            Assert.That(SettingsSyncJson.DeepEquals(second.Reopen().Find("Two monitors")!.Layout, layout), Is.True);
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    // A home that turned sync on before this document existed has no state for it. It is then off like any category
    // that was not turned on: nothing is recorded, read or written for it until the user turns it on.
    [Test]
    public async Task On_a_home_where_sync_is_already_on_the_document_starts_off()
    {
        string home = NewHome();
        using (var before = new SettingsSyncTestProcess(_server, home, "PC-1"))
        {
            before.SignIn(Account);
            await before.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        }

        LayoutProcess process = Launch(home, "PC-1");
        process.Layouts.Save("Editing", Layout("editing"));
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Service.Documents, Does.Contain(DockLayouts));
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(process.Status.EnabledDocuments, Is.EquivalentTo(new[] { "settings", "keymap" }));
            Assert.That(process.Outbox, Is.Empty);
            Assert.That(_server.Requests, Has.None.Contains(DockLayouts));
            Assert.That(_server.Read(Account, DockLayouts), Is.Null);
            Assert.That(process.Names, Is.EqualTo(new[] { "Editing" }));
        });

        await process.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, [DockLayouts]);

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.EnabledDocuments, Is.EquivalentTo(new[] { "settings", "keymap", DockLayouts }));
            Assert.That(CloudPresets().Select(pair => pair.Key), Is.EqualTo(new[] { "preset/EDITING" }));
        });
    }

    [Test]
    public async Task A_preset_this_build_cannot_read_stays_in_the_cloud_and_changes_nothing_here()
    {
        LayoutProcess process = Launch(NewHome(), "PC-1");
        process.Layouts.Save("Editing", Layout("editing"));
        process.Layouts.Save("Grading", Layout("grading"));
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _server.Update(Account, DockLayouts, content =>
        {
            JsonObject presets = content["presets"]!.AsObject();
            // No layout, a name that is not the key's, and a kind of key a newer build may add.
            presets["preset/EDITING"] = new JsonObject { ["Name"] = "Editing" };
            presets["preset/WIDE"] = new JsonObject { ["Name"] = "Narrow", ["Layout"] = Layout("wide") };
            presets["folder/work"] = new JsonObject { ["Name"] = "Work" };
        });

        await process.SyncAsync();
        process.Layouts.Save("Audio", Layout("audio"));
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Names, Is.EqualTo(new[] { "Editing", "Grading", "Audio" }));
            Assert.That(JsonNode.DeepEquals(process.Layouts.Find("Editing")!.Layout, Layout("editing")), Is.True);
            Assert.That(
                CloudPresets().Select(pair => pair.Key),
                Is.EquivalentTo(
                    new[] { "preset/EDITING", "preset/GRADING", "preset/AUDIO", "preset/WIDE", "folder/work" }
                )
            );
            Assert.That(CloudPresets()["preset/EDITING"]!.AsObject().ContainsKey("Layout"), Is.False);
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // Turned on without the presets of this environment, the next cycle would take them for removed on another
    // environment and remove them from the file once it can be read again.
    [Test]
    public void Turning_sync_on_fails_while_the_store_cannot_be_read()
    {
        string home = NewHome();
        Directory.CreateDirectory(home);
        string path = Path.Combine(home, "dock-layout-presets.json");
        new DockLayoutPresetService(path).Save("Editing", Layout("editing"));

        LayoutProcess process;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            process = Launch(home, "PC-1");
        }

        Assert.That(process.Layouts.IsRestored, Is.False);
        Assert.ThrowsAsync<SettingsSyncException>(() =>
            process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud)
        );

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
            Assert.That(_server.Read(Account, DockLayouts), Is.Null);
            Assert.That(process.Reopen().Items.Select(item => item.Name.Value), Is.EqualTo(new[] { "Editing" }));
        });
    }

    // A store that could not be read is not written either, so a sync has nothing to change in it: the presets this
    // process knows stay as they are, and a list showing them does not change and change back.
    [Test]
    public async Task A_sync_leaves_a_store_that_could_not_be_read_alone()
    {
        string home = NewHome();
        LayoutProcess first = Launch(home, "PC-1");
        first.Layouts.Save("Editing", Layout("editing"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        first.Dispose();
        _server.Update(Account, DockLayouts, content =>
            content["presets"]!["preset/GRADING"] = new JsonObject
            {
                ["Name"] = "Grading",
                ["Layout"] = Layout("grading"),
            }
        );

        LayoutProcess unread;
        using (new FileStream(first.LayoutsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            unread = Launch(home, "PC-1");
        }

        int changes = 0;
        unread.Layouts.Items.CollectionChanged += (_, _) => changes++;
        await unread.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(unread.Layouts.IsRestored, Is.False);
            Assert.That(unread.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(changes, Is.Zero);
            Assert.That(unread.Names, Is.Empty);
            Assert.That(unread.Reopen().Items.Select(item => item.Name.Value), Is.EqualTo(new[] { "Editing" }));
            Assert.That(
                CloudPresets().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "preset/EDITING", "preset/GRADING" })
            );
        });
    }

    private static JsonObject Layout(string id) =>
        new()
        {
            ["DockLayout"] = new JsonObject { ["$type"] = "root", ["id"] = id },
        };

    private string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        return home;
    }

    private LayoutProcess Launch(string home, string machineName)
    {
        var process = new LayoutProcess(_server, home, machineName);
        _processes.Add(process);
        process.Process.SignIn(Account);
        return process;
    }

    private JsonObject CloudPresets() => _server.Read(Account, DockLayouts)!["presets"]!.AsObject();

    private int Puts() => _server.Requests.Count(request => request == $"PUT {DockLayouts}");

    // A test process that also syncs the dock layout presets: its own store on the home's presets file. Two of them on
    // two homes are two environments.
    private sealed class LayoutProcess : IDisposable
    {
        public LayoutProcess(FakeSettingsSyncServer server, string home, string machineName)
        {
            LayoutsPath = Path.Combine(home, "dock-layout-presets.json");
            Layouts = new DockLayoutPresetService(LayoutsPath);
            Process = new SettingsSyncTestProcess(
                server,
                home,
                machineName,
                additionalDocuments: [new SettingsSyncDockLayoutsDocument(Layouts)]
            );
        }

        public SettingsSyncTestProcess Process { get; }

        public string LayoutsPath { get; }

        public DockLayoutPresetService Layouts { get; }

        public SettingsSyncService Service => Process.Service;

        public SettingsSyncStatus Status => Process.Status;

        public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Process.Outbox;

        public string[] Names => [.. Layouts.Items.Select(item => item.Name.Value)];

        public Task SyncAsync() => Process.SyncAsync();

        // The presets file as a process starting now reads it.
        public DockLayoutPresetService Reopen() => new(LayoutsPath);

        public void Dispose() => Process.Dispose();
    }
}
