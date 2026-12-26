using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.Extensions.FFmpeg.Encoding;

namespace Beutl.UnitTests.Api.SettingsSync;

// The "extension-settings" document (#5194): the settings an extension declares a scope for with [SyncScope] sync as
// Beutl's own settings do, while the extension is loaded.
[TestFixture]
public sealed class SettingsSyncExtensionSettingsTests
{
    private const string Account = SettingsSyncExtensionTestWorld.Account;
    private const string Document = SettingsSyncExtensionTestWorld.Document;
    private const string List = "LIST";

    private static readonly string s_showHints = Key<SyncTestExtension>(nameof(SyncTestSettings.ShowHints));
    private static readonly string s_threadCount = Key<SyncTestExtension>(nameof(SyncTestSettings.ThreadCount));
    private static readonly string s_bufferSize = Key<ClassScopedTestExtension>(
        nameof(ClassScopedTestSettings.BufferSize)
    );
    private static readonly string s_label = Key<ClassScopedTestExtension>(nameof(ClassScopedTestSettings.Label));
    private static readonly string s_level = Key<QuietTestExtension>(nameof(QuietTestSettings.Level));

    private SettingsSyncExtensionTestWorld _world = null!;

    [SetUp]
    public void SetUp() => _world = new SettingsSyncExtensionTestWorld();

    [TearDown]
    public void TearDown() => _world.Dispose();

    [Test]
    public void A_setting_takes_its_own_scope_then_its_classs_and_none_without_either()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                Scopes(typeof(SyncTestSettings)),
                Is.EquivalentTo(
                    new[]
                    {
                        (nameof(SyncTestSettings.ShowHints), SettingSyncScope.Shared),
                        (nameof(SyncTestSettings.ThreadCount), SettingSyncScope.PerEnvironment),
                    }
                )
            );
            Assert.That(
                Scopes(typeof(ClassScopedTestSettings)),
                Is.EquivalentTo(
                    new[]
                    {
                        (nameof(ClassScopedTestSettings.BufferSize), SettingSyncScope.PerEnvironment),
                        (nameof(ClassScopedTestSettings.Label), SettingSyncScope.Shared),
                        (nameof(ClassScopedTestSettings.CachePath), SettingSyncScope.NotSynced),
                    }
                )
            );
            Assert.That(Scopes(typeof(UndeclaredTestSettings)), Is.Empty);
        });
    }

    // The scopes of the Issue's table. MediaFoundation's and AVFoundation's settings are built for their platform only,
    // so this test does not see them.
    [Test]
    public void The_ffmpeg_extensions_keep_their_settings_per_environment()
    {
        (string, SettingSyncScope)[] expected =
        [
            (nameof(FFmpegDecodingSettings.ThreadCount), SettingSyncScope.PerEnvironment),
            (nameof(FFmpegDecodingSettings.Acceleration), SettingSyncScope.PerEnvironment),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(Scopes(typeof(FFmpegDecodingSettings)), Is.EquivalentTo(expected));
            Assert.That(Scopes(typeof(FFmpegEncodingSettings)), Is.EquivalentTo(expected));
        });
    }

    [Test]
    public async Task Turning_sync_on_uploads_only_the_settings_that_declare_a_scope()
    {
        SettingsSyncExtensionTestProcess process = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud,
            new SyncTestExtension(),
            new ClassScopedTestExtension(),
            new UndeclaredTestExtension()
        );

        string id = process.EnvironmentId;
        JsonObject values = _world.CloudValues();
        Assert.Multiple(() =>
        {
            Assert.That(
                values.Select(pair => pair.Key),
                Is.EquivalentTo(new[] { s_showHints, s_threadCount, s_bufferSize, s_label })
            );
            // A Shared setting has a default, a PerEnvironment one only this environment's own value.
            Assert.That(values[s_showHints]!.ToJsonString(), Is.EqualTo("""{"default":true}"""));
            Assert.That(values[s_threadCount]!.ToJsonString(), Is.EqualTo($$$"""{"environments":{"{{{id}}}":4}}"""));
            Assert.That(values[s_bufferSize]!.ToJsonString(), Is.EqualTo($$$"""{"environments":{"{{{id}}}":64}}"""));
            Assert.That(values[s_label]!.ToJsonString(), Is.EqualTo("""{"default":"label"}"""));
        });
    }

    [Test]
    public async Task Two_environments_converge_on_a_shared_setting_and_keep_their_own_per_environment_values()
    {
        var here = new SyncTestExtension();
        var there = new SyncTestExtension();
        SettingsSyncExtensionTestProcess first = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud,
            here
        );
        SettingsSyncExtensionTestProcess second = await _world.LaunchEnabledAsync(
            "PC-2",
            SettingsSyncEnableChoice.UseCloud,
            there
        );

        here.Settings.ShowHints.Value = false;
        here.Settings.ThreadCount.Value = 16;
        await first.DebouncedSyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(there.Settings.ShowHints.Value, Is.False);
            Assert.That(there.Settings.ThreadCount.Value, Is.EqualTo(4));
            Assert.That(_world.CloudDefault(s_showHints)!.GetValue<bool>(), Is.False);
            Assert.That(_world.CloudOwn(s_threadCount, first.EnvironmentId)!.GetValue<int>(), Is.EqualTo(16));
            Assert.That(_world.CloudOwn(s_threadCount, second.EnvironmentId)!.GetValue<int>(), Is.EqualTo(4));
        });

        // And the other way.
        there.Settings.ShowHints.Value = true;
        there.Settings.ThreadCount.Value = 2;
        await second.DebouncedSyncAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(here.Settings.ShowHints.Value, Is.True);
            Assert.That(here.Settings.ThreadCount.Value, Is.EqualTo(16));
            Assert.That(_world.CloudOwn(s_threadCount, second.EnvironmentId)!.GetValue<int>(), Is.EqualTo(2));
            Assert.That(_world.CloudHasDefault(s_threadCount), Is.False);
        });
    }

    [Test]
    public async Task Turning_sync_on_follows_the_choice_for_a_shared_setting()
    {
        var first = new SyncTestExtension();
        first.Settings.ShowHints.Value = false;
        SettingsSyncExtensionTestProcess firstProcess = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud,
            first
        );

        // Uses the cloud: takes its default.
        var second = new SyncTestExtension();
        await _world.LaunchEnabledAsync("PC-2", SettingsSyncEnableChoice.UseCloud, second);
        Assert.That(second.Settings.ShowHints.Value, Is.False);

        // Replaces the cloud: its value becomes the default, which the others then take.
        var third = new SyncTestExtension();
        await _world.LaunchEnabledAsync("PC-3", SettingsSyncEnableChoice.ReplaceCloud, third);
        await firstProcess.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(third.Settings.ShowHints.Value, Is.True);
            Assert.That(_world.CloudDefault(s_showHints)!.GetValue<bool>(), Is.True);
            Assert.That(first.Settings.ShowHints.Value, Is.True);
        });
    }

    [Test]
    public async Task The_keys_of_an_extension_that_is_not_loaded_here_stay_as_they_are()
    {
        var extension = new SyncTestExtension();
        extension.Settings.ShowHints.Value = false;
        await _world.LaunchEnabledAsync("PC-1", SettingsSyncEnableChoice.ReplaceCloud, extension);
        string showHints = _world.CloudValues()[s_showHints]!.ToJsonString();
        string threadCount = _world.CloudValues()[s_threadCount]!.ToJsonString();

        // A computer without that extension syncs, and edits the settings of the extension it has.
        var other = new ClassScopedTestExtension();
        SettingsSyncExtensionTestProcess second = await _world.LaunchEnabledAsync(
            "PC-2",
            SettingsSyncEnableChoice.UseCloud,
            other
        );
        other.Settings.Label.Value = "edited";
        await second.DebouncedSyncAsync();
        await second.SyncAsync();

        // One with no extension at all replaces the cloud with what it has.
        await _world.LaunchEnabledAsync("PC-3", SettingsSyncEnableChoice.ReplaceCloud);

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudDefault(s_label)!.GetValue<string>(), Is.EqualTo("edited"));
            Assert.That(_world.CloudValues()[s_showHints]!.ToJsonString(), Is.EqualTo(showHints));
            Assert.That(_world.CloudValues()[s_threadCount]!.ToJsonString(), Is.EqualTo(threadCount));
        });
    }

    [Test]
    public async Task An_extension_that_loads_later_takes_what_this_home_last_synced()
    {
        var here = new SyncTestExtension();
        SettingsSyncExtensionTestProcess first = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud,
            here
        );
        here.Settings.ShowHints.Value = false;
        here.Settings.ThreadCount.Value = 16;
        await first.DebouncedSyncAsync();

        // This Beutl has synced, and its extension loads only now.
        SettingsSyncExtensionTestProcess second = await _world.LaunchEnabledAsync(
            "PC-2",
            SettingsSyncEnableChoice.UseCloud
        );
        int mark = _world.Server.Requests.Count;
        var late = new SyncTestExtension();
        await second.LoadAsync(late);

        Assert.Multiple(() =>
        {
            Assert.That(late.Settings.ShowHints.Value, Is.False);
            // The other environment's own value is not this one's.
            Assert.That(late.Settings.ThreadCount.Value, Is.EqualTo(4));
            // From what the home keeps, without a request, and as an apply: not recorded, and saved.
            Assert.That(_world.Server.Requests.Skip(mark), Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(
                second.Saved<SyncTestExtension>(nameof(SyncTestSettings.ShowHints))?.GetValue<bool>(),
                Is.False
            );
        });

        // The light cycle the load schedules reads the document although its revision is the one applied here, and
        // completes the cloud with what the extension brought.
        await second.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                _world.Server.Requests.Skip(mark),
                Is.EqualTo(new[] { List, $"GET {Document}", $"PUT {Document}" })
            );
            Assert.That(_world.CloudOwn(s_threadCount, second.EnvironmentId)!.GetValue<int>(), Is.EqualTo(4));
            Assert.That(_world.CloudOwn(s_threadCount, first.EnvironmentId)!.GetValue<int>(), Is.EqualTo(16));
            Assert.That(_world.CloudDefault(s_showHints)!.GetValue<bool>(), Is.False);
        });
    }

    [Test]
    public async Task An_extension_that_loads_while_a_cycle_uploads_is_read_by_the_next_light_cycle()
    {
        var other = new ClassScopedTestExtension();
        SettingsSyncExtensionTestProcess process = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud,
            other
        );

        // The cycle has captured what is here, and the extension loads before the cycle ends.
        var late = new SyncTestExtension();
        _world.Server.BeforePut = (_, name) =>
        {
            if (name == Document)
                process.Load(late);

            return Task.CompletedTask;
        };
        other.Settings.Label.Value = "edited";
        await process.DebouncedSyncAsync();
        _world.Server.BeforePut = null;
        await process.Service.LastLocalSourceApply;

        // That cycle wrote what it captured, which the extension's settings were not part of.
        Assert.That(_world.CloudValues().ContainsKey(s_showHints), Is.False);
        int mark = _world.Server.Requests.Count;

        await process.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                _world.Server.Requests.Skip(mark),
                Is.EqualTo(new[] { List, $"GET {Document}", $"PUT {Document}" })
            );
            Assert.That(_world.CloudDefault(s_showHints)!.GetValue<bool>(), Is.True);
            Assert.That(_world.CloudOwn(s_threadCount, process.EnvironmentId)!.GetValue<int>(), Is.EqualTo(4));
        });
    }

    [Test]
    public async Task Applying_another_environments_edit_records_nothing_and_saves_the_settings()
    {
        var here = new SyncTestExtension();
        var there = new SyncTestExtension();
        SettingsSyncExtensionTestProcess first = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud,
            here
        );
        SettingsSyncExtensionTestProcess second = await _world.LaunchEnabledAsync(
            "PC-2",
            SettingsSyncEnableChoice.UseCloud,
            there
        );
        here.Settings.ShowHints.Value = false;
        await first.DebouncedSyncAsync();
        int puts = Puts();

        await second.SyncAsync();

        // Right after the apply, before another cycle could have pushed an entry.
        Assert.Multiple(() =>
        {
            Assert.That(there.Settings.ShowHints.Value, Is.False);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(
                second.Saved<SyncTestExtension>(nameof(SyncTestSettings.ShowHints))?.GetValue<bool>(),
                Is.False
            );
        });

        // Nothing was recorded, so nothing goes up.
        await second.DebouncedSyncAsync();
        await second.SyncAsync();
        Assert.That(Puts(), Is.EqualTo(puts));
    }

    [Test]
    public async Task A_synced_value_reaches_the_settings_file_of_settings_that_never_report_a_change()
    {
        var here = new QuietTestExtension();
        here.Settings.Level.Value = 5;
        await _world.LaunchEnabledAsync("PC-1", SettingsSyncEnableChoice.ReplaceCloud, here);

        var there = new QuietTestExtension();
        SettingsSyncExtensionTestProcess second = await _world.LaunchEnabledAsync(
            "PC-2",
            SettingsSyncEnableChoice.UseCloud,
            there
        );

        // The next start of that home reads the file.
        var restarted = new QuietTestExtension();
        new ExtensionSettingsStore(SettingsSyncExtensionTestProcess.SettingsPath(second.Process.Home)).Restore(
            restarted,
            restarted.Settings
        );

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudDefault(s_level)!.GetValue<int>(), Is.EqualTo(5));
            Assert.That(there.Settings.Level.Value, Is.EqualTo(5));
            Assert.That(
                second.Saved<QuietTestExtension>(nameof(QuietTestSettings.Level))?.GetValue<int>(),
                Is.EqualTo(5)
            );
            Assert.That(restarted.Settings.Level.Value, Is.EqualTo(5));
        });
    }

    // The Settings dialog's selector is for the settings its pages show. An extension's page has no mark and no way to
    // split a Shared setting, so an edit there is every environment's.
    [Test]
    public async Task An_edit_of_a_shared_setting_is_every_environments_whatever_the_dialogs_selector_says()
    {
        var here = new SyncTestExtension();
        var there = new SyncTestExtension();
        SettingsSyncExtensionTestProcess first = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud,
            here
        );
        SettingsSyncExtensionTestProcess second = await _world.LaunchEnabledAsync(
            "PC-2",
            SettingsSyncEnableChoice.UseCloud,
            there
        );
        // Both environments have their own value of the setting, as after it was PerEnvironment in an earlier version of
        // the extension. Each would hide an edit of the default from its environment.
        _world.Server.Update(Account, Document, content =>
            content["values"]![s_showHints]!["environments"] = new JsonObject
            {
                [first.EnvironmentId] = true,
                [second.EnvironmentId] = true,
            }
        );
        await first.SyncAsync();

        first.Service.EditScope = SettingsSyncEditScope.ThisEnvironment;
        here.Settings.ShowHints.Value = false;
        (SettingsSyncSlot Slot, bool Removed)[] recorded =
        [
            .. first.Outbox.Where(entry => entry.Key == s_showHints).Select(entry => (entry.Slot, entry.Removed)),
        ];
        await first.DebouncedSyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(recorded, Is.EqualTo(new[] { (SettingsSyncSlot.Every, false) }));
            Assert.That(_world.CloudDefault(s_showHints)!.GetValue<bool>(), Is.False);
            Assert.That(_world.CloudHasOwn(s_showHints, first.EnvironmentId), Is.False);
            Assert.That(_world.CloudHasOwn(s_showHints, second.EnvironmentId), Is.False);
            Assert.That(here.Settings.ShowHints.Value, Is.False);
            Assert.That(there.Settings.ShowHints.Value, Is.False);
        });
    }

    // What the Settings dialog reads to mark a row and to edit another environment's values (#5192) covers the settings
    // of settings.json only.
    [Test]
    public async Task The_per_key_values_of_the_settings_dialog_do_not_cover_extension_settings()
    {
        SettingsSyncExtensionTestProcess process = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud,
            new SyncTestExtension()
        );

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudHasDefault(s_showHints), Is.True);
            Assert.That(process.Service.GetKeyValues(s_showHints), Is.Null);
            Assert.That(process.Service.GetKeyValues(s_threadCount), Is.Null);
        });
    }

    // At startup the first cycle runs while the extensions are still loading.
    [Test]
    public async Task An_edit_the_last_run_left_goes_up_before_its_extension_loads_and_is_not_rolled_back()
    {
        string home = _world.NewHome();
        var extension = new SyncTestExtension();
        SettingsSyncExtensionTestProcess process = await _world.LaunchAsync(home, "PC-1", [extension]);
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _world.Server.Offline = true;
        extension.Settings.ShowHints.Value = false;
        extension.Settings.ThreadCount.Value = 16;
        await process.DebouncedSyncAsync();
        Assert.That(
            process.Outbox.Select(entry => entry.Key).Distinct(),
            Is.EquivalentTo(new[] { s_showHints, s_threadCount })
        );
        _world.Close(process);
        _world.Server.Offline = false;

        SettingsSyncExtensionTestProcess next = await _world.LaunchAsync(home, "PC-1");

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudDefault(s_showHints)!.GetValue<bool>(), Is.False);
            Assert.That(_world.CloudOwn(s_threadCount, next.EnvironmentId)!.GetValue<int>(), Is.EqualTo(16));
            Assert.That(next.Outbox, Is.Empty);
        });

        var loaded = new SyncTestExtension();
        await next.LoadAsync(loaded);
        await next.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(loaded.Settings.ShowHints.Value, Is.False);
            Assert.That(loaded.Settings.ThreadCount.Value, Is.EqualTo(16));
            Assert.That(_world.CloudDefault(s_showHints)!.GetValue<bool>(), Is.False);
            Assert.That(_world.CloudOwn(s_threadCount, next.EnvironmentId)!.GetValue<int>(), Is.EqualTo(16));
        });
    }

    [Test]
    public async Task An_unloaded_extension_is_no_longer_followed_and_its_keys_stay()
    {
        SettingsSyncExtensionTestProcess process = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud
        );
        var extension = new SyncTestExtension();
        int package = await process.LoadAsync(extension);
        await process.DebouncedSyncAsync();
        string before = _world.CloudValues().ToJsonString();
        Assert.That(_world.CloudHasDefault(s_showHints), Is.True);

        process.Unload(package);
        extension.Settings.ShowHints.Value = false;
        extension.Settings.ThreadCount.Value = 16;

        Assert.That(process.Outbox, Is.Empty);
        await process.SyncAsync();
        Assert.That(_world.CloudValues().ToJsonString(), Is.EqualTo(before));
    }

    [Test]
    public async Task Removing_an_environment_removes_its_own_values_of_extension_settings()
    {
        SettingsSyncExtensionTestProcess first = await _world.LaunchEnabledAsync(
            "PC-1",
            SettingsSyncEnableChoice.ReplaceCloud,
            new SyncTestExtension()
        );
        SettingsSyncExtensionTestProcess second = await _world.LaunchEnabledAsync(
            "PC-2",
            SettingsSyncEnableChoice.UseCloud,
            new SyncTestExtension()
        );
        Assert.That(_world.CloudHasOwn(s_threadCount, second.EnvironmentId), Is.True);

        await first.Service.RemoveEnvironmentAsync(second.EnvironmentId);

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudHasOwn(s_threadCount, second.EnvironmentId), Is.False);
            Assert.That(_world.CloudHasOwn(s_threadCount, first.EnvironmentId), Is.True);
            Assert.That(_world.CloudHasDefault(s_showHints), Is.True);
        });
    }

    // A key is the full name of the extension's type and the setting's, so a renamed type has new keys. They are filled
    // from this home's settings, which extensionsSettings.json gives the new type from the former name's, and the
    // former keys stay, as those of an extension that is not installed do.
    [Test]
    public async Task A_renamed_extension_syncs_under_its_new_name_and_its_former_keys_stay()
    {
        // What the build from before the rename left: the settings under the former name, in the home's file and in
        // the cloud.
        string formerShowHints = $"{RenamedSyncTestExtension.FormerName}.{nameof(SyncTestSettings.ShowHints)}";
        string formerThreadCount = $"{RenamedSyncTestExtension.FormerName}.{nameof(SyncTestSettings.ThreadCount)}";
        string home = _world.NewHome();
        Directory.CreateDirectory(home);
        new JsonObject
        {
            [RenamedSyncTestExtension.FormerName] = new JsonObject
            {
                [nameof(SyncTestSettings.ShowHints)] = false,
                [nameof(SyncTestSettings.ThreadCount)] = 16,
            },
        }.JsonSave(SettingsSyncExtensionTestProcess.SettingsPath(home));
        await _world.LaunchEnabledAsync("PC-0", SettingsSyncEnableChoice.ReplaceCloud);
        _world.Server.Update(Account, Document, content =>
        {
            JsonObject values = content["values"]!.AsObject();
            values[formerShowHints] = new JsonObject { ["default"] = false };
            values[formerThreadCount] = new JsonObject
            {
                ["environments"] = new JsonObject { ["before-the-rename"] = 16 },
            };
        });
        string showHints = _world.CloudValues()[formerShowHints]!.ToJsonString();
        string threadCount = _world.CloudValues()[formerThreadCount]!.ToJsonString();

        var renamed = new RenamedSyncTestExtension();
        SettingsSyncExtensionTestProcess after = await _world.LaunchAsync(home, "PC-1", [renamed]);
        await after.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        string renamedShowHints = Key<RenamedSyncTestExtension>(nameof(SyncTestSettings.ShowHints));
        string renamedThreadCount = Key<RenamedSyncTestExtension>(nameof(SyncTestSettings.ThreadCount));
        Assert.Multiple(() =>
        {
            Assert.That(renamed.Settings.ShowHints.Value, Is.False);
            Assert.That(renamed.Settings.ThreadCount.Value, Is.EqualTo(16));
            Assert.That(_world.CloudDefault(renamedShowHints)!.GetValue<bool>(), Is.False);
            Assert.That(_world.CloudOwn(renamedThreadCount, after.EnvironmentId)!.GetValue<int>(), Is.EqualTo(16));
            Assert.That(_world.CloudValues()[formerShowHints]!.ToJsonString(), Is.EqualTo(showHints));
            Assert.That(_world.CloudValues()[formerThreadCount]!.ToJsonString(), Is.EqualTo(threadCount));
        });
    }

    [Test]
    public async Task On_a_home_that_already_syncs_extension_settings_are_off_until_they_are_turned_on()
    {
        string home = _world.NewHome();
        // A build from before the document turned sync on.
        SettingsSyncExtensionTestProcess old = await _world.LaunchAsync(home, "PC-1", withDocument: false);
        await old.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _world.Close(old);

        var extension = new SyncTestExtension();
        SettingsSyncExtensionTestProcess process = await _world.LaunchAsync(home, "PC-1", [extension]);
        extension.Settings.ShowHints.Value = false;
        await process.DebouncedSyncAsync();
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Service.Documents, Does.Contain(Document));
            Assert.That(process.Process.Status.EnabledDocuments, Does.Not.Contain(Document));
            Assert.That(process.Outbox, Is.Empty);
            Assert.That(_world.Cloud(), Is.Null);
            Assert.That(_world.Server.Requests, Does.Not.Contain($"GET {Document}"));
        });

        await process.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, [Document]);

        Assert.Multiple(() =>
        {
            Assert.That(process.Process.Status.EnabledDocuments, Does.Contain(Document));
            // The cloud did not have the document, so it is uploaded from here.
            Assert.That(_world.CloudDefault(s_showHints)!.GetValue<bool>(), Is.False);
            Assert.That(_world.CloudOwn(s_threadCount, process.EnvironmentId)!.GetValue<int>(), Is.EqualTo(4));
        });
    }

    private static string Key<TExtension>(string setting)
        where TExtension : Beutl.Extensibility.Extension => SettingsSyncExtensionTestProcess.Key<TExtension>(setting);

    // The scopes the settings type declares, as the document reads them.
    private static (string Name, SettingSyncScope Scope)[] Scopes(Type settingsType) =>
        [.. SettingsSyncScopes.Read(settingsType).Select(setting => (setting.Name, setting.Scope))];

    private int Puts() => _world.Server.Requests.Count(request => request == $"PUT {Document}");
}
