using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;

namespace Beutl.HeadlessUITests;

// The "output-presets" document (#5191) end to end against the in-memory server: the presets the user made, keyed by
// name. Every home starts with a platform preset in its file, so that no start makes the presets a new home gets.
[TestFixture]
public sealed partial class SettingsSyncOutputPresetsTests
{
    private const string Account = "user-1";
    private const string OutputPresets = SettingsSyncOutputPresetsDocument.DocumentName;
    private const string PlatformKey = "Platform.YouTube_1080p60";

    // The output of an extension that is not installed on the PCs of these tests.
    private const string NotInstalled = "[Not.Installed]Not.Installed:FancyOutputExtension";

    private static readonly string s_sceneOutput = TypeFormat.ToString(typeof(SceneOutputExtension));

    private readonly List<PresetProcess> _processes = [];
    private FakeSettingsSyncServer _server = null!;

    [SetUp]
    public void SetUp() => _server = new FakeSettingsSyncServer();

    [TearDown]
    public void TearDown()
    {
        foreach (PresetProcess process in _processes)
            process.Dispose();

        _processes.Clear();
    }

    // The key behavior of what goes up: the user's presets only, and nothing that names this PC's folders.
    [Test]
    public async Task Turning_sync_on_uploads_the_users_presets_without_platform_presets_and_destination_files()
    {
        PresetProcess process = Launch(
            "PC-1",
            Entry("Web", "web", destinationFile: @"C:\Users\me\Videos\web.mp4"),
            Entry("Web", "web-again"),
            Entry("Fancy", "fancy", extension: NotInstalled)
        );

        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        JsonObject cloud = CloudPresets();
        string text = _server.Read(Account, OutputPresets)!.ToJsonString();
        Assert.Multiple(() =>
        {
            Assert.That(cloud.Select(pair => pair.Key), Is.EquivalentTo(new[] { "preset/Web", "preset/Fancy" }));
            Assert.That(
                cloud["preset/Web"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "Extension", "Json" })
            );
            Assert.That(cloud["preset/Web"]!["Extension"]!.GetValue<string>(), Is.EqualTo(s_sceneOutput));
            Assert.That(
                cloud["preset/Web"]!["Json"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "Name", "Marker" })
            );
            Assert.That(
                cloud["preset/Web"]!["Json"]!["Marker"]!.GetValue<string>(),
                Is.EqualTo("web"),
                "Of two presets with one name the first is the synced one."
            );
            Assert.That(cloud["preset/Fancy"]!["Extension"]!.GetValue<string>(), Is.EqualTo(NotInstalled));
            Assert.That(text, Does.Not.Contain("DestinationFile").And.Not.Contain("Videos"));
            Assert.That(text, Does.Not.Contain("PresetKey").And.Not.Contain(PlatformKey).And.Not.Contain("platform"));
            // Nothing here changed: the destination file stays in this PC's file.
            Assert.That(
                process.FileEntries()[1]!["Json"]!["DestinationFile"]!.GetValue<string>(),
                Is.EqualTo(@"C:\Users\me\Videos\web.mp4")
            );
            Assert.That(
                process.UserEntries(),
                Is.EqualTo(new[] { ("Web", "web"), ("Web", "web-again"), ("Fancy", "fancy") })
            );
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // Only a PresetKey that is text makes a platform preset, as the load reads it. Any other is one of the user's, and
    // goes up without the key, which no environment would take.
    [Test]
    public async Task A_preset_with_a_preset_key_that_is_no_text_is_the_users_and_syncs()
    {
        JsonObject entry = Entry("Web", "web");
        entry["PresetKey"] = null;
        PresetProcess first = Launch("PC-1", loaded: false, entry);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PresetProcess second = Launch("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            Assert.That(
                CloudPresets()["preset/Web"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "Extension", "Json" })
            );
            Assert.That(second.UserPresets, Is.EqualTo(new[] { ("Web", "web") }));
        });
    }

    // The key behavior: what the view does to a preset on one environment is done to it on the others. The view
    // changes Items and then saves.
    [Test]
    public async Task An_added_a_renamed_and_a_removed_preset_travel()
    {
        PresetProcess first = Launch("PC-1", Entry("Web", "web"), Entry("Archive", "archive"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PresetProcess second = Launch("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        Assert.That(second.UserPresets, Is.EqualTo(new[] { ("Web", "web"), ("Archive", "archive") }));

        first.Add("Mobile", "mobile");
        first.Rename(first.Find("Web"), "Web 1080p");
        first.Remove(first.Find("Archive"));
        Assert.That(
            first.Outbox.Select(entry => (entry.Key, entry.Removed)),
            Is.EquivalentTo(
                new[]
                {
                    ("preset/Mobile", false),
                    ("preset/Web", true),
                    ("preset/Web 1080p", false),
                    ("preset/Archive", true),
                }
            )
        );
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                CloudPresets().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "preset/Mobile", "preset/Web 1080p" })
            );
            Assert.That(second.UserPresets, Is.EquivalentTo(new[] { ("Web 1080p", "web"), ("Mobile", "mobile") }));
            // Saved: a process starting now reads them from the file.
            Assert.That(second.UserEntries(), Is.EquivalentTo(new[] { ("Web 1080p", "web"), ("Mobile", "mobile") }));
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(second.PlatformPresets, Is.EqualTo(new[] { "platform-PC-2" }));
        });
    }

    // CollectionChanged is what an open preset list rebuilds on.
    [Test]
    public async Task An_apply_changes_the_list_saves_the_file_and_is_not_recorded()
    {
        PresetProcess first = Launch("PC-1", Entry("Web", "web"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PresetProcess second = Launch("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        OutputPresetItem untouched = second.Find("Web");
        int changes = 0;
        second.Presets.Items.CollectionChanged += (_, _) => changes++;

        first.Add("Mobile", "mobile");
        await first.SyncAsync();
        int puts = Puts();
        await second.SyncAsync();
        // Read before the next cycle, which would send a recorded apply and leave the outbox empty again.
        IReadOnlyList<SettingsSyncOutboxEntry> recorded = second.Outbox;
        // The same presets again change nothing.
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.UserPresets, Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile") }));
            Assert.That(
                second.Find("Web"),
                Is.SameAs(untouched),
                "A preset that did not change stays the same object."
            );
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(second.UserEntries(), Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile") }));
            Assert.That(recorded, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(Puts(), Is.EqualTo(puts));
        });
    }

    // The cycle applies the presets it pushed. One added during the push is in the outbox, so it stays as it is here,
    // and the next cycle sends it.
    [Test]
    public async Task A_preset_added_while_a_push_is_in_flight_survives_the_apply()
    {
        PresetProcess process = Launch("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        bool edited = false;
        _server.BeforePut = (_, name) =>
        {
            if (name == OutputPresets && !edited)
            {
                edited = true;
                process.Add("Mobile", "mobile");
            }

            return Task.CompletedTask;
        };

        process.Add("Web", "web");
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudPresets().Select(pair => pair.Key), Is.EqualTo(new[] { "preset/Web" }));
            Assert.That(process.UserPresets, Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile") }));
            Assert.That(process.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "preset/Mobile" }));
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                CloudPresets().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "preset/Web", "preset/Mobile" })
            );
            Assert.That(process.UserPresets, Is.EqualTo(new[] { ("Web", "web"), ("Mobile", "mobile") }));
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Turning_sync_on_unions_the_presets_and_the_choice_settles_a_name_both_have(bool replaceCloud)
    {
        SettingsSyncEnableChoice choice = replaceCloud
            ? SettingsSyncEnableChoice.ReplaceCloud
            : SettingsSyncEnableChoice.UseCloud;
        PresetProcess first = Launch("PC-1", Entry("Web", "first"), Entry("Archive", "archive"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        // Names are compared as they are: "web" is another preset than "Web".
        PresetProcess second = Launch("PC-2", Entry("Web", "second"), Entry("web", "lower"), Entry("Mobile", "mobile"));
        await second.Service.EnableAsync(choice);
        await first.SyncAsync();

        string web = replaceCloud ? "second" : "first";
        foreach (PresetProcess process in new[] { first, second })
        {
            Assert.Multiple(() =>
            {
                Assert.That(
                    process.UserPresets,
                    Is.EquivalentTo(
                        new[] { ("Web", web), ("Archive", "archive"), ("web", "lower"), ("Mobile", "mobile") }
                    )
                );
                Assert.That(process.Outbox, Is.Empty);
            });
        }
    }

    // A destination file is a path of the PC a preset was made on. It is not in a preset that arrives, and a preset
    // here keeps its own when a synced value replaces the rest.
    [Test]
    public async Task A_preset_here_keeps_its_destination_file_and_a_preset_that_arrives_has_none()
    {
        PresetProcess first = Launch("PC-1", Entry("Web", "first", destinationFile: @"C:\first\web.mp4"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PresetProcess second = Launch("PC-2", Entry("Web", "second", destinationFile: "/home/me/web.mp4"));
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        first.Add("Mobile", "mobile", destinationFile: @"C:\first\mobile.mp4");
        await first.SyncAsync();
        await second.SyncAsync();
        OutputPresetItem web = second.Find("Web");
        // The other PC's destination file is no difference: the next cycle leaves the preset as it is.
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.UserPresets, Is.EqualTo(new[] { ("Web", "first"), ("Mobile", "mobile") }));
            Assert.That(web.Json["DestinationFile"]!.GetValue<string>(), Is.EqualTo("/home/me/web.mp4"));
            Assert.That(second.Find("Web"), Is.SameAs(web));
            Assert.That(second.Find("Mobile").Json.ContainsKey("DestinationFile"), Is.False);
            Assert.That(
                first.Find("Mobile").Json["DestinationFile"]!.GetValue<string>(),
                Is.EqualTo(@"C:\first\mobile.mp4")
            );
            Assert.That(_server.Read(Account, OutputPresets)!.ToJsonString(), Does.Not.Contain("DestinationFile"));
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    // Names are not unique in this store, as after "Convert to preset" twice. The first preset of a name is the synced
    // one. A later one stays as it is until it becomes the first, which makes it the synced one.
    [Test]
    public async Task Of_several_presets_with_one_name_the_first_syncs_and_the_others_stay()
    {
        PresetProcess first = Launch("PC-1", Entry("Web", "one"), Entry("Web", "two"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PresetProcess second = Launch("PC-2", Entry("Web", "here"), Entry("Web", "local"));
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            Assert.That(CloudPresets()["preset/Web"]!["Json"]!["Marker"]!.GetValue<string>(), Is.EqualTo("one"));
            Assert.That(first.UserPresets, Is.EqualTo(new[] { ("Web", "one"), ("Web", "two") }));
            Assert.That(second.UserPresets, Is.EqualTo(new[] { ("Web", "one"), ("Web", "local") }));
        });

        // Renaming the first makes the second the first of its name.
        first.Rename(first.Presets.Items.First(item => Marker(item) == "one"), "Mobile");
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudPresets()["preset/Web"]!["Json"]!["Marker"]!.GetValue<string>(), Is.EqualTo("two"));
            Assert.That(CloudPresets()["preset/Mobile"]!["Json"]!["Marker"]!.GetValue<string>(), Is.EqualTo("one"));
            Assert.That(second.UserPresets, Is.EqualTo(new[] { ("Web", "two"), ("Web", "local"), ("Mobile", "one") }));
        });

        // Removing the synced one elsewhere removes the first here. The one left is now the first, and goes up
        // rather than being taken for removed by the next cycle.
        first.Remove(first.Find("Web"));
        await first.SyncAsync();
        await second.SyncAsync();
        Assert.Multiple(() =>
        {
            Assert.That(second.UserPresets, Is.EqualTo(new[] { ("Web", "local"), ("Mobile", "one") }));
            Assert.That(
                second.Outbox.Select(entry => (entry.Key, entry.Removed)),
                Is.EqualTo(new[] { ("preset/Web", false) })
            );
        });

        await second.SyncAsync();
        await first.SyncAsync();

        foreach (PresetProcess process in new[] { first, second })
        {
            Assert.Multiple(() =>
            {
                Assert.That(process.UserPresets, Is.EquivalentTo(new[] { ("Web", "local"), ("Mobile", "one") }));
                Assert.That(process.Outbox, Is.Empty);
            });
        }
    }

    // The key behavior of a preset this PC cannot load: it is no preset in the list, but it stays where it is in the
    // file through a save here, goes up from here, and comes down to another PC that cannot load it either.
    [Test]
    public async Task A_preset_of_an_extension_that_is_not_installed_stays_in_the_file_and_in_the_cloud()
    {
        PresetProcess first = Launch(
            "PC-1",
            Entry("Fancy", "fancy", destinationFile: @"C:\first\fancy.mov", extension: NotInstalled),
            Entry("Web", "web")
        );
        Assert.That(first.UserPresets, Is.EqualTo(new[] { ("Web", "web") }));

        // A save here, before sync is on at all.
        first.Add("Mobile", "mobile");
        Assert.That(
            first.UserEntries(),
            Is.EqualTo(new[] { ("Fancy", "fancy"), ("Web", "web"), ("Mobile", "mobile") })
        );

        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PresetProcess second = Launch("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        second.Add("Archive", "archive");
        second.Remove(second.Find("Web"));
        await second.SyncAsync();
        await first.SyncAsync();
        first.Rename(first.Find("Mobile"), "Phone");
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                CloudPresets().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "preset/Fancy", "preset/Phone", "preset/Archive" })
            );
            Assert.That(CloudPresets()["preset/Fancy"]!["Extension"]!.GetValue<string>(), Is.EqualTo(NotInstalled));
            Assert.That(
                first.UserEntries(),
                Is.EqualTo(new[] { ("Fancy", "fancy"), ("Phone", "mobile"), ("Archive", "archive") })
            );
            Assert.That(
                first.FileEntries()[1]!["Json"]!["DestinationFile"]!.GetValue<string>(),
                Is.EqualTo(@"C:\first\fancy.mov")
            );
            Assert.That(
                second.UserEntries(),
                Is.EquivalentTo(new[] { ("Fancy", "fancy"), ("Phone", "mobile"), ("Archive", "archive") })
            );
            Assert.That(
                second.FileEntries().Single(entry => entry!["Name"]!.GetValue<string>() == "Fancy")![
                    "Extension"
                ]!.GetValue<string>(),
                Is.EqualTo(NotInstalled)
            );
            Assert.That(second.UserPresets, Is.EquivalentTo(new[] { ("Phone", "mobile"), ("Archive", "archive") }));
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    // A PC's platform presets are its own. A preset of the user's with a platform preset's name comes down beside the
    // platform preset, and its removal takes only itself away.
    [Test]
    public async Task An_apply_never_removes_or_duplicates_a_platform_preset()
    {
        string platformName = Strings.Preset_YouTube_1080p60;
        PresetProcess first = Launch("PC-1", Entry(platformName, "mine"), Entry("Web", "web"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PresetProcess second = Launch("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        // A value that would make a platform preset is not one this build keeps.
        _server.Update(Account, OutputPresets, content =>
        {
            JsonObject evil = Entry("Evil", "evil", presetKey: "Platform.Evil");
            evil.Remove("Name");
            content["presets"]!["preset/Evil"] = evil;
        });
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.PlatformPresets, Is.EqualTo(new[] { "platform-PC-1" }));
            Assert.That(second.PlatformPresets, Is.EqualTo(new[] { "platform-PC-2" }));
            Assert.That(second.UserPresets, Is.EqualTo(new[] { (platformName, "mine"), ("Web", "web") }));
            Assert.That(second.Presets.Items.Select(item => item.PresetKey), Has.None.EqualTo("Platform.Evil"));
            Assert.That(
                _server.Read(Account, OutputPresets)!["presets"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "preset/" + platformName, "preset/Web", "preset/Evil" })
            );
        });

        first.Remove(first.Presets.Items.Single(item => item.PresetKey == null && item.Name.Value == platformName));
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.PlatformPresets, Is.EqualTo(new[] { "platform-PC-2" }));
            Assert.That(second.UserPresets, Is.EqualTo(new[] { ("Web", "web") }));
            Assert.That(
                second.FileEntries().Count(entry => entry!["PresetKey"]?.GetValue<string>() == PlatformKey),
                Is.EqualTo(1)
            );
        });
    }

    // Loading the presets asks FFmpeg for its codecs and resolves their extensions, so a cycle at startup must not be
    // what loads them: until something shows them, sync works on the file.
    [Test]
    public async Task Until_something_shows_the_presets_sync_works_on_the_file_without_loading_them()
    {
        PresetProcess first = Launch("PC-1", Entry("Web", "first"), Entry("Mobile", "mobile"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PresetProcess second = Launch(
            "PC-2",
            loaded: false,
            Entry("Web", "second", destinationFile: "/home/me/web.mp4"),
            Entry("Archive", "archive")
        );
        JsonNode platform = second.FileEntries()[0]!.DeepClone();

        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        first.Remove(first.Find("Mobile"));
        await first.SyncAsync();
        await second.SyncAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Loads, Is.Zero);
            Assert.That(second.UserEntries(), Is.EquivalentTo(new[] { ("Web", "first"), ("Archive", "archive") }));
            Assert.That(
                second.FileEntries()[1]!["Json"]!["DestinationFile"]!.GetValue<string>(),
                Is.EqualTo("/home/me/web.mp4")
            );
            Assert.That(
                JsonNode.DeepEquals(second.FileEntries()[0], platform),
                Is.True,
                "The platform preset is untouched."
            );
            Assert.That(first.UserPresets, Is.EquivalentTo(new[] { ("Web", "first"), ("Archive", "archive") }));
            Assert.That(second.Outbox, Is.Empty);
        });

        // The Output tab opens: the presets load from the file, and an edit of them is recorded from then on.
        second.Load();
        Assert.That(second.UserPresets, Is.EquivalentTo(new[] { ("Web", "first"), ("Archive", "archive") }));
        second.Rename(second.Find("Archive"), "Master");
        Assert.That(
            second.Outbox.Select(entry => (entry.Key, entry.Removed)),
            Is.EquivalentTo(new[] { ("preset/Archive", true), ("preset/Master", false) })
        );
        await second.SyncAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Loads, Is.EqualTo(1));
            Assert.That(first.UserPresets, Is.EquivalentTo(new[] { ("Web", "first"), ("Master", "archive") }));
        });
    }

    // A home that never loaded its presets has not matched an old file's platform presets by name yet, and has not
    // made the presets a home starts with. Both happen in the load, which therefore comes before the first sync.
    [Test]
    public async Task A_home_that_never_loaded_its_presets_loads_them_before_it_syncs()
    {
        PresetProcess process = Launch("PC-1", loaded: false, namesMatched: false, Entry("Web", "web"));

        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        Assert.Multiple(() =>
        {
            Assert.That(process.Loads, Is.EqualTo(1));
            Assert.That(process.Preferences.Get(OutputPresetService.PlatformPresetNamesMatchedKey, false), Is.True);
            Assert.That(CloudPresets().Select(pair => pair.Key), Is.EqualTo(new[] { "preset/Web" }));
        });
    }

    // Turned on without the presets of this environment, the next cycle would take them for removed on another
    // environment and remove them from the file once it can be read again.
    [Test]
    public void Turning_sync_on_fails_while_the_file_cannot_be_read()
    {
        PresetProcess process = Launch("PC-1", loaded: false, Entry("Web", "web"));
        File.WriteAllText(process.PresetsPath, "{ this is not the presets file");

        Assert.ThrowsAsync<SettingsSyncException>(() =>
            process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud)
        );

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
            Assert.That(_server.Read(Account, OutputPresets), Is.Null);
            Assert.That(File.ReadAllText(process.PresetsPath), Is.EqualTo("{ this is not the presets file"));
        });
    }

    // "Convert to preset" as the view does it, on a real output: AddItem and then SaveItems. The preset it makes has
    // the output's destination file, which stays on this PC.
    [AvaloniaTest]
    public async Task Convert_to_preset_is_recorded_without_the_destination_file()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("settings-sync-presets", 1920, 1080)).Editor;
        using var output = new OutputViewModel(editor);
        string destination = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "converted.mp4");
        output.DestinationFile.Value = destination;
        output.SelectedEncoder.Value = new TestEncoder();
        PresetProcess process = Launch("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        process.Presets.AddItem(output, "Scene (Preset)");
        process.Presets.SaveItems();
        Assert.That(process.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "preset/Scene (Preset)" }));
        await process.SyncAsync();

        JsonObject synced = CloudPresets()["preset/Scene (Preset)"]!["Json"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(process.Presets.Items[^1].Json["DestinationFile"]!.GetValue<string>(), Is.EqualTo(destination));
            Assert.That(synced.ContainsKey("DestinationFile"), Is.False);
            Assert.That(synced.ContainsKey("SelectedEncoder"), Is.True);
            Assert.That(_server.Read(Account, OutputPresets)!.ToJsonString(), Does.Not.Contain("converted.mp4"));
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // A store on a scratch file that sync works on without loading a service, for tests that only need the document.
    internal static OutputPresetSyncStore NewFileStore()
    {
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"output-presets-{Guid.NewGuid():N}.json");
        var preferences = new MemoryPreferences();
        preferences.Set(OutputPresetService.PlatformPresetNamesMatchedKey, true);
        return new OutputPresetSyncStore(path, preferences, () => new OutputPresetService(path, preferences));
    }

    private static JsonObject Entry(
        string name,
        string marker,
        string? destinationFile = null,
        string? presetKey = null,
        string? extension = null
    )
    {
        var json = new JsonObject { ["Name"] = "Profile", ["Marker"] = marker };
        if (destinationFile != null)
            json["DestinationFile"] = destinationFile;

        var entry = new JsonObject
        {
            ["Extension"] = extension ?? s_sceneOutput,
            ["Json"] = json,
            ["Name"] = name,
        };
        if (presetKey != null)
            entry["PresetKey"] = presetKey;

        return entry;
    }

    private static string Marker(OutputPresetItem item) => item.Json["Marker"]!.GetValue<string>();

    private PresetProcess Launch(string machineName, params JsonObject[] entries) =>
        Launch(machineName, loaded: true, namesMatched: true, entries);

    private PresetProcess Launch(string machineName, bool loaded, params JsonObject[] entries) =>
        Launch(machineName, loaded, namesMatched: true, entries);

    // A process on a new home, whose file has the home's platform preset and then the entries.
    private PresetProcess Launch(string machineName, bool loaded, bool namesMatched, params JsonObject[] entries)
    {
        string home = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"settings-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        JsonObject platform = Entry(Strings.Preset_YouTube_1080p60, "platform-" + machineName, presetKey: PlatformKey);
        new JsonArray([platform, .. entries]).JsonSave(Path.Combine(home, OutputPresetService.FileName));
        var process = new PresetProcess(_server, home, machineName, loaded, namesMatched);
        _processes.Add(process);
        process.Process.SignIn(Account);
        return process;
    }

    private JsonObject CloudPresets() => _server.Read(Account, OutputPresets)!["presets"]!.AsObject();

    private int Puts() => _server.Requests.Count(request => request == $"PUT {OutputPresets}");

    // A test process that also syncs the output presets of its home. The presets load when the process starts, as
    // after the Output tab was shown, or when Load is called.
    private sealed class PresetProcess : IDisposable
    {
        private OutputPresetService? _presets;

        public PresetProcess(
            FakeSettingsSyncServer server,
            string home,
            string machineName,
            bool loaded,
            bool namesMatched
        )
        {
            Home = home;
            PresetsPath = Path.Combine(home, OutputPresetService.FileName);
            if (namesMatched)
                Preferences.Set(OutputPresetService.PlatformPresetNamesMatchedKey, true);

            Store = new OutputPresetSyncStore(PresetsPath, Preferences, Load);
            if (loaded)
                Load();

            Process = new SettingsSyncTestProcess(
                server,
                home,
                machineName,
                additionalDocuments: [new SettingsSyncOutputPresetsDocument(Store)]
            );
        }

        public string Home { get; }

        public string PresetsPath { get; }

        public MemoryPreferences Preferences { get; } = new();

        public OutputPresetSyncStore Store { get; }

        public SettingsSyncTestProcess Process { get; }

        // How many times the presets were loaded.
        public int Loads { get; private set; }

        public OutputPresetService Presets =>
            _presets ?? throw new InvalidOperationException("The presets are not loaded.");

        public SettingsSyncService Service => Process.Service;

        public SettingsSyncStatus Status => Process.Status;

        public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Process.Outbox;

        // The user's presets in the list, each with what tells it apart.
        public (string Name, string Marker)[] UserPresets =>
            [.. Presets.Items.Where(item => item.PresetKey == null).Select(item => (item.Name.Value, Marker(item)))];

        // The platform presets in the list that these tests wrote, by what tells them apart. The load may add others.
        public string[] PlatformPresets =>
            [.. Presets.Items.Where(item => item.PresetKey == PlatformKey).Select(Marker)];

        public Task SyncAsync() => Process.SyncAsync();

        // Loads the presets as the app does when something shows them: once, and the store goes through them from then.
        public OutputPresetService Load()
        {
            if (_presets is null)
            {
                Loads++;
                _presets = new OutputPresetService(PresetsPath, Preferences);
                Store.Attach(_presets);
            }

            return _presets;
        }

        public OutputPresetItem Find(string name) =>
            Presets.Items.First(item => item.PresetKey == null && item.Name.Value == name);

        // The three edits of the view: each changes Items and then saves.
        public void Add(string name, string marker, string? destinationFile = null)
        {
            JsonObject entry = Entry(name, marker, destinationFile);
            Presets.Items.Add(
                new OutputPresetItem(SceneOutputExtension.Instance, (JsonObject)entry["Json"]!.DeepClone(), name)
            );
            Presets.SaveItems();
        }

        public void Rename(OutputPresetItem item, string name)
        {
            item.Name.Value = name;
            Presets.SaveItems();
        }

        public void Remove(OutputPresetItem item)
        {
            Presets.Items.Remove(item);
            Presets.SaveItems();
        }

        // The file's entries as they are on disk.
        public JsonArray FileEntries() => JsonNode.Parse(File.ReadAllText(PresetsPath))!.AsArray();

        // The entries of the file that are the user's, each with what tells it apart.
        public (string Name, string Marker)[] UserEntries() =>
            [
                .. FileEntries()
                    .Where(entry => entry!["PresetKey"] is null)
                    .Select(entry =>
                        (entry!["Name"]!.GetValue<string>(), entry["Json"]!["Marker"]!.GetValue<string>())
                    ),
            ];

        public void Dispose() => Process.Dispose();
    }

    // A home's preferences in memory.
    internal sealed class MemoryPreferences : IPreferences
    {
        private readonly Dictionary<string, object?> _values = [];

        public void Set<T>(string key, T value) => _values[key] = value;

        public T Get<T>(string key, T defaultValue) =>
            _values.TryGetValue(key, out object? value) && value is T typed ? typed : defaultValue;
    }
}
