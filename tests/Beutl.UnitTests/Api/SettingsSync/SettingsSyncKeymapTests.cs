using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Api.Services;

namespace Beutl.UnitTests.Api.SettingsSync;

// What settings sync needs from the shortcut store: read every synced platform's overrides, replace them, and apply them
// to registered commands at runtime.
[TestFixture]
public sealed class SettingsSyncKeymapTests
{
    private static readonly string s_windowsKey = $"{OSPlatform.Windows}/{SettingsSyncTestCommands.CommandId}";
    private static readonly string s_linuxKey = $"{OSPlatform.Linux}/{SettingsSyncTestCommands.CommandId}";

    [Test]
    public void Overrides_are_keyed_by_the_platform_as_OSPlatform_spells_it()
    {
        // An older file spells the platform in another case, and stores one gesture without an array.
        var store = new ContextCommandSettingsStore(new JsonObject
        {
            ["windows"] = new JsonObject { [SettingsSyncTestCommands.CommandId] = "Ctrl+J" },
            [OSPlatform.Linux.ToString()] = new JsonObject { [SettingsSyncTestCommands.CommandId] = new JsonArray("Ctrl+L", null) },
            ["FREEBSD"] = new JsonObject { [SettingsSyncTestCommands.CommandId] = new JsonArray("Ctrl+F") },
        }, persist: false);

        Dictionary<string, JsonArray> overrides = store.GetSyncedOverrides();

        Assert.Multiple(() =>
        {
            Assert.That(overrides.Keys, Is.EquivalentTo(new[] { s_windowsKey, s_linuxKey }));
            Assert.That(SettingsSyncTestCommands.Gestures(overrides[s_windowsKey]), Is.EqualTo(new[] { "Ctrl+J" }));
            Assert.That(SettingsSyncTestCommands.Gestures(overrides[s_linuxKey]), Is.EqualTo(new[] { "Ctrl+L", null }));
        });
    }

    [Test]
    public void Replacing_the_overrides_keeps_the_platforms_sync_does_not_carry_and_records_nothing()
    {
        var store = new ContextCommandSettingsStore(new JsonObject
        {
            ["Windows"] = new JsonObject { ["other.command"] = new JsonArray("Ctrl+O") },
            ["FREEBSD"] = new JsonObject { [SettingsSyncTestCommands.CommandId] = new JsonArray("Ctrl+F") },
        }, persist: false);
        int edits = 0;
        store.OverridesChanged += (_, _) => edits++;

        store.ReplaceSyncedOverrides(new Dictionary<string, JsonArray> { [s_linuxKey] = new JsonArray("Ctrl+L") });

        Assert.Multiple(() =>
        {
            Assert.That(store.GetSyncedOverrides().Keys, Is.EqualTo(new[] { s_linuxKey }));
            Assert.That(store.Restore(SettingsSyncTestCommands.CommandId).Select(saved => saved.Platform),
                Is.EqualTo(new[] { OSPlatform.Linux }));
            Assert.That(edits, Is.Zero);
        });

        store.Save(SettingsSyncTestCommands.CommandId, [KeyGesture.Parse("Ctrl+W")], OSPlatform.Windows);
        Assert.That(edits, Is.EqualTo(1));
    }

    [Test]
    public void Registered_commands_take_replaced_overrides_at_runtime()
    {
        var store = new ContextCommandSettingsStore([], persist: false);
        var manager = new ContextCommandManager(store, new Beutl.Services.NotificationService());
        manager.Register(new SettingsSyncTestCommands());
        ContextCommandEntry entry = manager.GetDefinitions<SettingsSyncTestCommands>().Single();
        int changes = 0;
        manager.GesturesChanged += (_, _) => changes++;

        store.ReplaceSyncedOverrides(new Dictionary<string, JsonArray> { [s_windowsKey] = new JsonArray("Ctrl+J", "Ctrl+M") });
        manager.ReapplySavedGestures();
        KeyGesture?[] replaced = Windows(entry);

        store.ReplaceSyncedOverrides(new Dictionary<string, JsonArray>());
        manager.ReapplySavedGestures();
        KeyGesture?[] reset = Windows(entry);
        // Nothing changed this time, so nothing is raised.
        manager.ReapplySavedGestures();

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J"), KeyGesture.Parse("Ctrl+M") }));
            Assert.That(reset, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+K") }));
            Assert.That(changes, Is.EqualTo(2));
        });
    }

    private static KeyGesture?[] Windows(ContextCommandEntry entry)
        => [.. entry.KeyGestures.Where(gesture => gesture.Platform == OSPlatform.Windows).Select(gesture => gesture.KeyGesture)];
}
