using System.Reflection;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Extensions.FFmpeg.PropertyEditors;

namespace Beutl.UnitTests.Api.SettingsSync;

// The "picker-pins" document (#5190) end to end against the in-memory server: each list of pinned names as one value.
[TestFixture]
public sealed class SettingsSyncPickerPinsTests
{
    private const string Account = SettingsSyncPinsBrowserTestWorld.Account;
    private const string PickerPins = SettingsSyncPinsBrowserTestWorld.PickerPins;
    private const string Fonts = "FontManager.PinnedItems";
    private const string Library = "LibraryService.PinnedItems";
    private const string VideoCodecs = "FFmpegEncoder.VideoCodec.PinnedItems";
    private const string Presets = "OutputPicker.PinnedPresets";
    private const string Blur = "[Beutl.Engine]Beutl.Graphics.Effects:Blur";

    private SettingsSyncPinsBrowserTestWorld _world = null!;

    [SetUp]
    public void SetUp() => _world = new SettingsSyncPinsBrowserTestWorld();

    [TearDown]
    public void TearDown() => _world.Dispose();

    // A list has no ids to merge by, so the list of the environment that syncs later replaces the other's. The lists
    // are separate values: a change of one leaves the others as they are.
    [Test]
    public async Task Two_environments_converge_and_the_later_syncs_list_wins()
    {
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        first.SetPins(Fonts, "Noto Sans JP", "Inter");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        Assert.That(second.Pins(Fonts), Is.EqualTo(new[] { "Noto Sans JP", "Inter" }));

        first.SetPins(Fonts, "Inter");
        first.SetPins(Library, Blur);
        second.SetPins(Fonts, "Noto Sans JP", "Inter", "Roboto");
        second.SetPins(Presets, "YouTube 1080p");
        await first.SyncAsync();
        Assert.That(_world.CloudPins(Fonts), Is.EqualTo(new[] { "Inter" }));
        await second.SyncAsync();
        await first.SyncAsync();

        string[] later = ["Noto Sans JP", "Inter", "Roboto"];
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudPins(Fonts), Is.EqualTo(later));
            Assert.That(first.Pins(Fonts), Is.EqualTo(later));
            Assert.That(second.Pins(Fonts), Is.EqualTo(later));
            Assert.That(second.Pins(Library), Is.EqualTo(new[] { Blur }));
            Assert.That(first.Pins(Presets), Is.EqualTo(new[] { "YouTube 1080p" }));
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Turning_sync_on_appends_the_names_the_cloud_lacks_whatever_the_choice(bool replaceCloud)
    {
        SettingsSyncEnableChoice choice = replaceCloud
            ? SettingsSyncEnableChoice.ReplaceCloud
            : SettingsSyncEnableChoice.UseCloud;
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        first.SetPins(Fonts, "Noto Sans JP", "Inter");
        first.SetPins(VideoCodecs, "libx264");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        second.SetPins(Fonts, "Roboto", "Inter", "Lato");
        second.SetPins(Presets, "YouTube 1080p");
        await second.Service.EnableAsync(choice);
        await first.SyncAsync();

        // The cloud's list, followed by the names only the second environment has.
        string[] union = ["Noto Sans JP", "Inter", "Roboto", "Lato"];
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudPins(Fonts), Is.EqualTo(union));
            Assert.That(first.Pins(Fonts), Is.EqualTo(union));
            Assert.That(second.Pins(Fonts), Is.EqualTo(union));
            Assert.That(second.Pins(VideoCodecs), Is.EqualTo(new[] { "libx264" }));
            Assert.That(first.Pins(Presets), Is.EqualTo(new[] { "YouTube 1080p" }));
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task An_apply_saves_the_pins_and_is_not_recorded()
    {
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        first.SetPins(Fonts, "Inter");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        int edits = 0;
        second.Preferences.Edited += _ => edits++;

        first.SetPins(Fonts, "Inter", "Roboto");
        await first.SyncAsync();
        int puts = _world.Puts(PickerPins);
        await second.SyncAsync();
        // Read before the next cycle, which would send a recorded apply and leave the outbox empty again.
        IReadOnlyList<SettingsSyncOutboxEntry> recorded = second.Outbox;
        // The same list again changes nothing.
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Pins(Fonts), Is.EqualTo(new[] { "Inter", "Roboto" }));
            Assert.That(second.SavedPins(Fonts), Is.EqualTo(new[] { "Inter", "Roboto" }));
            Assert.That(edits, Is.Zero);
            Assert.That(recorded, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(_world.Puts(PickerPins), Is.EqualTo(puts));
        });
    }

    // The cycle applies the list it pushed. A list changed during the push is in the outbox, so it stays as it is
    // here, and the next cycle sends it.
    [Test]
    public async Task A_list_changed_while_a_push_is_in_flight_survives_the_apply()
    {
        SettingsSyncPinsBrowserTestProcess process = await _world.LaunchAsync("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        bool edited = false;
        _world.Server.BeforePut = (_, name) =>
        {
            if (name == PickerPins && !edited)
            {
                edited = true;
                process.SetPins(Fonts, "Inter", "Roboto");
            }

            return Task.CompletedTask;
        };

        process.SetPins(Fonts, "Inter");
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudPins(Fonts), Is.EqualTo(new[] { "Inter" }));
            Assert.That(process.Pins(Fonts), Is.EqualTo(new[] { "Inter", "Roboto" }));
            Assert.That(process.OutboxKeys, Is.EqualTo(new[] { Fonts }));
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudPins(Fonts), Is.EqualTo(new[] { "Inter", "Roboto" }));
            Assert.That(process.Pins(Fonts), Is.EqualTo(new[] { "Inter", "Roboto" }));
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // The favorites are absolute paths, and the rest is how each environment last left its pickers.
    [Test]
    public async Task The_other_preferences_never_leave_the_machine()
    {
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        first.SetPins(Fonts, "Inter");
        first.Preferences.Set("FileBrowser.Favorites", "[\"/Users/someone/Videos\"]");
        first.Preferences.Set("ColorPalette.RecentColors", "[\"#FF112233\"]");
        first.Preferences.Set("OutputPicker.ShowPresets", false);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        second.Preferences.Set("OutputPicker.ShowPresets", true);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        first.Preferences.Set("FileBrowser.Favorites", "[\"/Users/someone/Music\"]");
        first.Preferences.Set("LibraryItemPicker.ShowTiles", false);
        first.Preferences.Set("OutputPicker.ShowPresets", true);
        Assert.That(first.Outbox, Is.Empty);
        first.SetPins(Fonts, "Inter", "Roboto");
        Assert.That(first.OutboxKeys, Is.EqualTo(new[] { Fonts }));
        await first.SyncAsync();
        await second.SyncAsync();

        JsonObject cloud = _world.Server.Read(Account, PickerPins)!;
        Assert.Multiple(() =>
        {
            Assert.That(
                cloud.Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "schema", SettingsSyncPickerPinsDocument.PinsProperty })
            );
            Assert.That(
                cloud[SettingsSyncPickerPinsDocument.PinsProperty]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(SettingsSyncPickerPinsDocument.Keys)
            );
            Assert.That(cloud.ToJsonString(), Does.Not.Contain("someone").And.Not.Contain("112233"));
            Assert.That(second.Pins(Fonts), Is.EqualTo(new[] { "Inter", "Roboto" }));
            Assert.That(second.Preferences.Get("FileBrowser.Favorites", "none"), Is.EqualTo("none"));
            Assert.That(second.Preferences.Get("OutputPicker.ShowPresets", false), Is.True);
        });
    }

    // What this build does not know stays in the cloud as it is, also after an edit made here.
    [Test]
    public async Task A_list_this_build_cannot_read_stays_in_the_cloud_and_is_not_applied()
    {
        SettingsSyncPinsBrowserTestProcess process = await _world.LaunchAsync("PC-1");
        process.SetPins(Fonts, "Inter");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _world.Server.Update(Account, PickerPins, content =>
        {
            JsonObject pins = content[SettingsSyncPickerPinsDocument.PinsProperty]!.AsObject();
            // Another form, a list with more than names in it, and a list of a picker this build does not have.
            pins[Fonts] = new JsonObject { ["names"] = new JsonArray("Roboto") };
            pins[Library] = new JsonArray(Blur, 5, null);
            pins["Future.PinnedItems"] = new JsonArray("Later");
        });
        JsonObject written = _world.Server.Read(Account, PickerPins)!;
        int puts = _world.Puts(PickerPins);

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Pins(Fonts), Is.EqualTo(new[] { "Inter" }));
            // Only names reach the preferences, which the pickers read as a list of names.
            Assert.That(process.Pins(Library), Is.EqualTo(new[] { Blur }));
            Assert.That(process.Preferences.Get("Future.PinnedItems", "none"), Is.EqualTo("none"));
            Assert.That(_world.Puts(PickerPins), Is.EqualTo(puts));
            Assert.That(JsonNode.DeepEquals(_world.Server.Read(Account, PickerPins), written), Is.True);
        });

        process.SetPins(Presets, "YouTube 1080p");
        await process.SyncAsync();

        JsonObject cloud = _world.Server.Read(Account, PickerPins)![
            SettingsSyncPickerPinsDocument.PinsProperty
        ]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudPins(Presets), Is.EqualTo(new[] { "YouTube 1080p" }));
            Assert.That(
                JsonNode.DeepEquals(cloud[Fonts], written[SettingsSyncPickerPinsDocument.PinsProperty]![Fonts]),
                Is.True
            );
            Assert.That(cloud[Library]!.AsArray(), Has.Count.EqualTo(3));
            Assert.That(cloud["Future.PinnedItems"]!.AsArray(), Has.Count.EqualTo(1));
        });
    }

    // The engine syncs a document only once the home has turned it on. A home where sync was on before a build added
    // this document has no state for it, so it starts off there, like any category the user did not turn on.
    [Test]
    public async Task A_home_where_sync_is_already_on_starts_with_the_new_documents_off()
    {
        string home = _world.NewHome();
        SettingsSyncPinsBrowserTestProcess before = await _world.LaunchAsync(home, "PC-1", withDocuments: false);
        await before.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        before.Dispose();

        SettingsSyncPinsBrowserTestProcess updated = await _world.LaunchAsync(home, "PC-1");
        int requests = _world.Server.Requests.Count;
        updated.SetPins(Fonts, "Inter");
        updated.Profile.AddBookmark(new Uri("https://docs.beutl.com/"), "Docs");
        await updated.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                updated.Service.Documents,
                Is.EqualTo(new[] { "settings", "keymap", PickerPins, SettingsSyncPinsBrowserTestWorld.Browser })
            );
            Assert.That(updated.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(updated.Status.EnabledDocuments, Is.EqualTo(new[] { "settings", "keymap" }));
            Assert.That(updated.Outbox, Is.Empty);
            Assert.That(
                _world.Server.Requests.Skip(requests),
                Has.None.EndsWith($" {PickerPins}").And.None.EndsWith($" {SettingsSyncPinsBrowserTestWorld.Browser}")
            );
            Assert.That(_world.Server.Read(Account, PickerPins), Is.Null);
            Assert.That(_world.Server.Read(Account, SettingsSyncPinsBrowserTestWorld.Browser), Is.Null);
        });

        // Turned on by itself, it syncs like any other and leaves the one still off alone.
        await updated.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, [PickerPins]);
        updated.SetPins(Fonts, "Inter", "Roboto");

        Assert.Multiple(() =>
        {
            Assert.That(updated.Status.EnabledDocuments, Is.EqualTo(new[] { "settings", "keymap", PickerPins }));
            Assert.That(_world.CloudPins(Fonts), Is.EqualTo(new[] { "Inter" }));
            Assert.That(updated.OutboxKeys, Is.EqualTo(new[] { Fonts }));
            Assert.That(_world.Server.Read(Account, SettingsSyncPinsBrowserTestWorld.Browser), Is.Null);
        });
    }

    // The pickers are in assemblies the document cannot reference, so it repeats their keys.
    [Test]
    public void The_keys_are_the_ones_the_pickers_write()
    {
        string?[] pickers =
        [
            PrivateConstant(typeof(FontFamilyPickerFlyoutViewModel), "PinnedItemsKey"),
            PrivateConstant(typeof(SelectLibraryItemDialogViewModel), "PinnedItemsKey"),
            CodecPickerViewModel.VideoCodecPinnedItemsKey,
            CodecPickerViewModel.AudioCodecPinnedItemsKey,
            OutputPickerOrder.PinnedProfilesKey,
            PrivateConstant(typeof(OutputPickerViewModel), "PinnedPresetsKey"),
        ];

        Assert.That(SettingsSyncPickerPinsDocument.Keys, Is.EqualTo(pickers));
    }

    private static string? PrivateConstant(Type type, string name) =>
        type.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue() as string;
}
