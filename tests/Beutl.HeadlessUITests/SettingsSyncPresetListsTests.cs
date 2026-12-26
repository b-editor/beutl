using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services.SettingsSync;
using Beutl.Collections;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.HeadlessUITests;

// The lists that show the dock layouts and the output presets (#5191), while a sync changes them: the View menu's
// "Apply Dock Layout" and the Output tab's preset picker. Both follow their store, so neither needs a restart.
[TestFixture, NonParallelizable]
public sealed class SettingsSyncPresetListsTests
{
    private const string Account = SettingsSyncTestEnvironment.Account;

    [AvaloniaTest]
    public async Task The_open_layout_menu_and_preset_picker_show_what_a_sync_changed()
    {
        var server = new FakeSettingsSyncServer();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
        string scratch = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"settings-sync-lists-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);

        // The other environment: stores of its own.
        DockLayoutPresetService otherLayouts = DockLayoutPresetTests.NewService();
        (OutputPresetSyncStore otherStore, OutputPresetService otherPresets) = NewPresets(
            Path.Combine(scratch, "other.json")
        );
        using var other = new SettingsSyncTestProcess(
            server,
            Path.Combine(scratch, "other-home"),
            "PC-1",
            additionalDocuments:
            [
                new SettingsSyncDockLayoutsDocument(otherLayouts),
                new SettingsSyncOutputPresetsDocument(otherStore),
            ]
        );
        other.SignIn(Account);

        // This environment: the app's layouts, which the menu follows, and presets a picker is open on.
        DockLayoutPresetService layouts = DockLayoutPresetService.Instance;
        (OutputPresetSyncStore store, OutputPresetService presets) = NewPresets(Path.Combine(scratch, "here.json"));
        using var environment = new SettingsSyncTestEnvironment(
            server,
            time,
            "PC-2",
            additionalDocuments:
            [
                new SettingsSyncDockLayoutsDocument(layouts),
                new SettingsSyncOutputPresetsDocument(store),
            ]
        );
        IReadOnlyList<MainMenuItem> menu = TestShell
            .MainViewModel.MenuItems.Single(item => item.Header == Strings.View)
            .Items!.Single(item => item.Header == Strings.ApplyDockLayout)
            .Items!;
        using var picker = new OutputPickerViewModel(new CoreList<OutputProfileItem>(), presets.Items);

        try
        {
            await other.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
            await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

            DockLayoutPresetItem layout = otherLayouts.Save(
                "Synced layout",
                new JsonObject { ["DockLayout"] = new JsonObject() }
            )!;
            var preset = new OutputPresetItem(
                SceneOutputExtension.Instance,
                new JsonObject { ["Marker"] = "synced" },
                "Synced preset"
            );
            otherPresets.Items.Add(preset);
            otherPresets.SaveItems();
            await other.SyncAsync();
            await environment.Service.SyncNowAsync();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(menu.Select(item => item.Header), Does.Contain("Synced layout"));
                Assert.That(picker.PresetItems.Select(item => item.DisplayName), Does.Contain("Synced preset"));
            });

            otherLayouts.Rename(layout, "Renamed layout");
            otherPresets.Items.Remove(preset);
            otherPresets.SaveItems();
            await other.SyncAsync();
            await environment.Service.SyncNowAsync();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(
                    menu.Select(item => item.Header),
                    Does.Contain("Renamed layout").And.Not.Contain("Synced layout")
                );
                Assert.That(picker.PresetItems.Select(item => item.DisplayName), Does.Not.Contain("Synced preset"));
            });
        }
        finally
        {
            // The app's layouts outlive the test.
            foreach (
                DockLayoutPresetItem item in layouts
                    .Items.Where(item => item.Name.Value is "Synced layout" or "Renamed layout")
                    .ToArray()
            )
                layouts.Remove(item);
        }
    }

    // The app's own wiring, which every other test replaces with stores of its own: the service has both documents,
    // and the app's presets attach themselves to the store its output document reads, so that an edit of them is found.
    [AvaloniaTest]
    public void The_app_syncs_its_own_dock_layouts_and_output_presets()
    {
        SettingsSyncService? sync = TestShell.MainViewModel.SettingsSync;
        Assert.That(sync, Is.Not.Null);
        Assert.That(
            sync!.Documents,
            Does.Contain(SettingsSyncDockLayoutsDocument.DocumentName)
                .And.Contain(SettingsSyncOutputPresetsDocument.DocumentName)
        );

        OutputPresetService presets = OutputPresetService.Instance;
        string name = $"Wiring {Guid.NewGuid():N}";
        var preset = new OutputPresetItem(
            SceneOutputExtension.Instance,
            new JsonObject { ["Marker"] = "wiring" },
            name
        );
        var edits = new List<OutputPresetSyncChange>();
        void OnEdited(IReadOnlyList<OutputPresetSyncChange> changes) => edits.AddRange(changes);
        OutputPresetSyncStore.App.Edited += OnEdited;
        try
        {
            presets.Items.Add(preset);
            presets.SaveItems();

            Assert.Multiple(() =>
            {
                Assert.That(
                    edits.Select(edit => (edit.Key, Removed: edit.Value is null)),
                    Is.EqualTo(new[] { (OutputPresetSyncStore.KeyOf(name), false) })
                );
                // What the document captures is the loaded presets.
                Assert.That(
                    OutputPresetSyncStore.SyncedPresets(OutputPresetSyncStore.App.Read()!).Keys,
                    Does.Contain(OutputPresetSyncStore.KeyOf(name))
                );
            });
        }
        finally
        {
            presets.Items.Remove(preset);
            presets.SaveItems();
            OutputPresetSyncStore.App.Edited -= OnEdited;
        }
    }

    // Presets on a file of their own, loaded as after the Output tab was shown.
    private static (OutputPresetSyncStore Store, OutputPresetService Presets) NewPresets(string path)
    {
        // A platform preset in the file, so that the load makes none of the presets a new home starts with.
        new JsonArray(
            OutputPresetItem.ToJson(
                new OutputPresetItem(
                    SceneOutputExtension.Instance,
                    [],
                    Strings.Preset_YouTube_1080p60,
                    "Platform.YouTube_1080p60"
                )
            )
        ).JsonSave(path);
        var preferences = new SettingsSyncOutputPresetsTests.MemoryPreferences();
        var presets = new OutputPresetService(path, preferences);
        var store = new OutputPresetSyncStore(path, preferences, () => presets);
        store.Attach(presets);
        return (store, presets);
    }
}
