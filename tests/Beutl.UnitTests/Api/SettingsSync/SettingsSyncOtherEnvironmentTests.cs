using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;

namespace Beutl.UnitTests.Api.SettingsSync;

// Editing another environment's settings from here (#5192), end to end against the in-memory server: "here" holds the
// session the Settings dialog would, and "there" is the environment it edits.
[TestFixture]
public sealed class SettingsSyncOtherEnvironmentTests
{
    private const string Account = "user-1";
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Environments = SettingsSyncEnvironmentsDocument.DocumentName;
    private const string SeekKey = "Editor.SeekOnTimelineClick";
    private const string CacheSizeKey = "Editor.FrameCacheMaxSize";
    private const string FontSizeKey = "Terminal.FontSize";
    private const string PermissionKey = "AiAgent.DefaultPermissionMode";
    private const string GpuKey = "Graphics.SelectedGpuName";

    // outbox.json as SettingsSyncLocalStore reads and writes it.
    private static readonly JsonSerializerOptions s_storeOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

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
    public async Task The_session_shows_the_other_environment_s_values_over_a_copy_of_this_PC_s_sections()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        here.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        here.Configuration.EditorConfig.LastMediaDirectory.Value = "D:/media";
        await SplitThereAsync(there, () => there.Configuration.EditorConfig.SeekOnTimelineClick.Value = false);
        await here.SyncAsync();

        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;

        Assert.Multiple(() =>
        {
            Assert.That(session.Configuration, Is.Not.SameAs(here.Configuration));
            // Its own value of a per-environment setting and of a Shared setting it split, and otherwise the default.
            Assert.That(session.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(999));
            Assert.That(session.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(
                session.Configuration.EditorConfig.TimelineLayerSize.Value,
                Is.EqualTo(TimelineLayerSize.Large)
            );
            Assert.That(
                session.TryGetValue(CacheSizeKey, out JsonNode? size) ? size!.GetValue<double>() : -1,
                Is.EqualTo(999)
            );
            // A setting that is not synced is this PC's, so that the section is whole.
            Assert.That(session.Configuration.EditorConfig.LastMediaDirectory.Value, Is.EqualTo("D:/media"));
            Assert.That(session.HasValue("Editor.LastMediaDirectory"), Is.False);
            Assert.That(here.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(here.Outbox, Is.Empty, "Filling the session's configuration is no edit.");
        });
    }

    [Test]
    public async Task An_edit_for_another_environment_reaches_the_cloud_and_that_environment_and_changes_nothing_here()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        string settingsFile = Path.Combine(here.Home, "settings.json");
        byte[] settingsBefore = File.ReadAllBytes(settingsFile);
        Dictionary<string, string> sharedBefore = here.SharedValues();

        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        session.Configuration.EditorConfig.FrameCacheMaxSize.Value = 321;

        Assert.Multiple(() =>
        {
            Assert.That(
                here.Outbox.Select(entry => (entry.Key, entry.Slot, entry.EnvironmentId)),
                Is.EquivalentTo(
                    new[]
                    {
                        (SeekKey, SettingsSyncSlot.Environment, (string?)there.EnvironmentId),
                        (CacheSizeKey, SettingsSyncSlot.Environment, (string?)there.EnvironmentId),
                    }
                )
            );
            // The split is the other environment's: an edit of the setting here still writes the default.
            Assert.That(ReadState(here).SplitKeys, Does.Not.Contain(SeekKey));
        });

        await here.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(SeekKey, there.EnvironmentId)!.GetValue<bool>(), Is.False);
            Assert.That(CloudDefault(SeekKey)!.GetValue<bool>(), Is.True);
            Assert.That(CloudOwnValue(SeekKey, here.EnvironmentId), Is.Null);
            Assert.That(CloudOwnValue(CacheSizeKey, there.EnvironmentId)!.GetValue<double>(), Is.EqualTo(321));
            Assert.That(CloudOwnValue(CacheSizeKey, here.EnvironmentId)!.GetValue<double>(), Is.EqualTo(1234));
            Assert.That(here.Outbox, Is.Empty);
            Assert.That(here.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));

            // Nothing here changed: not the running configuration, not settings.json.
            Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(here.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(here.SharedValues(), Is.EqualTo(sharedBefore));
            Assert.That(File.ReadAllBytes(settingsFile), Is.EqualTo(settingsBefore));
            Assert.That(ReadState(here).SplitKeys, Does.Not.Contain(SeekKey));
        });

        // The other environment takes the values at its next sync, as a stage 1 build does too: its merge keeps what
        // the cloud has for it, and its apply takes the value it uses.
        await there.SyncAsync();
        IReadOnlyList<SettingsSyncOutboxEntry> recordedThere = there.Outbox;

        Assert.Multiple(() =>
        {
            Assert.That(there.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(there.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(321));
            Assert.That(recordedThere, Is.Empty, "Taking the values is no edit there.");
            // It knows the setting is split for it, so its next edit of it stays its own.
            Assert.That(ReadState(there).SplitKeys, Does.Contain(SeekKey));
        });
    }

    // The provider, the model and the GPU are chosen from what a PC has, and the permission mode decides what an agent
    // may do there without asking: no other PC writes them.
    [Test]
    public async Task A_setting_that_can_only_be_set_on_its_own_PC_is_never_written_for_another_environment()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        Assert.That(session.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Supervised"));
        int puts = _server.PutCount;

        // As a settings page built over the session's configuration would.
        session.Configuration.AiAgentConfig.DefaultPermissionMode.Value = "FullAccess";
        session.Configuration.AiAgentConfig.DefaultRuntimeProviderId.Value = "codex";
        session.Configuration.AiAgentConfig.DefaultModel.Value = "a-model";
        session.Configuration.AiAgentConfig.DefaultReasoningEffort.Value = "high";
        session.Configuration.GraphicsConfig.SelectedGpuName.Value = "A GPU of this PC";
        Assert.That(here.Outbox, Is.Empty);

        // As any other caller of the service would.
        bool listed = here.Service.TryRecordForEnvironment(
            there.EnvironmentId,
            [new SettingsSyncWrite(PermissionKey, SettingsSyncSlot.Environment, JsonValue.Create("FullAccess"))]
        );
        Assert.Multiple(() =>
        {
            Assert.That(listed, Is.True);
            Assert.That(here.Outbox, Is.Empty);
        });

        // As an outbox that holds such an entry anyway.
        here.Store.Locked(() =>
        {
            SettingsSyncOutboxFile outbox = here.Store.ReadOutbox();
            outbox.AccountId = Account;
            outbox.Entries.Add(
                new SettingsSyncOutboxEntry(
                    Settings,
                    PermissionKey,
                    SettingsSyncSlot.Environment,
                    JsonValue.Create("FullAccess"),
                    Removed: false,
                    outbox.NextSequence++,
                    there.EnvironmentId
                )
            );
            outbox.Entries.Add(
                new SettingsSyncOutboxEntry(
                    Settings,
                    GpuKey,
                    SettingsSyncSlot.Environment,
                    JsonValue.Create("A GPU of this PC"),
                    Removed: false,
                    outbox.NextSequence++,
                    there.EnvironmentId
                )
            );
            here.Store.WriteOutbox(outbox);
        });
        await here.SyncAsync();
        await there.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                CloudOwnValue(PermissionKey, there.EnvironmentId)!.GetValue<string>(),
                Is.EqualTo("Supervised")
            );
            Assert.That(CloudOwnValue(GpuKey, there.EnvironmentId), Is.Null);
            Assert.That(_server.PutCount, Is.EqualTo(puts), "Nothing was written to the cloud.");
            Assert.That(here.Outbox, Is.Empty, "The entries are dropped, not kept for a later push.");
            Assert.That(there.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Supervised"));
            Assert.That(there.Configuration.GraphicsConfig.SelectedGpuName.Value, Is.Null);
        });
    }

    [Test]
    public async Task An_entry_for_an_environment_that_was_removed_is_dropped()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        SettingsSyncTestProcess third = Launch("PC-3");
        await third.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        bool ended = false;
        session.Ended += (_, _) => ended = true;

        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        Assert.That(here.Outbox.Select(entry => entry.EnvironmentId), Is.EqualTo(new[] { there.EnvironmentId }));

        // Removed on another PC before the edit went up.
        await third.Service.RemoveEnvironmentAsync(there.EnvironmentId);
        await here.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                CloudOwnValue(SeekKey, there.EnvironmentId),
                Is.Null,
                "A removed environment gets no values back."
            );
            Assert.That(CloudDefault(SeekKey)!.GetValue<bool>(), Is.True);
            Assert.That(here.Outbox, Is.Empty);
            Assert.That(session.IsEnded, Is.True);
            Assert.That(ended, Is.True);
            Assert.That(here.Service.EditEnvironment(there.EnvironmentId), Is.Null);
        });

        // What is still bound to the ended session's configuration records nothing.
        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = true;
        Assert.That(here.Outbox, Is.Empty);
    }

    [Test]
    public async Task A_write_for_an_environment_this_home_no_longer_lists_is_not_recorded_and_ends_the_session()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        await here.Service.RemoveEnvironmentAsync(there.EnvironmentId);

        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(here.Outbox, Is.Empty);
            Assert.That(session.IsEnded, Is.True);
        });
    }

    // The other environment's own edit of a setting, not pushed yet, is the later one from where it stands: its sync
    // writes it over what this PC wrote for it.
    [Test]
    public async Task The_other_environment_s_pending_edit_of_its_own_wins_over_a_write_from_here()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;

        there.Configuration.EditorConfig.FrameCacheMaxSize.Value = 777;
        session.Configuration.EditorConfig.FrameCacheMaxSize.Value = 321;
        await here.SyncAsync();
        Assert.That(CloudOwnValue(CacheSizeKey, there.EnvironmentId)!.GetValue<double>(), Is.EqualTo(321));

        await there.SyncAsync();
        await here.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(there.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(777));
            Assert.That(CloudOwnValue(CacheSizeKey, there.EnvironmentId)!.GetValue<double>(), Is.EqualTo(777));
            Assert.That(session.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(777));
            Assert.That(here.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task A_sync_updates_the_session_except_for_a_setting_with_an_edit_not_pushed_yet()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        int changed = 0;
        session.Changed += (_, _) => changed++;

        there.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        there.Configuration.EditorConfig.IsNodeCacheEnabled.Value = true;
        await there.SyncAsync();
        // An edit the user makes while the cycle's write is on its way, so that it lands on the dispatch that applies
        // the result: it is in the outbox, not in the document the cycle read.
        ArmBeforeTheApply(here, () => session.Configuration.EditorConfig.FrameCacheMaxSize.Value = 321);
        await here.SyncAsync();
        IReadOnlyList<SettingsSyncOutboxEntry> afterTheCycle = here.Outbox;

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.GreaterThan(0));
            Assert.That(session.Configuration.EditorConfig.IsNodeCacheEnabled.Value, Is.True, "What the sync brought.");
            Assert.That(session.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(321), "The edit stays.");
            // Only the edit is recorded: taking the sync's values into the session's configuration is none.
            Assert.That(
                afterTheCycle.Select(entry => (entry.Key, entry.EnvironmentId)),
                Is.EqualTo(new[] { (CacheSizeKey, (string?)there.EnvironmentId) })
            );
            Assert.That(here.Configuration.EditorConfig.IsNodeCacheEnabled.Value, Is.False);
        });

        await here.SyncAsync();
        Assert.That(CloudOwnValue(CacheSizeKey, there.EnvironmentId)!.GetValue<double>(), Is.EqualTo(321));
    }

    // The keys an apply leaves alone here are those with a pending edit that changes this environment. An edit for
    // another environment does not: the setting's default still applies here.
    [Test]
    public async Task An_entry_for_another_environment_does_not_keep_its_setting_from_applying_here()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        int before = here.Configuration.TerminalConfig.FontSize.Value;
        // Another environment changed the default.
        _server.Update(Account, Settings, content => content["values"]![FontSizeKey]!["default"] = before + 4);

        // Recorded after the cycle read the outbox, so the entry is still there when the cycle applies.
        ArmBeforeTheApply(here, () => session.Configuration.TerminalConfig.FontSize.Value = before + 2);
        await here.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                here.Outbox.Select(entry => (entry.Key, entry.EnvironmentId)),
                Is.EqualTo(new[] { (FontSizeKey, (string?)there.EnvironmentId) })
            );
            Assert.That(
                here.Configuration.TerminalConfig.FontSize.Value,
                Is.EqualTo(before + 4),
                "The new default applies here."
            );
            Assert.That(session.Configuration.TerminalConfig.FontSize.Value, Is.EqualTo(before + 2));
        });
    }

    [Test]
    public async Task What_changes_the_session_s_configuration_while_recording_is_suspended_is_not_recorded()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;

        // What a settings page writes while it is created: a number put back into its range.
        using (session.SuspendRecording())
        {
            using (session.SuspendRecording())
                session.Configuration.EditorConfig.FrameCacheMaxSize.Value = 4096;

            session.Configuration.EditorConfig.IdleUnloadTimeoutMinutes.Value = 7;
        }

        Assert.That(here.Outbox, Is.Empty);

        // The result is how the configuration is from here on: an edit of another setting of the section records that
        // setting alone.
        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;

        Assert.That(here.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { SeekKey }));
    }

    [Test]
    public async Task A_setting_the_other_environment_has_no_value_of_is_not_written()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        // As an environment whose build does not know the setting, and so never uploaded its own value.
        _server.Update(Account, Settings, content =>
            ((JsonObject)content["values"]![CacheSizeKey]!["environments"]!).Remove(there.EnvironmentId)
        );
        await here.SyncAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;

        Assert.Multiple(() =>
        {
            Assert.That(session.HasValue(CacheSizeKey), Is.False);
            Assert.That(session.HasValue(SeekKey), Is.True, "A Shared setting has the default.");
            // The dialog hides its row; the configuration keeps this PC's value for it.
            Assert.That(session.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
        });

        session.Configuration.EditorConfig.FrameCacheMaxSize.Value = 321;

        Assert.That(here.Outbox, Is.Empty);
    }

    [Test]
    public async Task Using_the_default_removes_the_other_environment_s_own_value()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        await SplitThereAsync(there, () => there.Configuration.EditorConfig.SeekOnTimelineClick.Value = false);
        await here.SyncAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        Assert.That(session.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);

        await session.UseDefaultAsync(SeekKey);

        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(SeekKey, there.EnvironmentId), Is.Null);
            Assert.That(CloudDefault(SeekKey)!.GetValue<bool>(), Is.True);
            Assert.That(session.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(here.Outbox, Is.Empty);
        });

        await there.SyncAsync();
        Assert.That(there.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);

        Assert.That(
            async () => await session.UseDefaultAsync(CacheSizeKey),
            Throws.ArgumentException,
            "A per-environment setting has no default to go back to."
        );
    }

    // "Set every environment to this value" removes every environment's own value, also one written here a moment ago.
    [Test]
    public async Task Setting_every_environment_replaces_a_pending_write_for_another_environment()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;

        await here.Service.SetEveryEnvironmentAsync(SeekKey, JsonValue.Create(true));

        Assert.Multiple(() =>
        {
            Assert.That(CloudSlots(SeekKey).ContainsKey("environments"), Is.False);
            Assert.That(CloudDefault(SeekKey)!.GetValue<bool>(), Is.True);
            Assert.That(session.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(here.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task A_session_starts_only_for_a_listed_environment_while_sync_is_on_for_settings()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();

        Assert.Multiple(() =>
        {
            Assert.That(() => here.Service.EditEnvironment(here.EnvironmentId), Throws.ArgumentException);
            Assert.That(here.Service.EditEnvironment("no-such-environment"), Is.Null);
        });

        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        await here.Service.DisableAsync([Settings]);

        Assert.That(here.Service.EditEnvironment(there.EnvironmentId), Is.Null);
        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        Assert.Multiple(() =>
        {
            Assert.That(session.IsEnded, Is.True);
            Assert.That(here.Outbox, Is.Empty);
        });
    }

    // Several Beutl builds can run on one home, and an outbox outlives the build that wrote it. A build from before
    // #5192 reads every entry of "entries" as one for its own environment, so the entries for other environments are a
    // list of their own, which that build does not read.
    [Test]
    public async Task A_build_from_before_this_does_not_take_an_entry_for_another_environment_for_its_own()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        here.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        string file = Path.Combine(here.Store.FolderPath, "outbox.json");

        OlderOutboxFile older = JsonSerializer.Deserialize<OlderOutboxFile>(File.ReadAllBytes(file), s_storeOptions)!;

        Assert.Multiple(() =>
        {
            Assert.That(
                older.Entries.Select(entry => entry.Key),
                Is.EqualTo(new[] { "Editor.ClampResizeToOriginalLength" })
            );
            Assert.That(older.AccountId, Is.EqualTo(Account));
            Assert.That(
                here.Outbox.Select(entry => (entry.Key, entry.EnvironmentId)),
                Is.EquivalentTo(
                    new[]
                    {
                        ("Editor.ClampResizeToOriginalLength", (string?)null),
                        (SeekKey, (string?)there.EnvironmentId),
                    }
                )
            );
        });

        // That build writes the file back without the list it does not know: the entry is dropped, never pushed as
        // this environment's own value.
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(older, s_storeOptions));
        await here.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(SeekKey, here.EnvironmentId), Is.Null);
            Assert.That(CloudOwnValue(SeekKey, there.EnvironmentId), Is.Null);
            Assert.That(CloudDefault("Editor.ClampResizeToOriginalLength")!.GetValue<bool>(), Is.False);
            Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
        });
    }

    [Test]
    public void An_entry_for_another_environment_writes_only_that_environment_s_own_value()
    {
        const string Here = "environment-here";
        const string There = "environment-there";
        var values = new JsonObject
        {
            [SeekKey] = new JsonObject
            {
                ["default"] = true,
                ["environments"] = new JsonObject { [Here] = true },
            },
        };

        SettingsSyncSettingsDocument.Overlay(
            values,
            [
                new SettingsSyncOutboxEntry(
                    Settings,
                    SeekKey,
                    SettingsSyncSlot.Environment,
                    JsonValue.Create(false),
                    false,
                    1,
                    There
                ),
                // Not what a session records: only an environment's own value is written for it.
                new SettingsSyncOutboxEntry(
                    Settings,
                    SeekKey,
                    SettingsSyncSlot.Default,
                    JsonValue.Create(false),
                    false,
                    2,
                    There
                ),
                new SettingsSyncOutboxEntry(
                    Settings,
                    SeekKey,
                    SettingsSyncSlot.Every,
                    JsonValue.Create(false),
                    false,
                    3,
                    There
                ),
                new SettingsSyncOutboxEntry(
                    Settings,
                    SeekKey,
                    SettingsSyncSlot.Environment,
                    JsonValue.Create(false),
                    false,
                    4,
                    "environment-gone"
                ),
            ],
            Here,
            new HashSet<string> { Here, There }
        );

        Assert.That(
            values.ToJsonString(),
            Is.EqualTo(
                new JsonObject
                {
                    [SeekKey] = new JsonObject
                    {
                        ["default"] = true,
                        ["environments"] = new JsonObject { [Here] = true, [There] = false },
                    },
                }.ToJsonString()
            )
        );
    }

    // PC-1 with the cloud's defaults from it, and PC-2 with its own values of the per-environment settings. Each knows
    // the other.
    private async Task<(SettingsSyncTestProcess Here, SettingsSyncTestProcess There)> LaunchTwoAsync()
    {
        SettingsSyncTestProcess here = Launch("PC-1");
        here.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncTestProcess there = Launch("PC-2");
        there.Configuration.EditorConfig.FrameCacheMaxSize.Value = 999;
        there.Configuration.AiAgentConfig.DefaultPermissionMode.Value = "Supervised";
        await there.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await here.SyncAsync();
        return (here, there);
    }

    // Runs the action right before the next cycle here applies what it wrote: an edit of this PC's goes up with that
    // cycle, so that it writes, and the action is armed while the write is on its way.
    private void ArmBeforeTheApply(SettingsSyncTestProcess here, Action action)
    {
        here.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = !here.Configuration
            .EditorConfig
            .ClampResizeToOriginalLength
            .Value;
        bool armed = false;
        _server.BeforePut = (_, name) =>
        {
            if (name == Settings && !armed)
            {
                armed = true;
                here.BeforeNextUiAction = action;
            }

            return Task.CompletedTask;
        };
    }

    // An edit there of a Shared setting as its own value, pushed.
    private static async Task SplitThereAsync(SettingsSyncTestProcess there, Action edit)
    {
        there.Service.EditScope = SettingsSyncEditScope.ThisEnvironment;
        edit();
        there.Service.EditScope = SettingsSyncEditScope.Auto;
        await there.SyncAsync();
    }

    private SettingsSyncTestProcess Launch(string machineName)
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        var process = new SettingsSyncTestProcess(_server, home, machineName);
        _processes.Add(process);
        process.SignIn(Account);
        return process;
    }

    private static SettingsSyncStateFile ReadState(SettingsSyncTestProcess process) =>
        process.Store.Locked(process.Store.ReadState);

    private JsonObject CloudSlots(string key) => _server.Read(Account, Settings)!["values"]![key]!.AsObject();

    private JsonNode? CloudDefault(string key) => CloudSlots(key)["default"];

    private JsonNode? CloudOwnValue(string key, string environmentId) =>
        _server.Read(Account, Settings)!["values"]![key]?["environments"]?[environmentId];

    // outbox.json as the builds before #5192 read it: the classes of SettingsSyncModels.cs as they were.
    private enum OlderSlot
    {
        Default,
        Environment,
        Every,
    }

    private sealed record OlderOutboxEntry(
        string Document,
        string Key,
        OlderSlot Slot,
        JsonNode? Value,
        bool Removed,
        long Sequence
    );

    private sealed class OlderOutboxFile
    {
        public string? AccountId { get; set; }

        public long NextSequence { get; set; } = 1;

        public List<OlderOutboxEntry> Entries { get; set; } = [];
    }
}
