using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Serialization;

namespace Beutl.UnitTests.Api.SettingsSync;

// The export of what settings sync covers to a file, and the import of such a file (#5196), end to end: homes are
// environments, and the in-memory server is the cloud of those that sync.
[TestFixture]
public sealed class SettingsSyncFileTests
{
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Keymap = SettingsSyncKeymapDocument.DocumentName;
    private const string ColorPalettes = SettingsSyncColorPalettesDocument.DocumentName;
    private const string PickerPins = SettingsSyncPickerPinsDocument.DocumentName;
    private const string Browser = SettingsSyncBrowserDocument.DocumentName;
    private const string DockLayouts = SettingsSyncDockLayoutsDocument.DocumentName;
    private const string ExtensionSettings = SettingsSyncExtensionSettingsDocument.DocumentName;
    private const string FontPins = "FontManager.PinnedItems";
    private const string SeekKey = "Editor.SeekOnTimelineClick";
    private const string ClampKey = "Editor.ClampResizeToOriginalLength";
    private const string CacheKey = "Editor.FrameCacheMaxSize";

    // Every document that takes part, in the order a file has them.
    private static readonly string[] s_documents =
    [
        Settings,
        Keymap,
        ColorPalettes,
        PickerPins,
        Browser,
        DockLayouts,
        ExtensionSettings,
    ];

    private static readonly string s_windowsKey = $"{OSPlatform.Windows}/{SettingsSyncTestCommands.CommandId}";
    private static readonly string s_macKey = $"{OSPlatform.OSX}/{SettingsSyncTestCommands.CommandId}";

    private static readonly ColorPalette s_brand = new(
        "Brand",
        [new PaletteColor(0xFF112233, "Ink"), new PaletteColor(0xFF445566)]
    );
    private static readonly ColorPalette s_skin = new("Skin tones", [new PaletteColor(0xFFE0AC69)]);
    private static readonly ColorPalette s_neon = new("Neon", [new PaletteColor(0xFF39FF14, "Green")]);

    private static readonly Uri s_docs = new("https://docs.beutl.com/");
    private static readonly Uri s_github = new("https://github.com/b-editor/beutl");
    private static readonly Uri s_forum = new("https://forum.example/beutl");

    private SettingsSyncFileTestWorld _world = null!;

    [SetUp]
    public void SetUp() => _world = new SettingsSyncFileTestWorld();

    [TearDown]
    public void TearDown() => _world.Dispose();

    // The key behavior: a file carries settings to another PC without the cloud. Neither PC ever turned sync on.
    [Test]
    public async Task A_file_exported_on_one_PC_brings_its_settings_shortcuts_and_lists_to_another()
    {
        var sourceExtension = new SyncTestExtension();
        SettingsSyncFileTestProcess source = _world.Launch("PC-1", sourceExtension);
        Customize(source);
        sourceExtension.Settings.ShowHints.Value = false;
        sourceExtension.Settings.ThreadCount.Value = 16;

        var targetExtension = new SyncTestExtension();
        SettingsSyncFileTestProcess target = _world.Launch("PC-2", targetExtension);
        target.Configuration.EditorConfig.FrameCacheMaxSize.Value = 999;

        SettingsSyncFileImportResult result = await target.ImportAsync(await source.ExportAsync());

        Assert.Multiple(() =>
        {
            Assert.That(result.Imported, Is.EqualTo(s_documents));
            Assert.That(result.Failed, Is.Empty);
            AssertCustomized(target);
            Assert.That(targetExtension.Settings.ShowHints.Value, Is.False);

            // What is this PC's own stays: the file is another PC's.
            Assert.That(target.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(999));
            Assert.That(target.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Auto"));
            Assert.That(targetExtension.Settings.ThreadCount.Value, Is.EqualTo(4));

            // Sync was never on: nothing is recorded, and nothing is asked of the server.
            Assert.That(target.Outbox, Is.Empty);
            Assert.That(_world.Server.Requests, Is.Empty);
        });

        // A Beutl that starts on the home later finds it all in the home's files.
        SettingsSyncFileTestProcess restarted = _world.Launch(target.Process.Home, "PC-2");
        Assert.Multiple(() =>
        {
            AssertCustomized(restarted);
            Assert.That(restarted.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(999));
        });
    }

    [Test]
    public async Task The_PC_that_exported_a_file_takes_its_own_values_back_and_no_other_home_does()
    {
        string home = _world.NewHome();
        SettingsSyncFileTestProcess source = _world.Launch(home, "PC-1");
        source.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        source.Configuration.AiAgentConfig.DefaultPermissionMode.Value = "Supervised";
        byte[] file = await source.ExportAsync();
        source.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        source.Configuration.AiAgentConfig.DefaultPermissionMode.Value = "Auto";

        // The home copied to another PC is another environment: it gets an id of its own there.
        string copiedHome = _world.NewHome();
        CopyDirectory(home, copiedHome);
        SettingsSyncFileTestProcess copy = _world.Launch(copiedHome, "PC-2");
        copy.Configuration.EditorConfig.FrameCacheMaxSize.Value = 777;

        await source.ImportAsync(file);
        await copy.ImportAsync(file);

        Assert.Multiple(() =>
        {
            Assert.That(copy.EnvironmentId, Is.Not.EqualTo(source.EnvironmentId));
            Assert.That(source.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(source.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Supervised"));
            Assert.That(copy.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(777));
            Assert.That(copy.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Auto"));
        });

        // A file that does not say where it comes from is nobody's.
        JsonObject anonymous = JsonNode.Parse(file)!.AsObject();
        anonymous["environment"]!["id"] = "";
        source.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        await source.ImportAsync(anonymous);

        Assert.That(source.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(555));
    }

    [Test]
    public async Task An_import_adds_to_the_lists_here_takes_the_files_version_of_what_both_have_and_removes_nothing()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-1");
        source.Process.Commands.ChangeKeyGesture(
            source.Process.Command,
            KeyGesture.Parse("Ctrl+J"),
            OSPlatform.Windows
        );
        source.Palettes.SetPalettes(PaletteScope.User, [s_brand, s_neon]);
        source.SetPins(FontPins, "Inter", "Noto Sans");
        source.Profile.AddBookmark(s_docs, "Docs");
        source.Profile.AddBookmark(s_github, "GitHub");
        source.Layouts.Save("Editing", Layout("editing"));
        source.Layouts.Save("Grading", Layout("grading"));
        byte[] file = await source.ExportAsync();

        SettingsSyncFileTestProcess target = _world.Launch("PC-2");
        target.Process.Commands.SettingsStore.Save("other.command", [KeyGesture.Parse("Ctrl+O")], OSPlatform.Windows);
        target.Palettes.SetPalettes(
            PaletteScope.User,
            [s_skin, new ColorPalette("Brand", [new PaletteColor(0xFF000000)])]
        );
        target.SetPins(FontPins, "Roboto", "Inter");
        target.Profile.AddBookmark(s_docs, "My docs");
        target.Profile.AddBookmark(s_forum, "Forum");
        target.Layouts.Save("Audio", Layout("audio"));
        target.Layouts.Save("editing", Layout("editing-here"));

        await target.ImportAsync(file);

        Assert.Multiple(() =>
        {
            // The shortcut the file has, and the one changed here that it does not mention.
            Assert.That(target.Process.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
            Assert.That(
                target.Process.Commands.SettingsStore.GetSyncedOverrides().Keys,
                Is.EquivalentTo(new[] { s_windowsKey, $"{OSPlatform.Windows}/other.command" })
            );

            // A palette here with the name of one in the file takes the file's colors, in its place.
            Assert.That(target.UserPalettes, Is.EqualTo(new[] { s_skin, s_brand, s_neon }));
            // The pins keep their order, and the file's new ones follow.
            Assert.That(target.Pins(FontPins), Is.EqualTo(new[] { "Roboto", "Inter", "Noto Sans" }));
            // A bookmark both have takes the file's title in its place. A new one arrives at the top, as one added here.
            Assert.That(
                target.Profile.Bookmarks,
                Is.EqualTo(
                    new[]
                    {
                        new BrowserBookmark(s_github.AbsoluteUri, "GitHub"),
                        new BrowserBookmark(s_forum.AbsoluteUri, "Forum"),
                        new BrowserBookmark(s_docs.AbsoluteUri, "Docs"),
                    }
                )
            );
            // A layout whose name the store takes for the same takes the file's name and layout, in its place.
            Assert.That(target.LayoutNames, Is.EqualTo(new[] { "Audio", "Editing", "Grading" }));
            Assert.That(JsonNode.DeepEquals(target.Layouts.Find("Editing")!.Layout, Layout("editing")), Is.True);
        });

        // A palette the file brought, changed here since: the file's version comes back in its place.
        target.Palettes.SetPalettes(
            PaletteScope.User,
            [s_skin, new ColorPalette("Brand", [new PaletteColor(0xFF000000)]), s_neon]
        );
        await target.ImportAsync(file);

        Assert.That(target.UserPalettes, Is.EqualTo(new[] { s_skin, s_brand, s_neon }));
    }

    // An import is the user's edit, so on a PC that syncs it goes up like one. Without the recording the cloud would
    // bring the old values back at the next cycle.
    [Test]
    public async Task An_import_on_a_synced_PC_reaches_the_cloud_and_the_other_PCs()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        Customize(source);
        byte[] file = await source.ExportAsync();

        SettingsSyncFileTestProcess first = await _world.LaunchSyncedAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        SettingsSyncFileTestProcess second = await _world.LaunchSyncedAsync("PC-2", SettingsSyncEnableChoice.UseCloud);

        await first.ImportAsync(file);

        Assert.Multiple(() =>
        {
            AssertCustomized(first);
            // Recorded as edits are, and not yet in the cloud.
            Assert.That(
                first.Outbox.Select(entry => entry.Document).Distinct(),
                Is.EquivalentTo(new[] { Settings, Keymap, ColorPalettes, PickerPins, Browser, DockLayouts })
            );
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.True);
        });

        // The import asked for a cycle, as an edit does.
        await first.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.False);
            Assert.That(
                SettingsSyncTestCommands.Gestures(_world.Cloud(Keymap)["entries"]![s_windowsKey]),
                Is.EqualTo(new[] { "Ctrl+J" })
            );
        });

        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            AssertCustomized(second);
            AssertCustomized(first);
        });
    }

    [Test]
    public async Task An_import_on_a_PC_that_is_signed_in_with_sync_off_applies_and_records_nothing()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        Customize(source);
        byte[] file = await source.ExportAsync();
        SettingsSyncFileTestProcess target = await _world.LaunchSignedInAsync("PC-1");

        SettingsSyncFileImportResult result = await target.ImportAsync(file);
        await target.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Failed, Is.Empty);
            AssertCustomized(target);
            Assert.That(target.Outbox, Is.Empty);
            Assert.That(_world.Server.PutCount, Is.Zero);
        });
    }

    [Test]
    public async Task An_import_records_only_the_documents_that_are_synced_and_applies_them_all()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        Customize(source);
        byte[] file = await source.ExportAsync();
        SettingsSyncFileTestProcess target = await _world.LaunchSyncedAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        await target.Service.DisableAsync([Keymap]);

        await target.ImportAsync(file);

        Assert.Multiple(() =>
        {
            AssertCustomized(target);
            Assert.That(target.Outbox.Select(entry => entry.Document), Does.Contain(Settings).And.Not.Contain(Keymap));
        });

        await target.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.False);
            Assert.That(_world.Cloud(Keymap)["entries"]!.AsObject(), Is.Empty);
            Assert.That(target.Process.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
        });
    }

    // Signed out, with sync left on: whatever an edit by hand does then, an import does.
    [Test]
    public async Task An_import_on_a_PC_that_signed_out_is_recorded_exactly_when_an_edit_by_hand_is()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        byte[] file = await source.ExportAsync();
        SettingsSyncFileTestProcess target = await _world.LaunchSyncedAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        target.Process.SignOut();

        await target.ImportAsync(file);
        target.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(target.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(
                target.Outbox.Any(entry => entry.Key == SeekKey),
                Is.EqualTo(target.Outbox.Any(entry => entry.Key == ClampKey))
            );
        });
    }

    // The Account page that imports is in the Settings dialog, whose scope selector may say "this environment". The
    // file was not exported with it.
    [Test]
    public async Task An_import_goes_where_an_edit_made_outside_the_settings_dialog_goes()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        source.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        byte[] file = await source.ExportAsync();

        SettingsSyncFileTestProcess first = await _world.LaunchSyncedAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        SettingsSyncFileTestProcess second = await _world.LaunchSyncedAsync("PC-2", SettingsSyncEnableChoice.UseCloud);
        // Both PCs keep a value of their own for one of the settings.
        await second.Service.SplitForThisEnvironmentAsync(SeekKey);
        await first.Service.SplitForThisEnvironmentAsync(SeekKey);

        first.Service.EditScope = SettingsSyncEditScope.ThisEnvironment;
        await first.ImportAsync(file);
        first.Service.EditScope = SettingsSyncEditScope.Auto;

        Assert.That(
            first.Outbox.Select(entry => (entry.Key, entry.Slot, entry.EnvironmentId)),
            Is.EquivalentTo(
                new[]
                {
                    (SeekKey, SettingsSyncSlot.Environment, (string?)null),
                    (ClampKey, SettingsSyncSlot.Default, null),
                }
            )
        );

        await first.DebouncedSyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            // The setting every PC shares went to every PC.
            Assert.That(_world.CloudDefault(Settings, ClampKey)!.GetValue<bool>(), Is.False);
            Assert.That(second.Configuration.EditorConfig.ClampResizeToOriginalLength.Value, Is.False);
            // The one this PC keeps for itself changed for this PC only.
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.True);
            Assert.That(_world.CloudOwn(Settings, SeekKey, first.EnvironmentId)!.GetValue<bool>(), Is.False);
            Assert.That(_world.CloudOwn(Settings, SeekKey, second.EnvironmentId)!.GetValue<bool>(), Is.True);
            Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
        });
    }

    [Test]
    public async Task A_value_of_this_PC_taken_back_on_a_synced_PC_goes_up_as_its_own()
    {
        SettingsSyncFileTestProcess process = await _world.LaunchSyncedAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        process.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        byte[] file = await process.ExportAsync();
        process.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        await process.SyncAsync();

        await process.ImportAsync(file);

        Assert.That(
            process.Outbox.Select(entry => (entry.Key, entry.Slot, entry.EnvironmentId)),
            Is.EqualTo(new[] { (CacheKey, SettingsSyncSlot.Environment, (string?)null) })
        );

        await process.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(
                _world.CloudOwn(Settings, CacheKey, process.EnvironmentId)!.GetValue<double>(),
                Is.EqualTo(1234)
            );
        });
    }

    // The values are set and recorded in one turn of the UI thread, so the apply of a cycle that is running finds them
    // in the outbox and leaves them.
    [Test]
    public async Task An_import_made_while_a_cycle_runs_survives_the_cycles_apply()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        source.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        byte[] file = await source.ExportAsync();

        SettingsSyncFileTestProcess process = await _world.LaunchSyncedAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        using var stream = new MemoryStream(file);
        SettingsSyncFileImport import = await process.Service.ReadImportAsync(stream);
        Task<SettingsSyncFileImportResult>? importing = null;
        _world.Server.BeforePut = (_, name) =>
        {
            // Armed while the write is on its way, so that the import lands on the dispatch that applies the result.
            if (name == Settings && importing is null)
                process.Process.BeforeNextUiAction = () => importing = process.Service.ImportAsync(import);

            return Task.CompletedTask;
        };

        process.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(importing?.IsCompletedSuccessfully, Is.True);
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(process.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { SeekKey }));
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.True);
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.False);
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task The_same_file_imported_again_changes_and_records_nothing()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        Customize(source);
        byte[] file = await source.ExportAsync();
        SettingsSyncFileTestProcess target = await _world.LaunchSyncedAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        await target.ImportAsync(file);
        await target.DebouncedSyncAsync();
        string before = await DocumentsAsync(target);
        int puts = _world.Server.PutCount;

        SettingsSyncFileImportResult result = await target.ImportAsync(file);

        Assert.Multiple(() =>
        {
            Assert.That(result.Imported, Is.EqualTo(s_documents));
            Assert.That(result.Failed, Is.Empty);
            Assert.That(target.Outbox, Is.Empty);
        });

        await target.SyncAsync();
        string after = await DocumentsAsync(target);

        Assert.Multiple(() =>
        {
            Assert.That(after, Is.EqualTo(before));
            Assert.That(_world.Server.PutCount, Is.EqualTo(puts));
        });
    }

    // The file says what it is, and what wrote it: an import decides by these.
    [Test]
    public async Task The_file_is_indented_JSON_that_names_its_format_and_the_environment_it_comes_from()
    {
        SettingsSyncFileTestProcess process = _world.Launch("PC-1");

        string text = Encoding.UTF8.GetString(await process.ExportAsync());
        JsonObject file = JsonNode.Parse(text)!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(
                text,
                Does.StartWith("{\n  \"type\": \"beutl-settings\",")
                    .Or.StartWith("{\r\n  \"type\": \"beutl-settings\",")
            );
            Assert.That(file["format"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(file["beutlVersion"]!.GetValue<string>(), Is.EqualTo("1.0.0-test"));
            Assert.That(
                DateTimeOffset.Parse(file["exportedAt"]!.GetValue<string>()),
                Is.EqualTo(process.Process.Time.GetUtcNow())
            );
            Assert.That(file["environment"]!["id"]!.GetValue<string>(), Is.EqualTo(process.EnvironmentId));
            Assert.That(file["environment"]!["name"]!.GetValue<string>(), Is.Not.Empty);
            Assert.That(file["environment"]!["os"]!.GetValue<string>(), Is.EqualTo(OSPlatform.Windows.ToString()));
            // The environments of the account are the cloud's, and no part of a file.
            Assert.That(file["documents"]!.AsObject().Select(pair => pair.Key), Is.EqualTo(s_documents));
        });
    }

    // What settings sync leaves on its PC, a file leaves there too: paths, tokens and the like.
    [Test]
    public async Task The_file_holds_every_synced_setting_and_none_that_is_not_synced()
    {
        var extension = new SyncTestExtension();
        var scoped = new ClassScopedTestExtension();
        SettingsSyncFileTestProcess process = _world.Launch("PC-1", extension, scoped);
        process.Configuration.AiAgentConfig.LiveMcpToken.Value = "a-secret-token";
        process.Configuration.AiAgentConfig.ClaudeCodeExecutablePath.Value = "C:/tools/a-private-path.exe";
        process.Configuration.EditorConfig.LastMediaDirectory.Value = "C:/media/a-private-folder";
        extension.Settings.ExecutablePath.Value = "C:/tools/an-extension-path.exe";
        scoped.Settings.CachePath.Value = "C:/cache/an-extension-cache";

        string text = Encoding.UTF8.GetString(await process.ExportAsync());
        JsonObject documents = JsonNode.Parse(text)!["documents"]!.AsObject();
        JsonObject values = documents[Settings]!["values"]!.AsObject();

        Assert.Multiple(() =>
        {
            foreach ((string key, SettingSyncScope scope) in SettingsSyncScopes.All)
            {
                int dot = key.IndexOf('.');
                JsonObject section = SavedSection(process, key[..dot]);
                if (scope == SettingSyncScope.NotSynced)
                {
                    Assert.That(values.ContainsKey(key), Is.False, key);
                }
                else
                {
                    // As settings.json has it, which leaves a value out when it has none to write.
                    Assert.That(values.ContainsKey(key), Is.EqualTo(section.ContainsKey(key[(dot + 1)..])), key);
                    Assert.That(JsonNode.DeepEquals(values[key], section[key[(dot + 1)..]]), Is.True, key);
                }
            }

            Assert.That(values.Select(pair => pair.Key), Is.SubsetOf(SettingsSyncScopes.All.Keys));
            Assert.That(values.ContainsKey("Editor.TimelineLayerSize") && values.ContainsKey(CacheKey), Is.True);
            Assert.That(
                documents[ExtensionSettings]!["values"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(
                    new[]
                    {
                        SettingsSyncExtensionTestProcess.Key<SyncTestExtension>("ShowHints"),
                        SettingsSyncExtensionTestProcess.Key<SyncTestExtension>("ThreadCount"),
                        SettingsSyncExtensionTestProcess.Key<ClassScopedTestExtension>("BufferSize"),
                        SettingsSyncExtensionTestProcess.Key<ClassScopedTestExtension>("Label"),
                    }
                )
            );
            Assert.That(
                text,
                Does.Not.Contain("a-secret-token").And.Not.Contain("a-private").And.Not.Contain("an-extension")
            );
        });
    }

    // A file made by hand, or by a newer build, may name what this build does not sync or does not know.
    [Test]
    public async Task An_import_takes_no_setting_that_is_not_synced_and_skips_what_this_build_does_not_know()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        JsonObject file = await source.ExportJsonAsync();
        JsonObject values = file["documents"]![Settings]!["values"]!.AsObject();
        values["AiAgent.LiveMcpToken"] = "a-token-from-the-file";
        values["Editor.LastMediaDirectory"] = "C:/from-the-file";
        values["Editor.NoSuchSetting"] = 1;
        values["NoSuchSection.Setting"] = true;
        file["documents"]!["a-newer-document"] = new JsonObject { ["items"] = new JsonArray(1, 2) };
        file["somethingNewer"] = "a member a newer build added";
        // What only tells about the file may be missing.
        file.Remove("beutlVersion");
        file.Remove("exportedAt");
        file["environment"]!.AsObject().Remove("name");

        SettingsSyncFileTestProcess target = await _world.LaunchSyncedAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(file.ToJsonString()));
        SettingsSyncFileImport import = await target.Service.ReadImportAsync(stream);
        SettingsSyncFileImportResult result = await target.Service.ImportAsync(import);

        Assert.Multiple(() =>
        {
            Assert.That(import.Documents, Is.EqualTo(s_documents));
            Assert.That(import.Skipped, Is.EqualTo(new[] { "a-newer-document" }));
            Assert.That(result.Imported, Is.EqualTo(s_documents));
            Assert.That(target.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(target.Configuration.AiAgentConfig.LiveMcpToken.Value, Is.Empty);
            Assert.That(target.Configuration.EditorConfig.LastMediaDirectory.Value, Is.Null);
            Assert.That(target.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { SeekKey }));
        });
    }

    [TestCaseSource(nameof(RefusedFiles))]
    public async Task A_file_that_is_refused_changes_nothing(Func<JsonObject, string> write, string error)
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        Customize(source);
        string text = write(await source.ExportJsonAsync());

        SettingsSyncFileTestProcess target = await _world.LaunchSyncedAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        string before = await DocumentsAsync(target);
        int puts = _world.Server.PutCount;

        SettingsSyncFileException? refused = await Assert.ThrowsAsync<SettingsSyncFileException>(async () =>
            await target.ImportAsync(Encoding.UTF8.GetBytes(text))
        );
        await target.DebouncedSyncAsync();
        string after = await DocumentsAsync(target);

        Assert.Multiple(() =>
        {
            Assert.That(refused!.Error.ToString(), Is.EqualTo(error));
            Assert.That(after, Is.EqualTo(before));
            Assert.That(target.Outbox, Is.Empty);
            Assert.That(_world.Server.PutCount, Is.EqualTo(puts));
        });
    }

    private static IEnumerable<TestCaseData> RefusedFiles()
    {
        const string NotSettingsFile = nameof(SettingsSyncFileError.NotSettingsFile);
        const string NewerFormat = nameof(SettingsSyncFileError.NewerFormat);
        const string Malformed = nameof(SettingsSyncFileError.Malformed);

        yield return Refused("no marker", file => file.Remove("type"), NotSettingsFile);
        yield return Refused("the marker of another file", file => file["type"] = "beutl-project", NotSettingsFile);
        yield return RefusedText("not JSON", text => text[..(text.Length / 2)], NotSettingsFile);
        yield return RefusedText("a list", _ => "[]", NotSettingsFile);
        yield return RefusedText("nothing", _ => "", NotSettingsFile);
        yield return RefusedText(
            "a name twice",
            text => text.Replace("\"documents\":{", "\"documents\":{\"settings\":1,"),
            NotSettingsFile
        );
        yield return Refused("a newer format", file => file["format"] = 2, NewerFormat);
        yield return RefusedText(
            "a format far ahead",
            text => text.Replace("\"format\":1,", "\"format\":99999999999999999999,"),
            NewerFormat
        );
        yield return Refused("a format as text", file => file["format"] = "1", Malformed);
        yield return Refused("no format", file => file.Remove("format"), Malformed);
        yield return Refused("format zero", file => file["format"] = 0, Malformed);
        yield return Refused("half a format", file => file["format"] = 1.5, Malformed);
        yield return Refused("no environment", file => file.Remove("environment"), Malformed);
        yield return Refused("no environment id", file => file["environment"]!.AsObject().Remove("id"), Malformed);
        yield return Refused("no OS", file => file["environment"]!.AsObject().Remove("os"), Malformed);
        yield return Refused("no documents", file => file.Remove("documents"), Malformed);
        yield return Refused("documents as a list", file => file["documents"] = new JsonArray(), Malformed);
        yield return Refused("a document as a number", file => file["documents"]![Keymap] = 5, Malformed);
        // The documents before it are sound, and are not taken either.
        yield return Refused(
            "a later document in another form",
            file => file["documents"]![DockLayouts] = new JsonObject(),
            Malformed
        );
    }

    private static TestCaseData Refused(string name, Action<JsonObject> change, string error) =>
        RefusedText(
            name,
            text =>
            {
                JsonObject file = JsonNode.Parse(text)!.AsObject();
                change(file);
                return file.ToJsonString();
            },
            error
        );

    private static TestCaseData RefusedText(string name, Func<string, string> change, string error) =>
        new TestCaseData((Func<JsonObject, string>)(file => change(file.ToJsonString())), error).SetArgDisplayNames(
            name
        );

    // An editor that saves the file again may put a byte order mark before it.
    [Test]
    public async Task A_file_saved_with_a_byte_order_mark_is_imported()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        byte[] exported = await source.ExportAsync();
        byte[] file = [.. Encoding.UTF8.GetPreamble(), .. exported];
        SettingsSyncFileTestProcess target = _world.Launch("PC-1");

        SettingsSyncFileImportResult result = await target.ImportAsync(file);

        Assert.Multiple(() =>
        {
            // The parser itself takes the mark for content, so the file is read without it.
            Assert.That(
                () => JsonNode.Parse((ReadOnlySpan<byte>)file),
                Throws.InstanceOf<System.Text.Json.JsonException>()
            );
            Assert.That(result.Failed, Is.Empty);
            Assert.That(target.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
        });
    }

    // A stream need not know its length, so the size is watched while it is read.
    [Test]
    public async Task A_file_larger_than_any_settings_file_is_refused_without_being_read_to_its_end()
    {
        SettingsSyncFileTestProcess target = _world.Launch("PC-1");
        string before = await DocumentsAsync(target);
        using var endless = new EndlessStream();

        SettingsSyncFileException? refused = await Assert.ThrowsAsync<SettingsSyncFileException>(async () =>
            await target.Service.ReadImportAsync(endless)
        );
        string after = await DocumentsAsync(target);

        Assert.Multiple(() =>
        {
            Assert.That(refused!.Error, Is.EqualTo(SettingsSyncFileError.TooLarge));
            Assert.That(endless.TotalRead, Is.LessThanOrEqualTo(SettingsSyncExportFile.MaxFileBytes + (1 << 20)));
            Assert.That(after, Is.EqualTo(before));
        });
    }

    // A document takes part only when it says so: one that does not is no part of a file, and a file that names it all
    // the same does not reach it.
    [Test]
    public async Task A_document_that_takes_no_part_is_not_exported_and_an_import_leaves_it_alone()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        var document = new CloudOnlyDocument("templates");
        SettingsSyncFileTestProcess target = _world.Launch(_world.NewHome(), "PC-1", moreDocuments: [document]);
        target.Process.SignIn(SettingsSyncFileTestWorld.Account);
        await target.Service.LastTriggeredSync;
        await target.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        int applies = document.Applies;

        JsonObject exported = await target.ExportJsonAsync();
        JsonObject file = await source.ExportJsonAsync();
        file["documents"]!["templates"] = new JsonObject { ["mine"] = 2 };
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(file.ToJsonString()));
        SettingsSyncFileImport import = await target.Service.ReadImportAsync(stream);
        SettingsSyncFileImportResult result = await target.Service.ImportAsync(import);

        Assert.Multiple(() =>
        {
            Assert.That(exported["documents"]!.AsObject().Select(pair => pair.Key), Is.EqualTo(s_documents));
            Assert.That(import.Skipped, Is.EqualTo(new[] { "templates" }));
            Assert.That(import.Documents, Is.EqualTo(s_documents));
            Assert.That(result.Imported, Is.EqualTo(s_documents));
            Assert.That(document.Local["mine"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(document.Applies, Is.EqualTo(applies));
            Assert.That(target.Outbox.Select(entry => entry.Document).Distinct(), Is.EqualTo(new[] { Settings }));
            Assert.That(target.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
        });

        // Its part in a form nobody reads does not refuse the file either: it is not looked at.
        file["documents"]!["templates"] = 5;
        await Assert.DoesNotThrowAsync(async () => await target.ImportAsync(file));
    }

    [Test]
    public async Task Shortcuts_are_exported_for_this_OS_and_taken_only_on_the_same_OS()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-1");
        source.Process.Commands.ChangeKeyGesture(
            source.Process.Command,
            KeyGesture.Parse("Ctrl+J"),
            OSPlatform.Windows
        );
        // A shortcut of another OS that the home's keymap.json carries, as after a sync with a Mac.
        source.Process.Commands.SettingsStore.Save(
            SettingsSyncTestCommands.CommandId,
            [KeyGesture.Parse("Ctrl+M")],
            OSPlatform.OSX
        );

        JsonObject file = await source.ExportJsonAsync();
        JsonObject entries = file["documents"]![Keymap]!["entries"]!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(file["environment"]!["os"]!.GetValue<string>(), Is.EqualTo(OSPlatform.Windows.ToString()));
            Assert.That(entries.Select(pair => pair.Key), Is.EqualTo(new[] { s_windowsKey }));
        });

        // A file made by hand that names another OS's shortcut all the same.
        entries[s_macKey] = new JsonArray("Ctrl+M");
        SettingsSyncFileTestProcess mac = _world.Launch(_world.NewHome(), "Mac-1", OSPlatform.OSX);
        SettingsSyncFileTestProcess windows = _world.Launch("PC-2");

        SettingsSyncFileImportResult onMac = await mac.ImportAsync(file);
        await windows.ImportAsync(file);

        Assert.Multiple(() =>
        {
            Assert.That(onMac.Imported, Does.Contain(Keymap));
            Assert.That(mac.Process.Commands.SettingsStore.GetSyncedOverrides(), Is.Empty);
            Assert.That(mac.Process.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+K") }));
            Assert.That(windows.Process.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
            Assert.That(
                windows.Process.Commands.SettingsStore.GetSyncedOverrides().Keys,
                Is.EqualTo(new[] { s_windowsKey })
            );
        });
    }

    [Test]
    public async Task Extension_settings_travel_in_the_file_and_those_of_an_extension_not_loaded_here_are_skipped()
    {
        var sourceExtension = new SyncTestExtension();
        var sourceScoped = new ClassScopedTestExtension();
        SettingsSyncFileTestProcess source = _world.Launch("PC-1", sourceExtension, sourceScoped);
        sourceExtension.Settings.ShowHints.Value = false;
        sourceExtension.Settings.ThreadCount.Value = 16;
        sourceScoped.Settings.Label.Value = "from the file";
        byte[] file = await source.ExportAsync();

        var targetExtension = new SyncTestExtension();
        SettingsSyncFileTestProcess target = await _world.LaunchSyncedAsync(
            "PC-2",
            SettingsSyncEnableChoice.ReplaceCloud,
            targetExtension
        );

        SettingsSyncFileImportResult result = await target.ImportAsync(file);

        Assert.Multiple(() =>
        {
            Assert.That(result.Imported, Does.Contain(ExtensionSettings));
            Assert.That(targetExtension.Settings.ShowHints.Value, Is.False);
            Assert.That(targetExtension.Settings.ThreadCount.Value, Is.EqualTo(4));
            // As an edit on the extension's settings page is recorded: for every PC, over any value of its own that one
            // has. The settings of the extension that is not loaded here are not recorded at all.
            Assert.That(
                target
                    .Outbox.Where(entry => entry.Document == ExtensionSettings)
                    .Select(entry => (entry.Key, entry.Slot, entry.Removed)),
                Is.EqualTo(
                    new[]
                    {
                        (
                            SettingsSyncExtensionTestProcess.Key<SyncTestExtension>("ShowHints"),
                            SettingsSyncSlot.Every,
                            false
                        ),
                    }
                )
            );
            // Saved for the next start, as an apply saves it.
            Assert.That(
                JsonHelper
                    .JsonRestore(SettingsSyncExtensionTestProcess.SettingsPath(target.Process.Home))
                    ?[typeof(SyncTestExtension).FullName!]?["ShowHints"]?.GetValue<bool>(),
                Is.False
            );
        });

        await target.DebouncedSyncAsync();
        Assert.That(
            _world
                .CloudDefault(ExtensionSettings, SettingsSyncExtensionTestProcess.Key<SyncTestExtension>("ShowHints"))!
                .GetValue<bool>(),
            Is.False
        );

        // On the PC the file comes from, the extension's value of that PC comes back too.
        sourceExtension.Settings.ThreadCount.Value = 2;
        await source.ImportAsync(file);
        Assert.That(sourceExtension.Settings.ThreadCount.Value, Is.EqualTo(16));
    }

    // The app keeps the language it started in, so the caller is told when an import changed it.
    [Test]
    public async Task An_import_names_the_language_exactly_when_it_changes_it()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        SettingsSyncFileTestProcess target = _world.Launch("PC-1");
        CultureInfo other = CultureInfo.GetCultureInfo(
            target.Configuration.ViewConfig.UICulture.Value.Name == "ja-JP" ? "en-US" : "ja-JP"
        );
        source.Configuration.ViewConfig.UICulture.Value = other;
        byte[] file = await source.ExportAsync();

        SettingsSyncFileImportResult first = await target.ImportAsync(file);
        SettingsSyncFileImportResult again = await target.ImportAsync(file);

        Assert.Multiple(() =>
        {
            Assert.That(target.Configuration.ViewConfig.UICulture.Value, Is.EqualTo(other));
            Assert.That(first.UICulture, Is.EqualTo(other));
            Assert.That(again.UICulture, Is.Null);
        });
    }

    // What a user set up on the PC a file comes from: something of every document that this assembly can build.
    private static void Customize(SettingsSyncFileTestProcess source)
    {
        EditorConfig editor = source.Configuration.EditorConfig;
        editor.TimelineLayerSize.Value = TimelineLayerSize.Large;
        editor.SeekOnTimelineClick.Value = false;
        editor.FrameCacheMaxSize.Value = 1234;
        source.Configuration.AiAgentConfig.DefaultPermissionMode.Value = "FullAccess";
        source.Process.Commands.ChangeKeyGesture(
            source.Process.Command,
            KeyGesture.Parse("Ctrl+J"),
            OSPlatform.Windows
        );
        source.Palettes.AddPalette(PaletteScope.User, s_brand);
        source.SetPins(FontPins, "Noto Sans", "Inter");
        source.Profile.AddBookmark(s_docs, "Docs");
        source.Profile.UpdateSettings(BrowserSearchEngine.Bing, false, true);
        source.Layouts.Save("Editing", Layout("editing"));
    }

    // That what Customize set of the settings every PC shares, of the shortcuts and of the lists is here.
    private static void AssertCustomized(SettingsSyncFileTestProcess process)
    {
        Assert.That(process.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(TimelineLayerSize.Large));
        Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
        Assert.That(process.Process.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
        Assert.That(process.UserPalettes, Is.EqualTo(new[] { s_brand }));
        Assert.That(process.Pins(FontPins), Is.EqualTo(new[] { "Noto Sans", "Inter" }));
        Assert.That(process.Profile.Bookmarks, Is.EqualTo(new[] { new BrowserBookmark(s_docs.AbsoluteUri, "Docs") }));
        Assert.That(process.Profile.Engine, Is.EqualTo(BrowserSearchEngine.Bing));
        Assert.That(process.Profile.SuggestionsEnabled, Is.False);
        Assert.That(process.LayoutNames, Is.EqualTo(new[] { "Editing" }));
        Assert.That(JsonNode.DeepEquals(process.Layouts.Find("Editing")?.Layout, Layout("editing")), Is.True);
    }

    private static JsonObject Layout(string id) =>
        new()
        {
            ["DockLayout"] = new JsonObject { ["$type"] = "root", ["id"] = id },
        };

    // Everything a file would hold of the PC now, without the header, which has the time.
    private static async Task<string> DocumentsAsync(SettingsSyncFileTestProcess process) =>
        (await process.ExportJsonAsync())["documents"]!.ToJsonString();

    // A section of the settings as settings.json writes it.
    private static JsonObject SavedSection(SettingsSyncFileTestProcess process, string name) =>
        CoreSerializer.SerializeToJsonObject(
            process.Configuration.Sections.Single(section => section.Key == name).Config
        );

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    // A document that syncs and takes no part in a file, as the templates of #5223.
    private sealed class CloudOnlyDocument(string name) : SettingsSyncDocument
    {
        public JsonObject Local { get; } = new() { ["mine"] = 1 };

        public int Applies { get; private set; }

        public override string Name => name;

        public override JsonObject CaptureLocal() => (JsonObject)Local.DeepClone();

        public override JsonObject Merge(
            JsonObject? cloud,
            JsonObject local,
            IReadOnlyList<SettingsSyncOutboxEntry> pending,
            SettingsSyncMergeContext context
        )
        {
            JsonObject content = CopyOrCreate(cloud);
            content["values"] = local.DeepClone();
            return content;
        }

        public override SettingsSyncApplyResult Apply(
            JsonObject content,
            SettingsSyncMergeContext context,
            IReadOnlySet<string> keep
        )
        {
            Applies++;
            return SettingsSyncApplyResult.None;
        }
    }

    // A stream of spaces that never ends and does not know its length.
    private sealed class EndlessStream : Stream
    {
        public long TotalRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Fill((byte)' ');
            TotalRead += count;
            return count;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
