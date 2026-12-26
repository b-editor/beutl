using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Api.Services.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// The light cycle of settings sync (#5189): what it asks the server for, when the main window and the timer start one,
// and that it still applies, uploads and stops as a full cycle does.
[TestFixture]
public sealed class SettingsSyncLightCycleTests
{
    private const string Account = "user-1";
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Keymap = SettingsSyncKeymapDocument.DocumentName;
    private const string Environments = SettingsSyncEnvironmentsDocument.DocumentName;
    private const string SharedKey = "Editor.SeekOnTimelineClick";
    private const string List = "LIST";

    private static readonly string[] s_everyDocument = [$"GET {Environments}", $"GET {Settings}", $"GET {Keymap}"];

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
    public async Task With_nothing_changed_it_asks_only_for_the_list()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        int mark = _server.Requests.Count;

        await ActivateAsync(process);

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(process.Status.LastSyncAt, Is.EqualTo(process.Time.GetUtcNow()));
        });
    }

    [Test]
    public async Task It_reads_and_applies_only_the_document_another_environment_changed()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        _server.Update(Account, Settings, content => content["values"]![SharedKey]!["default"] = false);
        int mark = _server.Requests.Count;

        await ActivateAsync(process);

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, $"GET {Settings}" }));
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(process.Outbox, Is.Empty);
        });

        // From now on the listed revision is the one applied here.
        mark = _server.Requests.Count;
        await ActivateAsync(process);
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));
    }

    [Test]
    public async Task The_cycle_after_an_edit_reads_and_uploads_only_the_edited_document()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        int mark = _server.Requests.Count;

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        process.Time.Advance(SettingsSyncService.DebounceDelay);
        await process.Service.LastTriggeredSync;

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, $"GET {Settings}", $"PUT {Settings}" }));
            Assert.That(CloudDefault(SharedKey)!.GetValue<bool>(), Is.False);
            Assert.That(process.Outbox, Is.Empty);
        });

        // The revision the upload returned is the one applied here.
        mark = _server.Requests.Count;
        await ActivateAsync(process);
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));
    }

    [Test]
    public async Task Sync_now_and_a_sign_in_read_every_document()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        int mark = _server.Requests.Count;

        await process.SyncAsync();
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(s_everyDocument));

        process.SignOut();
        mark = _server.Requests.Count;
        process.SignIn(Account);
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(s_everyDocument));
    }

    [Test]
    public async Task A_full_request_that_joins_a_waiting_light_cycle_makes_it_full()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforePut = async (_, _) =>
        {
            held.TrySetResult();
            await release.Task;
        };

        // A cycle is held at its upload, so that the next one waits.
        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        Task running = process.SyncAsync();
        await held.Task;
        _server.BeforePut = null;
        int mark = _server.Requests.Count;

        // The edit's window closes, so a light cycle waits. "Sync now" joins it.
        process.Time.Advance(SettingsSyncService.DebounceDelay);
        Task light = process.Service.LastTriggeredSync;
        Task joined = process.SyncAsync();
        release.SetResult();
        await running;
        await joined;

        // The rest of the held cycle, then every document and no list.
        string[] expected = [$"GET {Keymap}", .. s_everyDocument];
        Assert.Multiple(() =>
        {
            Assert.That(light, Is.Not.SameAs(running));
            Assert.That(joined, Is.SameAs(light));
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(expected));
        });
    }

    [Test]
    public async Task The_main_window_becoming_active_fetches_only_30_seconds_after_the_last_cycle_ended()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        await process.SyncAsync();
        int mark = _server.Requests.Count;

        process.Time.Advance(SettingsSyncService.ActivationFloor);
        process.Service.OnMainWindowActivated();
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.Empty);

        process.Time.Advance(TimeSpan.FromMilliseconds(1));
        process.Service.OnMainWindowActivated();
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));

        // The 30 seconds count again from the cycle that just ended.
        process.Service.OnMainWindowActivated();
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));
    }

    // The main window's Activated is raised on the UI thread, which must not wait for the home's files or the network.
    [Test]
    public async Task The_activation_starts_its_cycle_off_the_calling_thread()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        _server.Update(Account, Settings, content => content["values"]![SharedKey]!["default"] = false);
        process.Time.Advance(SettingsSyncService.ActivationFloor + TimeSpan.FromSeconds(1));
        int caller = Environment.CurrentManagedThreadId;
        int? cycle = null;
        using var reached = new ManualResetEventSlim();
        // The cycle captures the settings here before it merges them, on the thread it runs on.
        process.BeforeNextUiAction = () =>
        {
            cycle = Environment.CurrentManagedThreadId;
            reached.Set();
        };

        process.Service.OnMainWindowActivated();
        // Waited for on the calling thread, so the cycle cannot be running on it.
        bool ran = reached.Wait(TimeSpan.FromSeconds(30));
        await process.Service.LastTriggeredSync;

        Assert.Multiple(() =>
        {
            Assert.That(ran, Is.True);
            Assert.That(cycle, Is.Not.EqualTo(caller));
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
        });
    }

    [Test]
    public async Task An_activation_during_a_cycle_starts_no_other()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforePut = async (_, _) =>
        {
            held.TrySetResult();
            await release.Task;
        };
        int mark = _server.Requests.Count;

        // The cycle after an edit is held at its upload.
        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        process.Time.Advance(SettingsSyncService.DebounceDelay);
        await held.Task;
        _server.BeforePut = null;
        Task running = process.Service.LastTriggeredSync;

        // More than 30 seconds after the last cycle ended, so only the running one keeps this from starting another.
        process.Time.Advance(SettingsSyncService.ActivationFloor + TimeSpan.FromSeconds(1));
        process.Service.OnMainWindowActivated();
        Task afterActivation = process.Service.LastTriggeredSync;
        release.SetResult();
        await running;

        Assert.Multiple(() =>
        {
            Assert.That(afterActivation, Is.SameAs(running));
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, $"GET {Settings}", $"PUT {Settings}" }));
        });
    }

    [Test]
    public async Task A_cycle_starts_ten_minutes_after_the_last_one_ended()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        await process.SyncAsync();
        int mark = _server.Requests.Count;

        process.Time.Advance(SettingsSyncService.PeriodicInterval - TimeSpan.FromMilliseconds(1));
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.Empty);

        process.Time.Advance(TimeSpan.FromMilliseconds(1));
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));

        // That cycle's end armed the timer again.
        process.Time.Advance(SettingsSyncService.PeriodicInterval);
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, List }));
    }

    [Test]
    public async Task Any_cycle_restarts_the_ten_minutes()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        await process.SyncAsync();

        // A minute before the timer is due, the main window becomes active.
        process.Time.Advance(SettingsSyncService.PeriodicInterval - TimeSpan.FromMinutes(1));
        process.Service.OnMainWindowActivated();
        await process.Service.LastTriggeredSync;
        int mark = _server.Requests.Count;

        process.Time.Advance(SettingsSyncService.PeriodicInterval - TimeSpan.FromMinutes(1));
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.Empty);

        process.Time.Advance(TimeSpan.FromMinutes(1));
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));
    }

    [Test]
    public async Task While_sync_is_off_nothing_is_requested_and_the_timer_keeps_running()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.LastTriggeredSync;

        for (int i = 0; i < 2; i++)
        {
            process.Time.Advance(SettingsSyncService.PeriodicInterval);
            await process.Service.LastTriggeredSync;
            await ActivateAsync(process);
        }

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests, Is.Empty);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
        });

        // The timer was armed again each time it found sync off.
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        int mark = _server.Requests.Count;
        process.Time.Advance(SettingsSyncService.PeriodicInterval);
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));
    }

    [Test]
    public async Task While_signed_out_nothing_is_requested()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        process.SignOut();
        int mark = _server.Requests.Count;

        process.Time.Advance(SettingsSyncService.PeriodicInterval);
        await process.Service.LastTriggeredSync;
        await ActivateAsync(process);

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.Empty);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.SignedOut));
        });
    }

    [Test]
    public async Task While_sync_is_stopped_nothing_is_requested()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        _server.DeleteAll(Account);
        await process.SyncAsync();
        Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Stopped));
        int mark = _server.Requests.Count;

        process.Time.Advance(SettingsSyncService.PeriodicInterval);
        await process.Service.LastTriggeredSync;
        await ActivateAsync(process);

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.Empty);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Stopped));
        });
    }

    // Another environment's "Delete synced data" empties the list. The read of the first document says that it is gone,
    // as in a full cycle.
    [Test]
    public async Task Deleted_cloud_data_stops_sync_and_refills_nothing()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        _server.DeleteAll(Account);
        int mark = _server.Requests.Count;

        await ActivateAsync(process);

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Stopped));
            Assert.That(process.Status.StopReason, Is.EqualTo(SettingsSyncStopReason.CloudDataDeleted));
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, $"GET {Environments}" }));
            Assert.That(_server.Read(Account, Environments), Is.Null);
        });
    }

    [Test]
    public async Task An_enabled_document_missing_from_the_list_stops_sync()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        _server.Delete(Account, Keymap);
        int mark = _server.Requests.Count;

        await ActivateAsync(process);

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Stopped));
            Assert.That(process.Status.StopReason, Is.EqualTo(SettingsSyncStopReason.CloudDataDeleted));
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, $"GET {Keymap}" }));
            Assert.That(_server.Read(Account, Keymap), Is.Null);
        });
    }

    [Test]
    public async Task A_document_that_is_off_here_is_ignored_whether_listed_or_not()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud, [Settings]);
        // Another environment syncs its shortcuts.
        _server.Write(Account, Keymap, new JsonObject { ["schema"] = 1, ["entries"] = new JsonObject() });
        int mark = _server.Requests.Count;

        await ActivateAsync(process);
        _server.Delete(Account, Keymap);
        await ActivateAsync(process);

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, List }));
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    [Test]
    public async Task An_environment_another_one_removed_stops()
    {
        SettingsSyncTestProcess first = await LaunchEnabledAsync();
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        // The first applies the revision the second's registration made, so that only the removal changes it.
        await first.SyncAsync();
        await second.Service.RemoveEnvironmentAsync(first.EnvironmentId);

        await ActivateAsync(first);

        Assert.Multiple(() =>
        {
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Stopped));
            Assert.That(first.Status.StopReason, Is.EqualTo(SettingsSyncStopReason.EnvironmentRemoved));
            Assert.That(
                _server.Read(Account, Environments)!["environments"]!.AsObject().ContainsKey(first.EnvironmentId),
                Is.False
            );
        });
    }

    [Test]
    public async Task It_writes_this_environments_lastSyncAt_only_when_that_is_due()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        DateTimeOffset registered = Entry(process)["lastSyncAt"]!.GetValue<DateTimeOffset>();
        int mark = _server.Requests.Count;

        // Fifty minutes of the timer's cycles: nothing is due.
        for (int i = 0; i < 5; i++)
        {
            process.Time.Advance(SettingsSyncService.PeriodicInterval);
            await process.Service.LastTriggeredSync;
        }

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(Enumerable.Repeat(List, 5)));
            Assert.That(Entry(process)["lastSyncAt"]!.GetValue<DateTimeOffset>(), Is.EqualTo(registered));
        });

        // The hour is up.
        mark = _server.Requests.Count;
        process.Time.Advance(SettingsSyncService.PeriodicInterval);
        await process.Service.LastTriggeredSync;

        Assert.Multiple(() =>
        {
            Assert.That(
                _server.Requests.Skip(mark),
                Is.EqualTo(new[] { List, $"GET {Environments}", $"PUT {Environments}" })
            );
            Assert.That(Entry(process)["lastSyncAt"]!.GetValue<DateTimeOffset>(), Is.EqualTo(process.Time.GetUtcNow()));
        });

        mark = _server.Requests.Count;
        process.Time.Advance(SettingsSyncService.PeriodicInterval);
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));
    }

    [Test]
    public async Task A_change_made_on_another_environment_arrives_with_the_timer()
    {
        SettingsSyncTestProcess first = await LaunchEnabledAsync();
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        first.Commands.ChangeKeyGesture(first.Command, KeyGesture.Parse("Ctrl+J"), OSPlatform.Windows);
        await first.SyncAsync();

        second.Time.Advance(SettingsSyncService.PeriodicInterval);
        await second.Service.LastTriggeredSync;

        Assert.Multiple(() =>
        {
            Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(second.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    // state.json and the cached documents belong to the home. The revision compared is the one this process applied, so
    // that what one process fetched still reaches the other.
    [Test]
    public async Task Of_two_processes_on_one_home_the_second_applies_a_revision_the_first_fetched()
    {
        string home = NewHome();
        SettingsSyncTestProcess first = Launch(home, "PC-1");
        SettingsSyncTestProcess second = Launch(home, "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        // Both have applied the revisions the cloud has.
        await second.SyncAsync();
        _server.Update(Account, Settings, content => content["values"]![SharedKey]!["default"] = false);

        await ActivateAsync(first);

        Assert.Multiple(() =>
        {
            Assert.That(first.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            // The home knows the new revision; the second process has not applied it.
            Assert.That(
                second.Store.Locked(second.Store.ReadState).Documents[Settings].Revision,
                Is.EqualTo(_server.RevisionOf(Account, Settings))
            );
            Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
        });

        int mark = _server.Requests.Count;
        await ActivateAsync(second);

        Assert.Multiple(() =>
        {
            Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, $"GET {Settings}" }));
        });
    }

    // The outbox belongs to the home too. Another process there can replace this one's entry and push a value the cloud
    // already has, which leaves the revision as it was and the outbox empty: this process must still read the document
    // it edited.
    [Test]
    public async Task An_edit_here_is_settled_when_another_process_on_the_home_replaced_its_entry()
    {
        string home = NewHome();
        SettingsSyncTestProcess first = Launch(home, "PC-1");
        SettingsSyncTestProcess second = Launch(home, "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await second.SyncAsync();
        long? revision = _server.RevisionOf(Account, Settings);

        // The first process turns the setting off. Before its cycle, the second turns it off and on again and syncs.
        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        second.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        second.Configuration.EditorConfig.SeekOnTimelineClick.Value = true;
        await second.SyncAsync();
        Assert.Multiple(() =>
        {
            Assert.That(
                _server.RevisionOf(Account, Settings),
                Is.EqualTo(revision),
                "The cloud already had the value."
            );
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(first.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
        });

        // The first process's own cycle after its edit.
        first.Time.Advance(SettingsSyncService.DebounceDelay);
        await first.Service.LastTriggeredSync;

        Assert.That(first.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
    }

    // While sync is off an edit is not recorded, so a revision applied before no longer tells what is here.
    [Test]
    public async Task Turning_sync_off_forgets_the_revisions_this_process_applied()
    {
        string home = NewHome();
        SettingsSyncTestProcess first = Launch(home, "PC-1");
        SettingsSyncTestProcess second = Launch(home, "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        long? revision = _server.RevisionOf(Account, Settings);

        await first.Service.DisableAsync();
        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        // The other process on the home turns sync on again, which leaves the cloud's document as it was.
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        Assert.That(_server.RevisionOf(Account, Settings), Is.EqualTo(revision));

        await ActivateAsync(first);

        Assert.Multiple(() =>
        {
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(first.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
        });
    }

    [Test]
    public async Task A_light_cycle_that_fails_shows_in_the_status_and_the_next_one_recovers()
    {
        SettingsSyncTestProcess process = await LaunchEnabledAsync();
        _server.Offline = true;

        await ActivateAsync(process);

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Error));
            Assert.That(process.Status.Error, Is.EqualTo(SettingsSyncErrorKind.Offline));
        });

        _server.Offline = false;
        await ActivateAsync(process);
        Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
    }

    // The main window becomes active once the 30 seconds since the last cycle have passed.
    private static async Task ActivateAsync(SettingsSyncTestProcess process)
    {
        process.Time.Advance(SettingsSyncService.ActivationFloor + TimeSpan.FromSeconds(1));
        process.Service.OnMainWindowActivated();
        await process.Service.LastTriggeredSync;
    }

    private async Task<SettingsSyncTestProcess> LaunchEnabledAsync()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        return process;
    }

    private SettingsSyncTestProcess Launch(string home, string machineName)
    {
        var process = new SettingsSyncTestProcess(_server, home, machineName);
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

    private JsonObject Entry(SettingsSyncTestProcess process) =>
        _server.Read(Account, Environments)!["environments"]![process.EnvironmentId]!.AsObject();

    private JsonNode? CloudDefault(string key) => _server.Read(Account, Settings)!["values"]![key]!["default"];
}
