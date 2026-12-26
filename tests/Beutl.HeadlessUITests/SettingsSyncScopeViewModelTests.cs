using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels.SettingsPages;
using FluentIcons.Common;

namespace Beutl.HeadlessUITests;

// The Settings dialog's scope selector and row marks (#5089), on the real settings sync service against the in-memory
// server: each home is an environment with its own configuration.
[TestFixture, NonParallelizable]
public sealed class SettingsSyncScopeViewModelTests
{
    private const string Account = "user-1";
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string SharedKey = "Editor.SeekOnTimelineClick";
    private const string PerEnvironmentKey = "Editor.FrameCacheMaxSize";

    private readonly List<IDisposable> _disposables = [];
    private readonly List<string> _homes = [];
    private FakeSettingsSyncServer _server = null!;

    [SetUp]
    public void SetUp() => _server = new FakeSettingsSyncServer();

    [TearDown]
    public void TearDown()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
            _disposables[i].Dispose();
        _disposables.Clear();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }

        _homes.Clear();
    }

    [AvaloniaTest]
    public async Task The_selector_shows_only_while_sync_is_on_for_the_settings_document()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        SettingsSyncScopeViewModel scope = Open(process);
        Assert.Multiple(() =>
        {
            Assert.That(scope.IsSyncOn.Value, Is.False);
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
        });

        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        Assert.Multiple(() =>
        {
            Assert.That(scope.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
            Assert.That(
                scope.Options.Select(option => option.Label.Value),
                Is.EqualTo(
                    new[]
                    {
                        SettingsStrings.SettingsScope_AllEnvironments,
                        string.Format(SettingsStrings.SettingsScope_ThisEnvironment, process.Service.EnvironmentName),
                    }
                )
            );
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        });

        // The shortcuts stay on, but the dialog edits settings.
        scope.SelectedOption.Value = scope.Options[1];
        await process.Service.DisableAsync([Settings]);
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.IsSyncOn.Value);
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));

        // Turned on again from the dialog's Account page, the selector starts over.
        await process.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, [Settings]);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        Assert.Multiple(() =>
        {
            Assert.That(scope.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        });

        await process.Service.DisableAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.IsSyncOn.Value);
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
    }

    [AvaloniaTest]
    public async Task The_selector_shows_only_while_a_row_of_synced_settings_is_attached()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        SettingsSyncScopeViewModel scope = Open(process);
        SettingsSyncRowViewModel row = Row(scope, SharedKey);
        Assert.That(scope.IsSelectorVisible.Value, Is.False, "Sync is off.");

        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSelectorVisible.Value);

        // A page without synced settings, such as the key map: the rows have left. Sync stays on, and so does the choice.
        scope.SelectedOption.Value = scope.Options[1];
        row.Detach();
        Assert.Multiple(() =>
        {
            Assert.That(scope.IsSyncOn.Value, Is.True);
            Assert.That(scope.IsSelectorVisible.Value, Is.False);
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
        });

        // A row of settings that are not synced, or that this build does not know, does not bring the selector back.
        Row(scope, "Editor.LastMediaDirectory");
        Row(scope, "Editor.NoSuchSetting");
        Assert.That(scope.IsSelectorVisible.Value, Is.False);

        // A page with synced settings again.
        SettingsSyncRowViewModel perEnvironment = Row(scope, PerEnvironmentKey);
        Assert.Multiple(() =>
        {
            Assert.That(scope.IsSelectorVisible.Value, Is.True);
            Assert.That(scope.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
            Assert.That(perEnvironment.IsBadgeVisible.Value, Is.True);
        });

        await process.Service.DisableAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.IsSelectorVisible.Value);

        // The dialog closed with a row still attached.
        await process.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSelectorVisible.Value);
        scope.Dispose();
        Assert.That(scope.IsSelectorVisible.Value, Is.False);
    }

    // Every page with synced settings has its own selector on the dialog's one choice. A box that loses its selection
    // while its page loads or leaves writes null, which must not become another choice.
    [AvaloniaTest]
    public async Task A_selector_that_loses_its_selection_does_not_change_the_choice()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncScopeViewModel scope = Open(process);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        scope.SelectedOption.Value = scope.Options[1];
        string sentence = string.Format(
            SettingsStrings.SettingsScope_ApplyChangesTo,
            string.Format(SettingsStrings.SettingsScope_ThisEnvironment, process.Service.EnvironmentName)
        );
        Assert.That(scope.Sentence.Value, Is.EqualTo(sentence));

        scope.SelectedOption.Value = null;

        Assert.Multiple(() =>
        {
            Assert.That(scope.SelectedOption.Value, Is.SameAs(scope.Options[1]));
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
            Assert.That(scope.Sentence.Value, Is.EqualTo(sentence));
        });
    }

    [AvaloniaTest]
    public async Task The_edit_scope_follows_the_selector_while_the_dialog_is_open_and_goes_back_to_auto()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        // A view model that no dialog shows does not take the scope.
        var scope = new SettingsSyncScopeViewModel(process.Service, process.Configuration);
        _disposables.Add(scope);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));

        scope.Open();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));

        scope.SelectedOption.Value = scope.Options[1];
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));

        // A second dialog, such as the browser's, decides while it is open, and gives the scope back.
        var other = new SettingsSyncScopeViewModel(process.Service, process.Configuration);
        _disposables.Add(other);
        await HeadlessTestHelpers.WaitUntilAsync(() => other.IsSyncOn.Value);
        other.Open();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        other.Dispose();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));

        scope.Dispose();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));

        // Opening again starts from "All environments", not from the last choice.
        SettingsSyncScopeViewModel reopened = Open(process);
        await HeadlessTestHelpers.WaitUntilAsync(() => reopened.IsSyncOn.Value);
        Assert.Multiple(() =>
        {
            Assert.That(reopened.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        });
        reopened.Close();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
    }

    // Two Settings dialogs can be open at once: the browser, cloud storage and agent paths open one without looking for
    // another, and a dialog blocks only its owner. An edit must follow the selector of the dialog it is made in.
    [AvaloniaTest]
    public async Task The_dialog_that_has_the_focus_decides_the_edit_scope()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncScopeViewModel first = Open(process);
        await HeadlessTestHelpers.WaitUntilAsync(() => first.IsSyncOn.Value);
        first.SelectedOption.Value = first.Options[1];
        SettingsSyncScopeViewModel second = Open(process);
        await HeadlessTestHelpers.WaitUntilAsync(() => second.IsSyncOn.Value);
        Assert.That(
            process.Service.EditScope,
            Is.EqualTo(SettingsSyncEditScope.AllEnvironments),
            "The second opened last."
        );

        // Back in the first dialog, which shows "This environment".
        first.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));

        second.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));

        // Closing the dialog that has the focus gives the scope back to the other one.
        first.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
        first.Close();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));

        // A dialog that is closed takes nothing with the focus.
        first.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        second.Close();
        first.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
    }

    [AvaloniaTest]
    public async Task All_environments_writes_a_shared_settings_default_and_drops_this_environments_own_value()
    {
        const string Key = "Editor.TimelineLayerSize";
        (SettingsSyncTestProcess first, SettingsSyncTestProcess second) = await LaunchTwoAsync();
        // Both environments have their own value, which only "This environment" or a split gives.
        await first.Service.SplitForThisEnvironmentAsync(Key);
        await SplitAsync(second, () =>
            second.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large
        );
        Assert.That(CloudOwnValue(Key, first.EnvironmentId)!.GetValue<int>(), Is.EqualTo((int)TimelineLayerSize.Small));

        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        Assert.That(scope.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));

        first.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Medium;
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudSlots(Key)["default"]!.GetValue<int>(), Is.EqualTo((int)TimelineLayerSize.Medium));
            Assert.That(
                CloudOwnValue(Key, first.EnvironmentId),
                Is.Null,
                "The edit applies here too, so the own value goes."
            );
            Assert.That(
                CloudOwnValue(Key, second.EnvironmentId)!.GetValue<int>(),
                Is.EqualTo((int)TimelineLayerSize.Large),
                "Another environment keeps its own value."
            );
        });

        // The row's mark shows the value the other environment kept.
        SettingsSyncRowViewModel row = Row(scope, Key);
        Assert.That(
            row.Sections.Value.Single().Groups.Select(Describe),
            Is.EqualTo(
                new[]
                {
                    $"{SettingsStrings.TimelineLayerSize_Medium} | {SettingsStrings.SettingsScope_Default} | PC-1*",
                    $"{SettingsStrings.TimelineLayerSize_Large} | {SettingsStrings.SettingsScope_Environment} | PC-2",
                }
            )
        );
    }

    [AvaloniaTest]
    public async Task This_environment_writes_a_shared_settings_own_value_and_leaves_the_default()
    {
        (SettingsSyncTestProcess first, SettingsSyncTestProcess second) = await LaunchTwoAsync();
        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        scope.SelectedOption.Value = scope.Options.Single(option =>
            option.Scope == SettingsSyncEditScope.ThisEnvironment
        );

        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudSlots(SharedKey)["default"]!.GetValue<bool>(), Is.True);
            Assert.That(CloudOwnValue(SharedKey, first.EnvironmentId)!.GetValue<bool>(), Is.False);
            Assert.That(
                second.Configuration.EditorConfig.SeekOnTimelineClick.Value,
                Is.True,
                "The split stays on its environment."
            );
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_per_environment_setting_is_written_as_this_environments_own_under_either_selector_value(
        bool thisEnvironment
    )
    {
        SettingsSyncEditScope selected = thisEnvironment
            ? SettingsSyncEditScope.ThisEnvironment
            : SettingsSyncEditScope.AllEnvironments;
        (SettingsSyncTestProcess first, SettingsSyncTestProcess second) = await LaunchTwoAsync();
        double others = second.Configuration.EditorConfig.FrameCacheMaxSize.Value;
        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        scope.SelectedOption.Value = scope.Options.Single(option => option.Scope == selected);
        Assert.That(first.Service.EditScope, Is.EqualTo(selected));

        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 4321;
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(PerEnvironmentKey, first.EnvironmentId)!.GetValue<double>(), Is.EqualTo(4321));
            Assert.That(CloudSlots(PerEnvironmentKey).ContainsKey("default"), Is.False);
            Assert.That(second.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(others));
        });
    }

    [AvaloniaTest]
    public async Task The_mark_shows_only_with_two_environments_whose_values_differ()
    {
        SettingsSyncTestProcess first = Launch("PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        SettingsSyncRowViewModel shared = Row(scope, SharedKey);
        SettingsSyncRowViewModel perEnvironment = Row(scope, PerEnvironmentKey);
        SettingsSyncRowViewModel notSynced = Row(scope, "Editor.LastMediaDirectory");
        SettingsSyncRowViewModel unknown = Row(scope, "Editor.NoSuchSetting");

        // One environment, even with its own value apart from the default.
        scope.SelectedOption.Value = scope.Options[1];
        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        scope.SelectedOption.Value = scope.Options[0];
        await first.SyncAsync();
        scope.Refresh();
        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(SharedKey, first.EnvironmentId)!.GetValue<bool>(), Is.False);
            Assert.That(shared.IsMarkVisible.Value, Is.False);
            Assert.That(shared.IsBadgeVisible.Value, Is.False);
            Assert.That(shared.IsVisible.Value, Is.True, "The mark keeps its place while sync is on.");
            Assert.That(perEnvironment.IsMarkVisible.Value, Is.False);
            Assert.That(perEnvironment.IsBadgeVisible.Value, Is.True);
            Assert.That(perEnvironment.IsVisible.Value, Is.True);
            Assert.That(notSynced.Keys, Is.Empty);
            Assert.That(notSynced.IsVisible.Value, Is.False);
            Assert.That(unknown.Keys, Is.Empty);
        });

        // A second environment that uses the default: this one's own value differs from it.
        SettingsSyncTestProcess second = Launch("PC-2");
        second.Configuration.EditorConfig.FrameCacheMaxSize.Value = first
            .Configuration
            .EditorConfig
            .FrameCacheMaxSize
            .Value;
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await first.SyncAsync();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => shared.IsMarkVisible.Value,
            message: "A sync refreshes the rows."
        );
        Assert.Multiple(() =>
        {
            Assert.That(shared.IsVisible.Value, Is.True);
            Assert.That(perEnvironment.IsMarkVisible.Value, Is.False, "Both environments have the same value.");
        });

        // The same value everywhere again: nothing to mark.
        await first.Service.UseDefaultAsync(SharedKey);
        await HeadlessTestHelpers.WaitUntilAsync(() => !shared.IsMarkVisible.Value);

        // A per-environment value that differs is marked beside its badge.
        second.Configuration.EditorConfig.FrameCacheMaxSize.Value += 512;
        await second.SyncAsync();
        await first.SyncAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => perEnvironment.IsMarkVisible.Value);
        Assert.That(perEnvironment.IsBadgeVisible.Value, Is.True);

        // Sync off: no badge and no mark.
        await first.Service.DisableAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !perEnvironment.IsVisible.Value);
        Assert.Multiple(() =>
        {
            Assert.That(perEnvironment.IsBadgeVisible.Value, Is.False);
            Assert.That(perEnvironment.IsMarkVisible.Value, Is.False);
            Assert.That(perEnvironment.Sections.Value, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task An_edit_shows_on_its_row_before_the_cycle_that_pushes_it()
    {
        (SettingsSyncTestProcess first, _) = await LaunchTwoAsync();
        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        SettingsSyncRowViewModel row = Row(scope, SharedKey);
        Assert.That(row.IsMarkVisible.Value, Is.False);
        int puts = _server.PutCount;

        scope.SelectedOption.Value = scope.Options[1];
        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;

        await HeadlessTestHelpers.WaitUntilAsync(() => row.IsMarkVisible.Value);
        Assert.That(_server.PutCount, Is.EqualTo(puts), "The fake clock has not opened the push window.");
    }

    // A refresh runs on the UI thread, about every 100 ms while a slider is dragged. Reading each setting by itself took
    // the home's state lock and parsed its files once per setting (#5166).
    [AvaloniaTest]
    public async Task A_refresh_reads_the_homes_files_once_for_all_its_rows()
    {
        (SettingsSyncTestProcess first, _) = await LaunchTwoAsync();
        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        Row(scope, SharedKey);
        Row(scope, PerEnvironmentKey);
        Row(scope, "View.UseCustomAccentColor", "View.CustomAccentColor");
        SettingsSyncRowViewModel layerSize = Row(scope, "Editor.TimelineLayerSize");

        // An edit that is still in the outbox, which the refresh has to show.
        scope.SelectedOption.Value = scope.Options[1];
        first.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        Assert.That(layerSize.IsMarkVisible.Value, Is.False, "The rows wait for the edits that follow.");

        var reads = new List<string>();
        first.Store.BeforeRead = reads.Add;
        try
        {
            scope.Refresh();
        }
        finally
        {
            first.Store.BeforeRead = null;
        }

        Assert.Multiple(() =>
        {
            Assert.That(
                reads,
                Is.EquivalentTo(
                    new[]
                    {
                        "state.json",
                        "outbox.json",
                        Path.Combine("documents", "settings.json"),
                        Path.Combine("documents", "environments.json"),
                    }
                )
            );
            Assert.That(layerSize.IsMarkVisible.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task The_flyout_groups_the_environments_by_default_and_own_values()
    {
        (SettingsSyncTestProcess first, SettingsSyncTestProcess second) = await LaunchTwoAsync();
        SettingsSyncTestProcess third = Launch("PC-3", OSPlatform.Linux);
        await third.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        // The second environment has its own value, and the third has its own that equals the default.
        await SplitAsync(second, () => second.Configuration.EditorConfig.SeekOnTimelineClick.Value = false);
        await third.Service.SplitForThisEnvironmentAsync(SharedKey);
        await first.SyncAsync();

        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        SettingsSyncValueSection section = Row(scope, SharedKey).Sections.Value.Single();
        Assert.Multiple(() =>
        {
            Assert.That(section.Key, Is.EqualTo(SharedKey));
            Assert.That(section.Title, Is.Null, "A row of one setting needs no name for it.");
            Assert.That(section.CanUseDefault, Is.False, "This environment uses the default already.");
            Assert.That(
                section.Groups.Select(Describe),
                Is.EqualTo(
                    new[]
                    {
                        $"{Strings.On} | {SettingsStrings.SettingsScope_Default} | PC-1*",
                        $"{Strings.Off} | {SettingsStrings.SettingsScope_Environment} | PC-2",
                        $"{Strings.On} | {SettingsStrings.SettingsScope_Environment} | PC-3",
                    }
                )
            );
            Assert.That(section.Groups.Select(group => group.CanSetEveryEnvironment), Is.All.True);
            Assert.That(
                section.Groups[0].Environments[0].DisplayName,
                Is.EqualTo(string.Format(SettingsStrings.SettingsScope_ThisEnvironmentMark, "PC-1"))
            );
            Assert.That(
                section.Groups.SelectMany(group => group.Environments).Select(environment => environment.Icon),
                Is.EqualTo(new[] { Icon.Desktop, Icon.DesktopMac, Icon.DesktopTower })
            );
            Assert.That(
                section.Groups.SelectMany(group => group.Environments).Select(environment => environment.OsName),
                Is.EqualTo(new[] { "Windows", "macOS", "Linux" })
            );
        });

        // From the environment with its own value: its group comes first, and it can give the value up.
        SettingsSyncScopeViewModel secondScope = Open(second);
        await HeadlessTestHelpers.WaitUntilAsync(() => secondScope.IsSyncOn.Value);
        await second.SyncAsync();
        SettingsSyncRowViewModel secondRow = Row(secondScope, SharedKey);
        await HeadlessTestHelpers.WaitUntilAsync(() => secondRow.Sections.Value is [{ Groups.Count: 3 }]);
        SettingsSyncValueSection fromSecond = secondRow.Sections.Value.Single();
        Assert.Multiple(() =>
        {
            Assert.That(fromSecond.CanUseDefault, Is.True);
            Assert.That(
                fromSecond.Groups.Select(Describe),
                Is.EqualTo(
                    new[]
                    {
                        $"{Strings.Off} | {SettingsStrings.SettingsScope_Environment} | PC-2*",
                        $"{Strings.On} | {SettingsStrings.SettingsScope_Default} | PC-1",
                        $"{Strings.On} | {SettingsStrings.SettingsScope_Environment} | PC-3",
                    }
                )
            );
        });
    }

    [AvaloniaTest]
    public async Task A_per_environment_settings_flyout_is_view_only_and_a_row_of_several_settings_names_them()
    {
        (SettingsSyncTestProcess first, SettingsSyncTestProcess second) = await LaunchTwoAsync();
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 2048;
        second.Configuration.EditorConfig.FrameCacheMaxSize.Value = 2048;
        await first.SyncAsync();
        await second.SyncAsync();
        // Per-environment values that differ, with two environments on one of them.
        SettingsSyncTestProcess third = Launch("PC-3");
        third.Configuration.EditorConfig.FrameCacheMaxSize.Value = 512;
        await third.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await SplitAsync(second, () =>
            second.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large
        );
        await SplitAsync(second, () => second.Configuration.ViewConfig.UseCustomAccentColor.Value = true);
        await first.SyncAsync();

        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);

        SettingsSyncValueSection cache = Row(scope, PerEnvironmentKey).Sections.Value.Single();
        Assert.Multiple(() =>
        {
            Assert.That(cache.CanUseDefault, Is.False);
            Assert.That(cache.Groups.Select(group => group.CanSetEveryEnvironment), Is.All.False);
            Assert.That(
                cache.Groups.Select(Describe),
                Is.EqualTo(
                    new[]
                    {
                        $"2048 MB | {SettingsStrings.SettingsScope_Environment} | PC-1*, PC-2",
                        $"512 MB | {SettingsStrings.SettingsScope_Environment} | PC-3",
                    }
                )
            );
        });

        // An enum is written as its row's choice.
        SettingsSyncValueSection layerSize = Row(scope, "Editor.TimelineLayerSize").Sections.Value.Single();
        Assert.That(
            layerSize.Groups.Select(group => group.ValueText),
            Is.EqualTo(new[] { SettingsStrings.TimelineLayerSize_Small, SettingsStrings.TimelineLayerSize_Large })
        );

        // The accent color row edits two settings; only the one that differs is listed, under its name.
        SettingsSyncRowViewModel accent = Row(scope, "View.UseCustomAccentColor", "View.CustomAccentColor");
        Assert.Multiple(() =>
        {
            Assert.That(accent.Keys, Has.Count.EqualTo(2));
            Assert.That(
                accent.Sections.Value.Select(section => (section.Key, section.Title)),
                Is.EqualTo(new[] { ("View.UseCustomAccentColor", (string?)SettingsStrings.UseCustomAccentColor) })
            );
        });
    }

    [AvaloniaTest]
    public async Task Use_the_default_and_set_every_environment_change_the_cloud_and_the_rows()
    {
        (SettingsSyncTestProcess first, SettingsSyncTestProcess second) = await LaunchTwoAsync();
        await SplitAsync(second, () => second.Configuration.EditorConfig.SeekOnTimelineClick.Value = false);
        await first.SyncAsync();

        // "Use the default on this environment", from the environment that has its own value.
        SettingsSyncScopeViewModel secondScope = Open(second);
        await HeadlessTestHelpers.WaitUntilAsync(() => secondScope.IsSyncOn.Value);
        SettingsSyncRowViewModel secondRow = Row(secondScope, SharedKey);
        SettingsSyncValueSection section = secondRow.Sections.Value.Single();
        Assert.That(section.CanUseDefault, Is.True);

        await secondRow.UseDefaultAsync(section);

        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(SharedKey, second.EnvironmentId), Is.Null);
            Assert.That(
                second.Configuration.EditorConfig.SeekOnTimelineClick.Value,
                Is.True,
                "The default applies here at once."
            );
            Assert.That(secondRow.IsMarkVisible.Value, Is.False);
        });

        // "Set every environment to this value", on the group of the other environment's own value.
        await SplitAsync(second, () => second.Configuration.EditorConfig.SeekOnTimelineClick.Value = false);
        await first.SyncAsync();
        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        SettingsSyncRowViewModel row = Row(scope, SharedKey);
        SettingsSyncValueGroup off = row.Sections.Value.Single().Groups.Single(group => !group.IsDefault);
        Assert.That(off.ValueText, Is.EqualTo(Strings.Off));

        await row.SetEveryEnvironmentAsync(off);
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudSlots(SharedKey)["default"]!.GetValue<bool>(), Is.False);
            Assert.That(CloudSlots(SharedKey).ContainsKey("environments"), Is.False);
            Assert.That(first.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(row.IsMarkVisible.Value, Is.False);
        });

        // With sync off the action changes nothing and does not throw.
        await first.Service.DisableAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.IsSyncOn.Value);
        await row.SetEveryEnvironmentAsync(off with { Value = JsonValue.Create(true) });
        Assert.That(first.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
    }

    [AvaloniaTest]
    public void Values_are_written_as_their_rows_show_them()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.SeekOnTimelineClick", JsonValue.Create(true)),
                Is.EqualTo(Strings.On)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.SeekOnTimelineClick", JsonValue.Create(false)),
                Is.EqualTo(Strings.Off)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("View.AppIcon", JsonValue.Create(2)),
                Is.EqualTo(SettingsStrings.AppIcon_FollowTheme)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.TimelineLayerSize", JsonValue.Create(40)),
                Is.EqualTo(SettingsStrings.TimelineLayerSize_Medium)
            );
            // The server can write a whole number with a fraction.
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.TimelineLayerSize", JsonNode.Parse("64.0")),
                Is.EqualTo(SettingsStrings.TimelineLayerSize_Large)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.ToneMappingMode", JsonValue.Create(5)),
                Is.EqualTo(SettingsStrings.ToneMappingMode_None)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("AiAgent.ComposerSendKey", JsonValue.Create("Enter")),
                Is.EqualTo(SettingsStrings.AiAgents_RuntimeComposerSendKeyEnter)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("AiAgent.SteerOnSend", JsonValue.Create(true)),
                Is.EqualTo(AgentStrings.SteerNow)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("AiAgent.DefaultRuntimeProviderId", JsonValue.Create("")),
                Is.EqualTo(SettingsStrings.AiAgents_RuntimeAuto)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("AiAgent.DefaultRuntimeProviderId", JsonValue.Create("claude")),
                Is.EqualTo("Claude Code")
            );
            // The name the user gave a provider of their own stays on its PC.
            Assert.That(
                SettingsSyncValueFormatter.Format("AiAgent.DefaultRuntimeProviderId", JsonValue.Create("my-agent")),
                Is.EqualTo("my-agent")
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("AiAgent.DefaultReasoningEffort", JsonValue.Create("high")),
                Is.EqualTo(AgentStrings.EffortHigh)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Update.ExtensionUpdates", JsonValue.Create(1)),
                Is.EqualTo(SettingsStrings.ExtensionUpdates_WithAppUpdate)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.PreviewGuideKinds", JsonValue.Create(3)),
                Does.Contain(Strings.PreviewGuide_TitleSafe).And.Contain(Strings.PreviewGuide_ActionSafe)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("ProxyStore.MaxTotalBytes", JsonValue.Create(53687091200L)),
                Is.EqualTo("50 GiB")
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Graphics.SelectedGpuName", null),
                Is.EqualTo(SettingsStrings.SelectedGpu_Auto)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Graphics.SelectedGpuName", JsonValue.Create("Radeon")),
                Is.EqualTo("Radeon")
            );
            // Anything else is written as it is, and a value a newer build wrote too.
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.IdleUnloadTimeoutMinutes", JsonValue.Create(10)),
                Is.EqualTo("10")
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.PreviewGuideAspectRatios", JsonValue.Create("9:16, 1:1")),
                Is.EqualTo("9:16, 1:1")
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.TimelineLayerSize", JsonValue.Create(7)),
                Is.EqualTo("7")
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("View.CustomAccentColor", null),
                Is.EqualTo(SettingsStrings.SettingsScope_NotSet)
            );
            Assert.That(
                SettingsSyncValueFormatter.Format("Editor.PreviewGuideAspectRatios", JsonValue.Create("")),
                Is.EqualTo(SettingsStrings.SettingsScope_NotSet)
            );
        });
    }

    private static string Describe(SettingsSyncValueGroup group) =>
        $"{group.ValueText} | {group.KindText} | "
        + string.Join(
            ", ",
            group.Environments.Select(environment => environment.Name + (environment.IsThisEnvironment ? "*" : ""))
        );

    // The first environment on Windows, and a second on macOS that took the cloud's values. Their per-environment
    // settings are their own from the start.
    private async Task<(SettingsSyncTestProcess First, SettingsSyncTestProcess Second)> LaunchTwoAsync()
    {
        SettingsSyncTestProcess first = Launch("PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestProcess second = Launch("PC-2", OSPlatform.OSX);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await first.SyncAsync();
        return (first, second);
    }

    private SettingsSyncTestProcess Launch(string machineName, OSPlatform? platform = null)
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-scope-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        var process = new SettingsSyncTestProcess(_server, home, machineName, platform);
        _disposables.Add(process);
        process.SignIn(Account);
        return process;
    }

    // A dialog opened on the environment.
    private SettingsSyncScopeViewModel Open(SettingsSyncTestProcess process)
    {
        var scope = new SettingsSyncScopeViewModel(process.Service, process.Configuration);
        _disposables.Add(scope);
        scope.Open();
        return scope;
    }

    private static SettingsSyncRowViewModel Row(SettingsSyncScopeViewModel scope, params string[] keys)
    {
        SettingsSyncRowViewModel row = scope.CreateRow(keys);
        row.Attach();
        return row;
    }

    // An edit recorded as the environment's own value, as its dialog on "This environment" records it, and pushed.
    private static async Task SplitAsync(SettingsSyncTestProcess process, Action edit)
    {
        process.Service.EditScope = SettingsSyncEditScope.ThisEnvironment;
        try
        {
            edit();
        }
        finally
        {
            process.Service.EditScope = SettingsSyncEditScope.Auto;
        }

        await process.SyncAsync();
    }

    private JsonObject CloudSlots(string key) => _server.Read(Account, Settings)!["values"]![key]!.AsObject();

    private JsonNode? CloudOwnValue(string key, string environmentId) =>
        _server.Read(Account, Settings)!["values"]![key]?["environments"]?[environmentId];
}
