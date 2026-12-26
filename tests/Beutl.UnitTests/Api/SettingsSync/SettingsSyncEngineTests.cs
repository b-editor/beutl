using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;

namespace Beutl.UnitTests.Api.SettingsSync;

// Settings sync end to end against the in-memory server: homes are environments, and processes on one home share it.
[TestFixture]
public sealed class SettingsSyncEngineTests
{
    private const string Account = "user-1";
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Keymap = SettingsSyncKeymapDocument.DocumentName;
    private const string Environments = SettingsSyncEnvironmentsDocument.DocumentName;

    private readonly List<SettingsSyncTestProcess> _processes = [];
    private readonly List<string> _homes = [];
    private FakeSettingsSyncServer _server = null!;

    [SetUp]
    public void SetUp() => _server = new FakeSettingsSyncServer();

    [TearDown]
    public void TearDown()
    {
        foreach (SettingsSyncTestProcess process in _processes)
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
    public async Task Two_environments_converge_and_keep_their_own_PerEnvironment_values()
    {
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        first.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        second.Configuration.EditorConfig.FrameCacheMaxSize.Value = 999;
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            Assert.That(second.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(TimelineLayerSize.Large));
            Assert.That(second.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(999));
        });

        // A Shared edit reaches the other environment.
        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await first.SyncAsync();
        await second.SyncAsync();
        Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);

        // A PerEnvironment edit stays on its environment.
        second.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        await second.SyncAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(
                CloudOwnValue("Editor.FrameCacheMaxSize", first.EnvironmentId)!.GetValue<double>(),
                Is.EqualTo(1234)
            );
            Assert.That(
                CloudOwnValue("Editor.FrameCacheMaxSize", second.EnvironmentId)!.GetValue<double>(),
                Is.EqualTo(555)
            );
            Assert.That(CloudSlots("Editor.FrameCacheMaxSize").ContainsKey("default"), Is.False);
            Assert.That(second.SharedValues(), Is.EqualTo(first.SharedValues()));
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(second.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    // Two processes on one home share the outbox, but each records only what it changed itself. The stale one must catch
    // up instead of pushing the values it never saw change.
    [Test]
    public async Task Of_two_processes_on_one_home_the_stale_one_does_not_push_its_old_values()
    {
        string home = NewHome();
        SettingsSyncTestProcess current = Launch(home, "PC-1");
        SettingsSyncTestProcess stale = Launch(home, "PC-1");
        await current.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        current.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await current.SyncAsync();
        Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);

        // Another setting of the same section, in the process that never saw the edit above.
        Assert.That(stale.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
        stale.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        await stale.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            Assert.That(stale.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(CloudDefault("Editor.ClampResizeToOriginalLength")!.GetValue<bool>(), Is.False);
            Assert.That(current.Outbox, Is.Empty);
        });

        await current.SyncAsync();
        Assert.That(current.Configuration.EditorConfig.ClampResizeToOriginalLength.Value, Is.False);
    }

    [Test]
    public async Task A_conflicting_write_is_retried_from_the_read()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        int conflicts = 0;
        _server.BeforePut = (account, name) =>
        {
            // Another environment writes in between, twice.
            if (name == Settings && conflicts < 2)
            {
                conflicts++;
                _server.Update(account, Settings, content =>
                    content["values"]!["Terminal.FontSize"] = new JsonObject { ["default"] = 20 + conflicts }
                );
            }

            return Task.CompletedTask;
        };

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(conflicts, Is.EqualTo(2));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            // The other environment's write is kept, and applied here.
            Assert.That(CloudDefault("Terminal.FontSize")!.GetValue<int>(), Is.EqualTo(22));
            Assert.That(process.Configuration.TerminalConfig.FontSize.Value, Is.EqualTo(22));
            Assert.That(process.Outbox, Is.Empty);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    [Test]
    public async Task A_write_that_keeps_conflicting_gives_up_and_keeps_the_outbox()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _server.BeforePut = (account, name) =>
        {
            if (name == Settings)
                _server.Update(account, Settings, _ => { });
            return Task.CompletedTask;
        };
        int puts = _server.PutCount;

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_server.PutCount - puts, Is.EqualTo(1 + SettingsSyncService.MaxConflictRetries));
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Error));
            Assert.That(process.Status.Error, Is.EqualTo(SettingsSyncErrorKind.Conflict));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.True);
            Assert.That(process.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "Editor.SeekOnTimelineClick" }));
        });
    }

    // Another environment's "Delete synced data" leaves 404s. Refilling the cloud from here would undo it, so sync stops
    // and asks to be turned on again, deleting nothing here.
    [Test]
    public async Task A_deleted_document_stops_sync_and_deletes_nothing()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        process.Commands.ChangeKeyGesture(process.Command, KeyGesture.Parse("Ctrl+J"), OSPlatform.Windows);
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _server.DeleteAll(Account);

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Stopped));
            Assert.That(process.Status.StopReason, Is.EqualTo(SettingsSyncStopReason.CloudDataDeleted));
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(process.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
            Assert.That(process.Commands.HasCustomKeyGestures(process.Command, OSPlatform.Windows), Is.True);
            Assert.That(process.Outbox, Is.Not.Empty);
            Assert.That(_server.Read(Account, Environments), Is.Null);
            Assert.That(_server.Read(Account, Settings), Is.Null);
            Assert.That(_server.Read(Account, Keymap), Is.Null);
        });

        // Stopped, it neither records nor syncs.
        process.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        await process.SyncAsync();
        Assert.That(process.Outbox.Any(entry => entry.Key == "Editor.ClampResizeToOriginalLength"), Is.False);
        Assert.That(_server.Read(Account, Settings), Is.Null);
    }

    // The account may hold a document this build does not sync, such as one another version writes.
    [Test]
    public async Task A_cloud_document_this_build_does_not_sync_is_left_alone()
    {
        var content = new JsonObject { ["prompts"] = new JsonArray("a lighthouse at dusk") };
        _server.Write(Account, "prompt-library", content);
        long? revision = _server.RevisionOf(Account, "prompt-library");

        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            Assert.That(JsonNode.DeepEquals(_server.Read(Account, "prompt-library"), content), Is.True);
            Assert.That(_server.RevisionOf(Account, "prompt-library"), Is.EqualTo(revision));
            Assert.That(_server.Requests.Where(request => request.Contains("prompt-library")), Is.Empty);
        });
    }

    [Test]
    public async Task An_environment_another_one_removed_stops_and_does_not_come_back()
    {
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        await second.Service.RemoveEnvironmentAsync(first.EnvironmentId);
        Assert.Multiple(() =>
        {
            Assert.That(
                second.Service.GetEnvironments().Select(environment => environment.Id),
                Is.EqualTo(new[] { second.EnvironmentId })
            );
            Assert.That(CloudOwnValue("Editor.FrameCacheMaxSize", first.EnvironmentId), Is.Null);
        });

        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Status.StopReason, Is.EqualTo(SettingsSyncStopReason.EnvironmentRemoved));
            Assert.That(first.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(
                _server.Read(Account, Environments)!["environments"]!.AsObject().ContainsKey(first.EnvironmentId),
                Is.False
            );
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.True);
        });
    }

    [Test]
    public async Task Edits_made_while_signed_out_go_up_when_the_same_account_signs_in_again()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        process.SignOut();
        Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.SignedOut));

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        Assert.Multiple(() =>
        {
            Assert.That(process.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "Editor.SeekOnTimelineClick" }));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.True);
        });

        Task before = process.Service.LastTriggeredSync;
        process.SignIn(Account);
        Task signedIn = process.Service.LastTriggeredSync;
        await signedIn;

        Assert.Multiple(() =>
        {
            Assert.That(signedIn, Is.Not.SameAs(before));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            Assert.That(process.Outbox, Is.Empty);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    [Test]
    public async Task Another_account_drops_the_edits_and_turns_sync_off()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        process.SignOut();
        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;

        process.SignIn("user-2");
        await process.Service.LastTriggeredSync;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
            Assert.That(process.Outbox, Is.Empty);
            Assert.That(_server.Read("user-2", Settings), Is.Null);
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.True);
        });
    }

    [Test]
    public async Task A_copied_home_syncs_as_a_new_environment()
    {
        string original = NewHome();
        SettingsSyncTestProcess first = Launch(original, "PC-1");
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        string copy = NewHome();
        CopyDirectory(original, copy);
        SettingsSyncTestProcess copied = Launch(copy, "PC-1");
        Assert.That(copied.EnvironmentId, Is.Not.EqualTo(first.EnvironmentId));

        copied.Configuration.EditorConfig.FrameCacheMaxSize.Value = 777;
        await copied.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(copied.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(
                _server.Read(Account, Environments)!["environments"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { first.EnvironmentId, copied.EnvironmentId })
            );
            Assert.That(
                CloudOwnValue("Editor.FrameCacheMaxSize", first.EnvironmentId)!.GetValue<double>(),
                Is.EqualTo(1234)
            );
            Assert.That(
                CloudOwnValue("Editor.FrameCacheMaxSize", copied.EnvironmentId)!.GetValue<double>(),
                Is.EqualTo(777)
            );
        });
    }

    // A shortcut reset on one environment is gone from the cloud, so it is reset on the other too, at runtime.
    [Test]
    public async Task Shortcuts_are_applied_and_reset_at_runtime()
    {
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        int changes = 0;
        second.Commands.GesturesChanged += (_, _) => changes++;

        first.Commands.ChangeKeyGesture(first.Command, KeyGesture.Parse("Ctrl+J"), OSPlatform.Windows);
        await first.SyncAsync();
        await second.SyncAsync();

        string key = $"{OSPlatform.Windows}/{SettingsSyncTestCommands.CommandId}";
        Assert.Multiple(() =>
        {
            Assert.That(
                SettingsSyncTestCommands.Gestures(_server.Read(Account, Keymap)!["entries"]![key]),
                Is.EqualTo(new[] { "Ctrl+J" })
            );
            Assert.That(second.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
            Assert.That(second.Commands.HasCustomKeyGestures(second.Command, OSPlatform.Windows), Is.True);
            Assert.That(changes, Is.EqualTo(1));
        });

        first.Commands.ResetKeyGestures(first.Command, OSPlatform.Windows);
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_server.Read(Account, Keymap)!["entries"]!.AsObject().ContainsKey(key), Is.False);
            Assert.That(second.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+K") }));
            Assert.That(second.Commands.HasCustomKeyGestures(second.Command, OSPlatform.Windows), Is.False);
            Assert.That(changes, Is.EqualTo(2));
        });
    }

    // Using the cloud takes this platform's shortcuts from it only when it has some. Where only Windows has synced, the
    // cloud says nothing about a Mac's, so they go up, as every shortcut does to an empty cloud, instead of being reset.
    [Test]
    public async Task Using_the_cloud_takes_this_platforms_shortcuts_only_when_the_cloud_has_some()
    {
        string windowsKey = $"{OSPlatform.Windows}/{SettingsSyncTestCommands.CommandId}";
        string macKey = $"{OSPlatform.OSX}/{SettingsSyncTestCommands.CommandId}";
        SettingsSyncTestProcess windows = Launch(NewHome(), "PC-1");
        windows.Commands.ChangeKeyGesture(windows.Command, KeyGesture.Parse("Ctrl+J"), OSPlatform.Windows);
        await windows.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncTestProcess mac = Launch(NewHome(), "Mac-1", OSPlatform.OSX);
        mac.Commands.ChangeKeyGesture(mac.Command, KeyGesture.Parse("Ctrl+M"), OSPlatform.OSX);
        await mac.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            // The Mac keeps its shortcut, at runtime too, and it goes up; Windows' comes down from the cloud.
            Assert.That(mac.GesturesOn(OSPlatform.OSX), Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+M") }));
            Assert.That(CloudShortcuts().Select(pair => pair.Key), Is.EquivalentTo(new[] { windowsKey, macKey }));
            Assert.That(mac.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
        });

        // Now that the cloud has a Mac's shortcuts, another Mac that uses the cloud takes them in place of all its own.
        SettingsSyncTestProcess secondMac = Launch(NewHome(), "Mac-2", OSPlatform.OSX);
        secondMac.Commands.ChangeKeyGesture(secondMac.Command, KeyGesture.Parse("Ctrl+N"), OSPlatform.OSX);
        secondMac.Commands.SettingsStore.Save("other.command", [KeyGesture.Parse("Ctrl+O")], OSPlatform.OSX);
        await secondMac.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            Assert.That(secondMac.GesturesOn(OSPlatform.OSX), Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+M") }));
            Assert.That(
                secondMac.Commands.SettingsStore.GetSyncedOverrides().Keys,
                Is.EquivalentTo(new[] { windowsKey, macKey })
            );
            Assert.That(CloudShortcuts().Select(pair => pair.Key), Is.EquivalentTo(new[] { windowsKey, macKey }));
            Assert.That(SettingsSyncTestCommands.Gestures(CloudShortcuts()[macKey]), Is.EqualTo(new[] { "Ctrl+M" }));
        });
    }

    // A new document starts at a random revision, so only the server's answers say what it is.
    [Test]
    public async Task This_home_keeps_the_revisions_the_server_gave()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        SettingsSyncStateFile state = process.Store.Locked(process.Store.ReadState);
        Assert.Multiple(() =>
        {
            foreach (string name in new[] { Environments, Settings, Keymap })
            {
                Assert.That(state.Documents[name].Revision, Is.EqualTo(_server.RevisionOf(Account, name)), name);
                Assert.That(
                    process.Store.Locked(() => process.Store.ReadDocument(name))!.Revision,
                    Is.EqualTo(_server.RevisionOf(Account, name)),
                    name
                );
            }

            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    [Test]
    public async Task An_edit_goes_up_one_debounce_after_the_first_edit()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        int puts = _server.PutCount;

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        process.Time.Advance(SettingsSyncService.DebounceDelay - TimeSpan.FromMilliseconds(1));
        // A later edit joins the window the first one opened.
        process.Configuration.TerminalConfig.FontSize.Value = 18;
        Assert.That(_server.PutCount, Is.EqualTo(puts));

        process.Time.Advance(TimeSpan.FromMilliseconds(1));
        await process.Service.LastTriggeredSync;

        Assert.Multiple(() =>
        {
            Assert.That(_server.PutCount, Is.EqualTo(puts + 1));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            Assert.That(CloudDefault("Terminal.FontSize")!.GetValue<int>(), Is.EqualTo(18));
        });
    }

    [Test]
    public async Task A_language_change_from_another_environment_raises_an_event()
    {
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        var raised = new List<CultureInfo>();
        second.Service.UICultureChangedBySync += (_, culture) => raised.Add(culture);
        string target = first.Configuration.ViewConfig.UICulture.Value.Name == "ja-JP" ? "en-US" : "ja-JP";

        first.Configuration.ViewConfig.UICulture.Value = CultureInfo.GetCultureInfo(target);
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Configuration.ViewConfig.UICulture.Value.Name, Is.EqualTo(target));
            Assert.That(raised.Select(culture => culture.Name), Is.EqualTo(new[] { target }));
        });
    }

    [Test]
    public async Task A_value_this_build_cannot_read_stays_in_the_cloud()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _server.Update(Account, Settings, content =>
        {
            content["values"]!["Editor.SeekOnTimelineClick"] = new JsonObject { ["default"] = "a newer build's value" };
            content["values"]!["Editor.SettingOfANewerBuild"] = new JsonObject { ["default"] = 1 };
        });

        await process.SyncAsync();
        int puts = _server.PutCount;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(
                CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<string>(),
                Is.EqualTo("a newer build's value")
            );
            Assert.That(CloudDefault("Editor.SettingOfANewerBuild")!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(_server.PutCount, Is.EqualTo(puts));
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    // The server writes every document again, so a number can come back as other text with the same value.
    [Test]
    public async Task A_number_written_differently_is_no_change()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        process.Configuration.EditorConfig.FrameCacheMaxSize.Value = 2048;
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _server.Update(Account, Settings, content =>
            content["values"]!["Editor.FrameCacheMaxSize"]!["environments"]![process.EnvironmentId] = JsonNode.Parse(
                "2.048E3"
            )
        );
        int changes = 0;
        process.Configuration.ConfigurationChanged += (_, _) => changes++;
        int puts = _server.PutCount;

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_server.PutCount, Is.EqualTo(puts));
            Assert.That(changes, Is.Zero);
            Assert.That(process.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(2048));
        });
    }

    [Test]
    public async Task A_document_over_the_size_limit_stops_alone()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _server.MaxContentBytes = SettingsSyncJson.ContentBytes(_server.Read(Account, Settings)!) + 1;

        process.Configuration.ViewConfig.CustomAccentColor.Value = new string('a', 64);
        process.Commands.ChangeKeyGesture(process.Command, KeyGesture.Parse("Ctrl+J"), OSPlatform.Windows);
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Error));
            Assert.That(process.Status.Error, Is.EqualTo(SettingsSyncErrorKind.TooLarge));
            Assert.That(process.Status.ErrorDocument, Is.EqualTo(Settings));
            Assert.That(process.Status.EnabledDocuments, Is.EqualTo(new[] { Keymap }));
            // The shortcuts still went up.
            Assert.That(_server.Read(Account, Keymap)!["entries"]!.AsObject().Count, Is.EqualTo(1));
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task Delete_synced_data_empties_the_cloud_and_turns_sync_off_here()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        Assert.That((await process.Service.GetCloudSummaryAsync()).HasData, Is.True);

        await process.Service.DeleteCloudDataAsync();
        SettingsSyncCloudSummary summary = await process.Service.GetCloudSummaryAsync();

        Assert.Multiple(() =>
        {
            Assert.That(summary.HasData, Is.False);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
        });
    }

    [Test]
    public async Task Per_key_actions_write_only_this_environments_value_or_every_environment_on_purpose()
    {
        const string Key = "Editor.SeekOnTimelineClick";
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        // Split on the second environment, then edit there: the edit stays there.
        await second.Service.SplitForThisEnvironmentAsync(Key);
        second.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await second.SyncAsync();
        await first.SyncAsync();

        SettingsSyncKeyValues values = first.Service.GetKeyValues(Key)!;
        Assert.Multiple(() =>
        {
            Assert.That(first.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(values.Default!.GetValue<bool>(), Is.True);
            Assert.That(values.EnvironmentValues[second.EnvironmentId]!.GetValue<bool>(), Is.False);
            Assert.That(
                values.TryGetEffectiveValue(second.EnvironmentId, out JsonNode? effective)
                    && !effective!.GetValue<bool>()
            );
        });

        // Use the default again on the second environment.
        await second.Service.UseDefaultAsync(Key);
        Assert.Multiple(() =>
        {
            Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(CloudSlots(Key).ContainsKey("environments"), Is.False);
        });

        // Set every environment to one value from the first.
        await second.Service.SplitForThisEnvironmentAsync(Key);
        await first.Service.SetEveryEnvironmentAsync(Key, false);
        await second.SyncAsync();
        Assert.Multiple(() =>
        {
            Assert.That(first.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(CloudSlots(Key).ContainsKey("environments"), Is.False);
        });
    }

    // The Settings dialog reads the settings of a page together (#5166): the outbox is laid over all of them at once,
    // which must give each key what a read of that key alone gives.
    [Test]
    public async Task Reading_keys_together_returns_what_reading_each_key_alone_returns()
    {
        const string DefaultKey = "Editor.SeekOnTimelineClick";
        const string OwnKey = "Editor.ClampResizeToOriginalLength";
        const string EveryKey = "Editor.AutoAdjustSceneDuration";
        const string GivenUpKey = "Editor.SwapTimelineScrollDirection";
        const string PerEnvironmentKey = "Editor.FrameCacheMaxSize";
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        // In the cloud: the second environment's own value of two keys, and the first's own value of a third.
        await second.Service.SplitForThisEnvironmentAsync(DefaultKey);
        await second.Service.SplitForThisEnvironmentAsync(EveryKey);
        await first.Service.SplitForThisEnvironmentAsync(GivenUpKey);

        // Signed out, the edits stay in the outbox: one in each slot, and one that removes an own value.
        first.SignOut();
        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        first.Service.EditScope = SettingsSyncEditScope.ThisEnvironment;
        first.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        first.Service.EditScope = SettingsSyncEditScope.Auto;
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 4321;
        await first.Service.SetEveryEnvironmentAsync(EveryKey, false);
        await first.Service.UseDefaultAsync(GivenUpKey);
        Assert.That(
            first.Outbox.Select(entry => (entry.Key, entry.Slot, entry.Removed)),
            Is.EquivalentTo(
                new[]
                {
                    (DefaultKey, SettingsSyncSlot.Default, false),
                    (OwnKey, SettingsSyncSlot.Environment, false),
                    (PerEnvironmentKey, SettingsSyncSlot.Environment, false),
                    (EveryKey, SettingsSyncSlot.Every, false),
                    (GivenUpKey, SettingsSyncSlot.Environment, true),
                }
            )
        );

        // Every setting of this build, synced or not, and one it does not know.
        string[] keys = [.. SettingsSyncScopes.All.Keys, "Editor.NoSuchSetting"];
        IReadOnlyDictionary<string, SettingsSyncKeyValues> together = first.Service.GetKeyValues(keys);

        Assert.Multiple(() =>
        {
            foreach (string key in keys)
            {
                SettingsSyncKeyValues? alone = first.Service.GetKeyValues(key);
                Assert.That(
                    together.TryGetValue(key, out SettingsSyncKeyValues? value) ? Describe(value) : null,
                    Is.EqualTo(alone is null ? null : Describe(alone)),
                    key
                );
            }

            Assert.That(
                together,
                Has.Count.EqualTo(SettingsSyncScopes.All.Values.Count(scope => scope != SettingSyncScope.NotSynced))
            );
            Assert.That(together.ContainsKey("Editor.LastMediaDirectory"), Is.False, "Not synced.");

            // The pending default, beside the own value the other environment has in the cloud.
            Assert.That(together[DefaultKey].Default!.GetValue<bool>(), Is.False);
            Assert.That(together[DefaultKey].EnvironmentValues.Keys, Is.EqualTo(new[] { second.EnvironmentId }));
            // This environment's pending own value, over the default it leaves alone.
            Assert.That(together[OwnKey].Default!.GetValue<bool>(), Is.True);
            Assert.That(together[OwnKey].EnvironmentValues[first.EnvironmentId]!.GetValue<bool>(), Is.False);
            Assert.That(together[PerEnvironmentKey].HasDefault, Is.False);
            Assert.That(
                together[PerEnvironmentKey].EnvironmentValues[first.EnvironmentId]!.GetValue<double>(),
                Is.EqualTo(4321)
            );
            // The pending value for every environment drops the other environment's own value.
            Assert.That(together[EveryKey].Default!.GetValue<bool>(), Is.False);
            Assert.That(together[EveryKey].EnvironmentValues, Is.Empty);
            // The own value this environment gave up.
            Assert.That(together[GivenUpKey].HasDefault, Is.True);
            Assert.That(together[GivenUpKey].EnvironmentValues, Is.Empty);
        });
    }

    [Test]
    public async Task Renaming_this_environment_reaches_the_cloud_and_lastSyncAt_is_written_hourly()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        DateTimeOffset? registered = Entry(process)["lastSyncAt"]!.GetValue<DateTimeOffset>();

        await process.Service.RenameEnvironmentAsync("Studio");
        process.Time.Advance(TimeSpan.FromMinutes(30));
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Entry(process)["name"]!.GetValue<string>(), Is.EqualTo("Studio"));
            Assert.That(process.Service.GetEnvironments().Single().Name, Is.EqualTo("Studio"));
            Assert.That(Entry(process)["lastSyncAt"]!.GetValue<DateTimeOffset>(), Is.EqualTo(registered));
        });

        process.Time.Advance(TimeSpan.FromMinutes(31));
        await process.SyncAsync();
        Assert.That(Entry(process)["lastSyncAt"]!.GetValue<DateTimeOffset>(), Is.EqualTo(process.Time.GetUtcNow()));
    }

    // Entries a stopped sync left in the outbox must not keep keys from taking the cloud's values when it is turned on
    // again, nor split a key.
    [Test]
    public async Task Turning_sync_on_again_settles_by_the_choice_whatever_the_outbox_held()
    {
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _server.DeleteAll(Account);
        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        first.Service.EditScope = SettingsSyncEditScope.ThisEnvironment;
        first.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        first.Service.EditScope = SettingsSyncEditScope.Auto;
        await first.SyncAsync();
        Assert.That(first.Status.StopReason, Is.EqualTo(SettingsSyncStopReason.CloudDataDeleted));
        Assert.That(first.Outbox, Has.Count.EqualTo(2));

        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            Assert.That(first.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(first.Configuration.EditorConfig.ClampResizeToOriginalLength.Value, Is.True);
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(first.Store.Locked(first.Store.ReadState).SplitKeys, Is.Empty);
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    [Test]
    public async Task An_edit_made_while_a_push_is_in_flight_survives_it()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        bool edited = false;
        _server.BeforePut = (_, name) =>
        {
            // The key being pushed changes again, and another key changes, before the write lands.
            if (name == Settings && !edited)
            {
                edited = true;
                process.Configuration.EditorConfig.SeekOnTimelineClick.Value = true;
                process.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
            }

            return Task.CompletedTask;
        };

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                process.Outbox.Select(entry => (entry.Key, entry.Value!.GetValue<bool>())),
                Is.EquivalentTo(
                    new[] { ("Editor.SeekOnTimelineClick", true), ("Editor.ClampResizeToOriginalLength", false) }
                )
            );
            // The cloud has the value the push carried; here keeps the newer ones.
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(process.Configuration.EditorConfig.ClampResizeToOriginalLength.Value, Is.False);
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.True);
            Assert.That(CloudDefault("Editor.ClampResizeToOriginalLength")!.GetValue<bool>(), Is.False);
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // The outbox is read again right before an apply: an edit made after the push was committed is in it by then.
    [Test]
    public async Task An_edit_made_just_before_an_apply_survives_it()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        bool armed = false;
        _server.BeforePut = (_, name) =>
        {
            // Armed while the write is on its way, so that the edit lands on the dispatch that applies the result.
            if (name == Settings && !armed)
            {
                armed = true;
                process.BeforeNextUiAction = () =>
                    process.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
            }

            return Task.CompletedTask;
        };

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(armed, Is.True);
            Assert.That(process.Configuration.EditorConfig.ClampResizeToOriginalLength.Value, Is.False);
            Assert.That(
                process.Outbox.Select(entry => entry.Key),
                Is.EqualTo(new[] { "Editor.ClampResizeToOriginalLength" })
            );
            Assert.That(CloudDefault("Editor.ClampResizeToOriginalLength")!.GetValue<bool>(), Is.True);
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudDefault("Editor.ClampResizeToOriginalLength")!.GetValue<bool>(), Is.False);
            Assert.That(process.Configuration.EditorConfig.ClampResizeToOriginalLength.Value, Is.False);
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // A document that needs no write makes no request after its read, so nothing else stops a cycle whose account is no
    // longer the one signed in. What it would apply here belongs to the other account by then, the prompt library above
    // all.
    [Test]
    public async Task A_cycle_applies_nothing_once_another_account_has_signed_in()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        // Another environment changed a setting, which a cycle applies here.
        _server.Update(Account, Settings, content =>
            content["values"]!["Editor.SeekOnTimelineClick"]!["default"] = false
        );
        // The other account signs in after the cycle read the document and before it captures what is here.
        process.BeforeNextUiAction = () => process.SignIn("user-2");

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
        });
    }

    // Nor does such a cycle keep its document as what this home knows of the cloud: turning sync off for the other
    // account forgot it, and the per-setting values are read from it whoever is signed in.
    [Test]
    public async Task A_cycle_keeps_nothing_of_its_document_once_another_account_has_signed_in()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        bool switched = false;
        _server.BeforePut = (_, name) =>
        {
            // The write is on its way when the other account signs in.
            if (name == Settings && !switched)
            {
                switched = true;
                process.SignIn("user-2");
            }

            return Task.CompletedTask;
        };

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(switched, Is.True);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
            Assert.That(process.Service.GetKeyValues("Editor.SeekOnTimelineClick")!.HasDefault, Is.False);
        });
    }

    // Two processes on one home share environment.json: the one that did not rename must not write its old name back.
    [Test]
    public async Task A_rename_holds_when_another_process_on_the_home_syncs()
    {
        string home = NewHome();
        SettingsSyncTestProcess renaming = Launch(home, "PC-1");
        SettingsSyncTestProcess other = Launch(home, "PC-1");
        await renaming.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        await renaming.Service.RenameEnvironmentAsync("Studio");
        Assert.That(Entry(renaming)["name"]!.GetValue<string>(), Is.EqualTo("Studio"));

        await other.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(other.EnvironmentId, Is.EqualTo(renaming.EnvironmentId));
            Assert.That(Entry(renaming)["name"]!.GetValue<string>(), Is.EqualTo("Studio"));
            Assert.That(other.Service.EnvironmentName, Is.EqualTo("Studio"));
        });
    }

    private JsonObject Entry(SettingsSyncTestProcess process) =>
        _server.Read(Account, Environments)!["environments"]![process.EnvironmentId]!.AsObject();

    // A key's values as text: the nodes of two reads are never the same objects.
    private static string Describe(SettingsSyncKeyValues values) =>
        $"{values.Key} {values.Scope} {values.ThisEnvironmentId} "
        + $"default={(values.HasDefault ? values.Default?.ToJsonString() ?? "null" : "none")} "
        + string.Join(
            ", ",
            values
                .EnvironmentValues.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}={pair.Value?.ToJsonString() ?? "null"}")
        );

    private SettingsSyncTestProcess Launch(string home, string machineName, OSPlatform? platform = null)
    {
        var process = new SettingsSyncTestProcess(_server, home, machineName, platform);
        _processes.Add(process);
        process.SignIn(Account);
        return process;
    }

    private string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        return home;
    }

    private JsonObject CloudSlots(string key) => _server.Read(Account, Settings)!["values"]![key]!.AsObject();

    private JsonNode? CloudDefault(string key) => CloudSlots(key)["default"];

    private JsonNode? CloudOwnValue(string key, string environmentId) =>
        _server.Read(Account, Settings)!["values"]![key]?["environments"]?[environmentId];

    private JsonObject CloudShortcuts() => _server.Read(Account, Keymap)!["entries"]!.AsObject();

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
}
