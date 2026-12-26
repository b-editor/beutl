using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The Settings dialog with another environment chosen in its scope selector (#5192): the pages show and change that
// environment's settings, and nothing on this PC changes.
public sealed partial class SettingsSyncDialogTests
{
    private const string GpuKey = "Graphics.SelectedGpuName";
    private const string ClampKey = "Editor.ClampResizeToOriginalLength";

    [AvaloniaTest]
    public async Task Changing_one_setting_of_another_environment_takes_three_clicks_and_changes_nothing_here()
    {
        await TestReset.ResetShellAsync();
        (DialogEnvironment here, SettingsSyncTestProcess mac, SettingsSyncTestProcess studio) =
            await LaunchThreeEnvironmentsAsync();
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = CreateDialog(viewModel);
        try
        {
            FAFrame frame = await ShowAsync(dialog, viewModel);
            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);
            Control thisPCsPage = page;
            EditorSettingsPageViewModel thisPCsEditor = viewModel.Editor;
            ComboBox scopeBox = ScopeBox(page);

            // "All environments", "This environment (name)", then the others by name, not in the order they registered.
            Assert.That(
                scopeBox
                    .Items.Cast<SettingsSyncScopeOption>()
                    .Select(option => (option.Label.Value, option.EnvironmentId)),
                Is.EqualTo(
                    new[]
                    {
                        (SettingsStrings.SettingsScope_AllEnvironments, (string?)null),
                        (string.Format(SettingsStrings.SettingsScope_ThisEnvironment, "PC-1"), null),
                        ("MacBook Air", mac.EnvironmentId),
                        ("Studio PC", studio.EnvironmentId),
                    }
                )
            );

            // The selector, the environment, the value.
            int clicks = 0;
            Click(scopeBox);
            Assert.That(scopeBox.IsDropDownOpen, Is.True);
            await CaptureAsync(dialog, "other-environment-selector-open");
            Click((Control)scopeBox.ContainerFromIndex(2)!);
            page = await WaitForOtherViewModelAsync(frame, thisPCsEditor);
            Assert.Multiple(() =>
            {
                Assert.That(page, Is.TypeOf<EditorSettingsPage>(), "The same page is shown again.");
                Assert.That(viewModel.Editor, Is.Not.SameAs(thisPCsEditor));
                Assert.That(page.DataContext, Is.SameAs(viewModel.Editor));
                Assert.That(
                    page,
                    Is.Not.SameAs(thisPCsPage),
                    "Built again, not handed another view model while shown."
                );
                Assert.That(
                    ((SettingsSyncScopeOption)ScopeBox(page).SelectedItem!).EnvironmentId,
                    Is.EqualTo(mac.EnvironmentId)
                );
                // What is edited outside the dialog meanwhile is this PC's, recorded as it is with no dialog open.
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
                // The other environment's values: its own one of the scroll direction, and the default otherwise.
                Assert.That(Toggle(page, SwapKey).IsChecked, Is.True);
                Assert.That(Toggle(page, SeekKey).IsChecked, Is.True);
                Assert.That(here.Configuration.EditorConfig.SwapTimelineScrollDirection.Value, Is.False);
                Assert.That(frame.CanGoBack, Is.False, "The pages gone to before showed this PC's settings.");
            });
            AssertOnTitleRow(dialog, page);

            Click(Toggle(page, SeekKey));
            Assert.Multiple(() =>
            {
                Assert.That(clicks, Is.EqualTo(3));
                Assert.That(
                    here.Outbox.Select(entry => (entry.Key, entry.Slot, entry.EnvironmentId)),
                    Is.EqualTo(new[] { (SeekKey, SettingsSyncSlot.Environment, (string?)mac.EnvironmentId) })
                );
                Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            });

            // An edit made outside the dialog, such as a toggle on the timeline, is this PC's.
            here.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
            Assert.That(
                here.Outbox.Where(entry => entry.Key == ClampKey).Select(entry => (entry.Slot, entry.EnvironmentId)),
                Is.EqualTo(new[] { (SettingsSyncSlot.Default, (string?)null) })
            );

            await here.PushEditsAsync();
            Assert.Multiple(() =>
            {
                Assert.That(CloudOwnValue(SeekKey, mac.EnvironmentId)!.GetValue<bool>(), Is.False);
                Assert.That(CloudSlots(SeekKey)["default"]!.GetValue<bool>(), Is.True);
                Assert.That(CloudOwnValue(SeekKey, here.Service.EnvironmentId), Is.Null);
                Assert.That(CloudSlots(ClampKey)["default"]!.GetValue<bool>(), Is.False);
                Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
                Assert.That(here.Outbox, Is.Empty);
                // The row now differs between the environments, and still shows the other environment's value.
                Assert.That(Toggle(page, SeekKey).IsChecked, Is.False);
            });
            await HeadlessTestHelpers.WaitUntilAsync(() => Part(Row(page, SeekKey), "Mark").IsEffectivelyVisible);

            // That environment takes the value at its next sync.
            await mac.SyncAsync();
            Assert.That(mac.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);

            // What a sync brings for the environment shows on the page, and is no edit.
            mac.Configuration.EditorConfig.AutoAdjustSceneDuration.Value = !mac.Configuration
                .EditorConfig
                .AutoAdjustSceneDuration
                .Value;
            await mac.SyncAsync();
            bool expected = mac.Configuration.EditorConfig.AutoAdjustSceneDuration.Value;
            await here.Service.SyncNowAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                Toggle(page, "Editor.AutoAdjustSceneDuration").IsChecked == expected
            );
            Assert.That(here.Outbox, Is.Empty);

            void Click(Control control)
            {
                clicks++;
                HeadlessTestHelpers.Click(control, move: true, ticks: 3);
            }
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A settings page writes settings while it is created, loaded and left, without the user's doing: its view model
    // puts a number back into its range and falls back to a choice this PC has, and its boxes drop a selection their
    // lists lack. None of that is an edit of the other environment.
    [AvaloniaTest]
    public async Task Opening_every_page_for_another_environment_and_closing_the_dialog_records_nothing()
    {
        await TestReset.ResetShellAsync();
        (DialogEnvironment here, SettingsSyncTestProcess mac, _) = await LaunchThreeEnvironmentsAsync();
        // Values as another PC, or a newer build on it, can have them: below what this build's pages allow, and
        // choices this PC does not have.
        _server.Update(Account, Settings, content =>
        {
            JsonObject values = content["values"]!.AsObject();
            SetOwn(values, "VersionControl.LargeMediaWarningThresholdMb", mac.EnvironmentId, 0);
            SetOwn(values, "Editor.IdleUnloadTimeoutMinutes", mac.EnvironmentId, 0);
            SetOwn(values, "Editor.TimelineLayerSize", mac.EnvironmentId, 9);
            SetOwn(values, "Editor.ToneMappingMode", mac.EnvironmentId, 99);
            SetOwn(values, "ProxyStore.DefaultPreset", mac.EnvironmentId, 99);
            SetOwn(values, "ProxyStore.MaxTotalBytes", mac.EnvironmentId, 1);
            // Values the pages' boxes put back into their own ranges once they are loaded: a maximum below its
            // minimum, and values beyond what a slider or a number box takes.
            SetOwn(values, "Editor.NodeCacheMaxPixels", mac.EnvironmentId, 10);
            SetOwn(values, "Editor.NodeCacheMinPixels", mac.EnvironmentId, 500);
            SetOwn(values, "Editor.ToneMappingExposure", mac.EnvironmentId, 9);
            SetOwn(values, "Editor.DisplayPeakLuminance", mac.EnvironmentId, 20000);
            SetOwn(values, "Editor.PreviewGuideOpacity", mac.EnvironmentId, 3);
            SetOwn(values, GpuKey, mac.EnvironmentId, "A GPU this PC does not have");
            SetOwn(values, "AiAgent.DefaultRuntimeProviderId", mac.EnvironmentId, "a-cli-this-pc-does-not-have");
            SetOwn(values, "Terminal.FontFamily", mac.EnvironmentId, "A font this PC does not have");
            SetOwn(values, "View.UICulture", mac.EnvironmentId, "fr-FR");
            SetOwn(values, "View.Theme", mac.EnvironmentId, "an-extension.theme-this-pc-does-not-have");
        });
        await here.Service.SyncNowAsync();
        int puts = _server.PutCount;

        SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = CreateDialog(viewModel);
        try
        {
            FAFrame frame = await ShowAsync(dialog, viewModel);
            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);
            page = await ChooseAsync(frame, mac.EnvironmentId);

            foreach ((Type pageType, Func<SettingsDialogViewModel, object> context) in s_syncedPages)
            {
                page = Navigate(frame, pageType, context(viewModel));
                // What the page's sections hold is laid out too.
                foreach (
                    OptionsDisplayItem row in page.GetVisualDescendants()
                        .OfType<OptionsDisplayItem>()
                        .Where(row => row.Expands)
                        .ToArray()
                )
                    row.IsExpanded = true;

                await Task.Delay(50);
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(here.Outbox, Is.Empty, $"{pageType.Name} recorded something while it was shown.");
                    Assert.That(
                        Selector(page).IsEffectivelyVisible || pageType == typeof(InformationPage),
                        Is.True,
                        pageType.Name
                    );
                });
            }

            // The suspension that covers a page's loading ends, or the result above would say nothing: an edit on the
            // last page is recorded.
            page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);
            HeadlessTestHelpers.Click(Toggle(page, SwapKey), move: true, ticks: 3);
            Assert.That(here.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { SwapKey }));
            HeadlessTestHelpers.Click(Toggle(page, SwapKey), move: true, ticks: 3);
            await here.PushEditsAsync();
            Assert.That(here.Outbox, Is.Empty);
            puts = _server.PutCount;

            foreach ((Type pageType, Func<SettingsDialogViewModel, object> context) in s_syncedPages)
                Navigate(frame, pageType, context(viewModel));
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }

        // Read before any cycle, which would drop an entry that changes nothing in the cloud.
        IReadOnlyList<SettingsSyncOutboxEntry> afterClosing = here.Outbox;
        viewModel.Dispose();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(afterClosing, Is.Empty);
            Assert.That(here.Outbox, Is.Empty);
            Assert.That(_server.PutCount, Is.EqualTo(puts));
            Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
        });
    }

    [AvaloniaTest]
    public async Task Editing_every_row_shown_for_another_environment_leaves_this_PC_as_it_was()
    {
        await TestReset.ResetShellAsync();
        (DialogEnvironment here, SettingsSyncTestProcess mac, _) = await LaunchThreeEnvironmentsAsync();
        string settingsFile = Path.Combine(here.Home, "settings.json");
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = CreateDialog(viewModel);
        try
        {
            FAFrame frame = await ShowAsync(dialog, viewModel);
            // The other environment is chosen on the page whose boxes choose from lists.
            Control page = Navigate(frame, typeof(ViewSettingsPage), viewModel.View);

            // This PC as it is before the other environment is chosen: the configuration the dialog's pages were given,
            // the app's own, what is on disk, and what the app shows by.
            string configuration = Snapshot(here.Configuration);
            string appConfiguration = Snapshot(TestShell.Configuration);
            byte[] settings = File.ReadAllBytes(settingsFile);
            ThemeVariant theme = Application.Current!.ActualThemeVariant;
            CultureInfo culture = CultureInfo.CurrentUICulture;
            string cloudWithoutMac = CloudWithout(mac.EnvironmentId);

            page = await ChooseAsync(frame, mac.EnvironmentId);
            var edited = new List<string>();
            var notRecorded = new List<string>();
            var nothingToChoose = new List<string>();
            foreach ((Type pageType, Func<SettingsDialogViewModel, object> context) in s_syncedPages)
            {
                page = Navigate(frame, pageType, context(viewModel));
                // Showing the page wrote nothing: what is recorded so far is what the rows edited so far wrote.
                Assert.That(
                    here.Outbox.Select(entry => entry.Key).Except(edited),
                    Is.Empty,
                    $"{pageType.Name} recorded something while it was shown."
                );
                OptionsDisplayItem[] rows =
                [
                    .. page.GetVisualDescendants()
                        .OfType<OptionsDisplayItem>()
                        .Where(row => row.IsEffectivelyVisible && SettingsSyncRow.GetKeys(row) is not null),
                ];
                foreach (OptionsDisplayItem row in rows)
                {
                    string[] keys = SettingsSyncRow.SplitKeys(SettingsSyncRow.GetKeys(row));
                    // A setting only its own PC sets has no editor here.
                    if (row.ActionButton is Border { Name: "ReadOnlyValue" })
                        continue;

                    // A row further down is scrolled to, and a row that opens holds its editors inside.
                    row.BringIntoView();
                    row.IsExpanded = row.Expands;
                    HeadlessTestHelpers.Render(2);

                    long before = LastWrite(here, keys);
                    bool? changed = Edit(row);
                    Assert.That(changed, Is.Not.False, $"{pageType.Name}: no editor found for {keys[0]}.");
                    HeadlessTestHelpers.Render(2);
                    if (changed is null)
                    {
                        nothingToChoose.Add(keys[0]);
                        continue;
                    }

                    edited.AddRange(keys);
                    if (LastWrite(here, keys) == before)
                        notRecorded.Add(keys[0]);
                }
            }

            // The test app has one theme, and a machine without monospace fonts has one terminal font, so those lists
            // can have nothing else to choose.
            Assert.That(nothingToChoose, Is.SubsetOf(new[] { "View.Theme", "Terminal.FontFamily" }));

            IReadOnlyList<SettingsSyncOutboxEntry> recorded = here.Outbox;
            Assert.Multiple(() =>
            {
                Assert.That(
                    edited,
                    Has.Count.GreaterThan(40),
                    "Most of the dialog's synced rows are edited for the other environment."
                );
                Assert.That(notRecorded, Is.Empty, "Each edit is a write for the other environment.");
                Assert.That(recorded.Select(entry => entry.EnvironmentId), Is.All.EqualTo(mac.EnvironmentId));
                Assert.That(recorded.Select(entry => entry.Slot), Is.All.EqualTo(SettingsSyncSlot.Environment));
                Assert.That(
                    recorded.Select(entry => entry.Key).Where(SettingsSyncScopes.IsOwnEnvironmentOnly),
                    Is.Empty
                );
            });

            await here.PushEditsAsync();
            Assert.Multiple(() =>
            {
                Assert.That(here.Outbox, Is.Empty);
                Assert.That(here.Service.Status.Value.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
                Assert.That(
                    recorded
                        .Select(entry => entry.Key)
                        .Where(key =>
                            CloudOwnValue(key, mac.EnvironmentId) is null
                            && !CloudSlots(key)["environments"]!.AsObject().ContainsKey(mac.EnvironmentId)
                        ),
                    Is.Empty,
                    "Every edit is the other environment's own value in the cloud."
                );
                // The defaults and every other environment's values are as they were.
                Assert.That(CloudWithout(mac.EnvironmentId), Is.EqualTo(cloudWithoutMac));

                Assert.That(Snapshot(here.Configuration), Is.EqualTo(configuration));
                Assert.That(Snapshot(TestShell.Configuration), Is.EqualTo(appConfiguration));
                Assert.That(File.ReadAllBytes(settingsFile), Is.EqualTo(settings));
                Assert.That(Application.Current!.ActualThemeVariant, Is.EqualTo(theme));
                Assert.That(CultureInfo.CurrentUICulture, Is.EqualTo(culture));
            });

            // Nor does going back to this PC change it, on a page whose boxes are bound to the configuration itself.
            page = Navigate(frame, typeof(TerminalSettingsPage), viewModel.Terminal);
            page = await ChooseAsync(frame, null, SettingsSyncEditScope.AllEnvironments);
            foreach ((Type pageType, Func<SettingsDialogViewModel, object> context) in s_syncedPages)
                Navigate(frame, pageType, context(viewModel));

            Assert.Multiple(() =>
            {
                Assert.That(here.Outbox, Is.Empty);
                Assert.That(Snapshot(here.Configuration), Is.EqualTo(configuration));
                Assert.That(File.ReadAllBytes(settingsFile), Is.EqualTo(settings));
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
            });
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Per the Issue's table: a synced setting the environment has a value of is edited, one only its own PC sets shows
    // its value as text, and a row is hidden when this PC does not know the value. What is about this PC is hidden too.
    [AvaloniaTest]
    public async Task For_another_environment_rows_show_as_text_or_hide_and_come_back_for_this_PC()
    {
        await TestReset.ResetShellAsync();
        (DialogEnvironment here, SettingsSyncTestProcess mac, _) = await LaunchThreeEnvironmentsAsync();
        // As an environment whose build does not know a per-environment setting, and so never uploaded a value of it.
        _server.Update(Account, Settings, content =>
            ((JsonObject)content["values"]!["Editor.NodeCacheMaxPixels"]!["environments"]!).Remove(mac.EnvironmentId)
        );
        await here.Service.SyncNowAsync();
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = CreateDialog(viewModel);
        try
        {
            FAFrame frame = await ShowAsync(dialog, viewModel);
            Control page = Navigate(frame, typeof(PerformanceSettingsPage), viewModel.Performance);
            OptionsDisplayItem gpu = Row(page, GpuKey);
            Control gpuEditor = gpu.ActionButton!;
            Assert.Multiple(() =>
            {
                Assert.That(gpuEditor, Is.InstanceOf<ComboBox>());
                Assert.That(UnsyncedRows(page).Where(row => !row.IsEffectivelyVisible), Is.Empty);
                Assert.That(Row(page, "Editor.NodeCacheMaxPixels").IsEffectivelyVisible, Is.True);
            });

            page = await ChooseAsync(frame, mac.EnvironmentId);
            gpu = Row(page, GpuKey);
            Assert.Multiple(() =>
            {
                // The GPU is chosen from that PC's own: its name is shown, with why there is no box.
                Assert.That(ReadOnlyText(gpu), Is.EqualTo("Apple M3"));
                Assert.That(
                    ToolTip.GetTip(gpu.ActionButton!),
                    Is.EqualTo(string.Format(SettingsStrings.SettingsScope_OnlyOnItsEnvironment, "MacBook Air"))
                );
                Assert.That(gpu.IsEffectivelyVisible, Is.True);
                // As wide as the box it stands in for at least, so that the row's words wrap as they do beside the box.
                Assert.That(gpu.ActionButton!.MinWidth, Is.EqualTo(gpuEditor.MinWidth).And.GreaterThan(0));
                // The proxy folder is a path of this PC.
                Assert.That(UnsyncedRows(page), Is.Not.Empty);
                Assert.That(UnsyncedRows(page).Where(row => row.IsEffectivelyVisible), Is.Empty);
                // The environment has no value of it.
                Assert.That(Row(page, "Editor.NodeCacheMaxPixels").IsVisible, Is.False);
                Assert.That(Row(page, "Editor.NodeCacheMinPixels").IsEffectivelyVisible, Is.True);
                Assert.That(Row(page, "Editor.FrameCacheMaxSize").ActionButton, Is.InstanceOf<TextBox>());
                Assert.That(Selector(page).IsEffectivelyVisible, Is.True);
                Assert.That(here.Outbox, Is.Empty);
            });
            await CaptureAsync(dialog, "other-environment-performance");

            // The AI agent page: what an agent may do there, and the CLIs that PC has, are only shown. Nothing of this
            // PC's CLIs and of installing for an agent on this PC is.
            page = Navigate(frame, typeof(AiAgentSettingsPage), viewModel.AiAgent);
            Assert.Multiple(() =>
            {
                Assert.That(
                    ReadOnlyText(Row(page, "AiAgent.DefaultPermissionMode")),
                    Is.EqualTo(AgentStrings.Supervised)
                );
                // One row for the provider, its model and the effort, which says nothing while it is left open.
                Assert.That(
                    ReadOnlyText(
                        Row(
                            page,
                            "AiAgent.DefaultRuntimeProviderId AiAgent.DefaultModel AiAgent.DefaultReasoningEffort"
                        )
                    ),
                    Is.EqualTo($"Codex{CultureInfo.CurrentCulture.TextInfo.ListSeparator} a-model")
                );
                Assert.That(Row(page, "AiAgent.SteerOnSend").ActionButton, Is.InstanceOf<ComboBox>());
                Assert.That(Row(page, "AiAgent.FollowLiveMcpEdits").IsEffectivelyVisible, Is.True);
                Assert.That(UnsyncedRows(page).Where(row => row.IsEffectivelyVisible), Is.Empty);
                Assert.That(page.FindControl<Button>("RuntimeRecheck")!.IsEffectivelyVisible, Is.False);
                // The executable editor of a row that was never shown is in no tree at all.
                Assert.That(
                    page.GetVisualDescendants()
                        .OfType<Button>()
                        .Where(button => button.DataContext is AgentProviderRow { HasPathEditor: true })
                        .All(button => !IsShown(button)),
                    Is.True
                );
                Assert.That(page.FindControl<OptionsDisplayItem>("RuntimeAddProvider")!.IsEffectivelyVisible, Is.False);
                Assert.That(
                    page.GetVisualDescendants()
                        .OfType<Button>()
                        .Where(button =>
                            button.IsEffectivelyVisible && Equals(button.Content, SettingsStrings.AiAgents_Install)
                        ),
                    Is.Empty
                );
                Assert.That(
                    page.GetVisualDescendants().OfType<FAInfoBar>().Where(bar => bar.IsEffectivelyVisible),
                    Is.Empty
                );
                // No CLI of this PC was looked for.
                Assert.That(viewModel.AiAgent.RuntimeSettings.ClaudeCodeStatus.Value, Is.Null.Or.Empty);
                Assert.That(viewModel.AiAgent.RuntimeSettings.PendingProbe.IsCompleted, Is.True);
            });
            await CaptureAsync(dialog, "other-environment-ai-agents");

            page = Navigate(frame, typeof(TerminalSettingsPage), viewModel.Terminal);
            Assert.Multiple(() =>
            {
                Assert.That(IsShown(page.FindControl<TextBox>("ShellPathBox")!), Is.False);
                Assert.That(
                    page.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(text =>
                            text.IsEffectivelyVisible
                            && (
                                text.Text == SettingsStrings.TerminalShell
                                || text.Text == SettingsStrings.TerminalShellDescription
                            )
                        ),
                    Is.Empty
                );
                Assert.That(page.FindControl<ComboBox>("FontFamilyBox")!.IsEffectivelyVisible, Is.True);
            });
            await CaptureAsync(dialog, "other-environment-terminal");

            page = Navigate(frame, typeof(VersionControlSettingsPage), viewModel.VersionControl);
            Assert.That(UnsyncedRows(page).Where(row => row.IsEffectivelyVisible), Is.Empty);
            await CaptureAsync(dialog, "other-environment-version-control");

            page = Navigate(frame, typeof(ExtensionsSettingsPage), viewModel.ExtensionsPage);
            Assert.Multiple(() =>
            {
                Assert.That(UnsyncedRows(page), Is.Not.Empty);
                Assert.That(UnsyncedRows(page).Where(row => row.IsEffectivelyVisible), Is.Empty);
                Assert.That(Row(page, "Update.ExtensionUpdates").IsEffectivelyVisible, Is.True);
            });
            await CaptureAsync(dialog, "other-environment-extensions");

            // The display this dialog is on is not that environment's.
            page = Navigate(frame, typeof(PreviewSettingsPage), viewModel.Preview);
            Assert.That(
                viewModel.Preview.DisplayPeakLuminanceDescription.Value,
                Is.EqualTo(SettingsStrings.DisplayPeakLuminance_Description)
            );
            await CaptureAsync(dialog, "other-environment-preview");

            page = Navigate(frame, typeof(ViewSettingsPage), viewModel.View);
            await CaptureAsync(dialog, "other-environment-view");
            page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);
            await CaptureAsync(dialog, "other-environment-editor");

            // The About page is another environment's only where it has a row to edit, which is where it has the
            // selector that says so. Elsewhere it stays this PC's, with everything it shows.
            page = Navigate(frame, typeof(InformationPage), viewModel.Information);
            bool shownForMac = Selector(page).IsEffectivelyVisible;
            Assert.Multiple(() =>
            {
                Assert.That(shownForMac, Is.EqualTo(viewModel.Information.CanDownloadUpdatesAutomatically));
                // A hidden button has no text in the tree, so it is found by what it holds.
                Assert.That(
                    page.GetLogicalDescendants()
                        .OfType<Button>()
                        .Single(button =>
                            button
                                .GetLogicalDescendants()
                                .OfType<TextBlock>()
                                .Any(text => text.Text == SettingsStrings.CopyVersionInfo)
                        )
                        .IsEffectivelyVisible,
                    Is.EqualTo(!shownForMac)
                );
                Assert.That(UnsyncedRows(page).Select(row => row.IsEffectivelyVisible), Is.All.EqualTo(!shownForMac));
            });
            await CaptureAsync(dialog, "other-environment-about");

            // A page without synced settings acts on this PC whatever the selector says.
            PrivacySettingsPageViewModel privacy = viewModel.Privacy;
            page = Navigate(frame, typeof(PrivacySettingsPage), privacy);
            Assert.Multiple(() =>
            {
                Assert.That(
                    page.GetVisualDescendants().OfType<OptionsDisplayItem>().Where(row => !row.IsVisible),
                    Is.Empty
                );
                Assert.That(viewModel.SettingsSync.IsOtherEnvironmentShown.Value, Is.False);
            });

            // Back to this PC: the editors and the rows come back, and edit this PC.
            page = Navigate(frame, typeof(PerformanceSettingsPage), viewModel.Performance);
            Assert.That(ReadOnlyText(Row(page, GpuKey)), Is.EqualTo("Apple M3"));
            page = await ChooseAsync(frame, null, SettingsSyncEditScope.ThisEnvironment);
            Assert.Multiple(() =>
            {
                Assert.That(Row(page, GpuKey).ActionButton, Is.InstanceOf<ComboBox>());
                Assert.That(UnsyncedRows(page).Where(row => !row.IsEffectivelyVisible), Is.Empty);
                Assert.That(Row(page, "Editor.NodeCacheMaxPixels").IsEffectivelyVisible, Is.True);
                Assert.That(
                    viewModel.Privacy,
                    Is.SameAs(privacy),
                    "The pages without synced settings are not built again."
                );
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
                Assert.That(here.Outbox, Is.Empty);
            });
            HeadlessTestHelpers.Click(Toggle(page, "Editor.IsNodeCacheEnabled"), move: true, ticks: 3);
            Assert.Multiple(() =>
            {
                Assert.That(here.Configuration.EditorConfig.IsNodeCacheEnabled.Value, Is.True);
                Assert.That(
                    here.Outbox.Select(entry => (entry.Key, entry.EnvironmentId)),
                    Is.EqualTo(new[] { ("Editor.IsNodeCacheEnabled", (string?)null) })
                );
            });
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_row_s_menu_uses_the_default_on_the_environment_chosen()
    {
        await TestReset.ResetShellAsync();
        (DialogEnvironment here, SettingsSyncTestProcess mac, _) = await LaunchThreeEnvironmentsAsync();
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = CreateDialog(viewModel);
        try
        {
            FAFrame frame = await ShowAsync(dialog, viewModel);
            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);

            // On this PC the scroll direction is the default's, so there is nothing to go back to.
            HeadlessTestHelpers.Click(Part(Row(page, SwapKey), "Mark"), move: true, ticks: 3);
            ItemsControl list = Part<ItemsControl>(Row(page, SwapKey), "SectionList");
            await WaitForFlyoutAsync(list);
            Assert.That(UseDefaultButton(list).IsEffectivelyVisible, Is.False);
            MarkFlyout(Row(page, SwapKey)).Hide();
            HeadlessTestHelpers.Render(3);

            page = await ChooseAsync(frame, mac.EnvironmentId);
            Assert.That(Toggle(page, SwapKey).IsChecked, Is.True);

            // The mark, the item.
            int clicks = 0;
            Click(Part(Row(page, SwapKey), "Mark"));
            list = Part<ItemsControl>(Row(page, SwapKey), "SectionList");
            await WaitForFlyoutAsync(list);
            Button useDefault = UseDefaultButton(list);
            Assert.Multiple(() =>
            {
                Assert.That(useDefault.IsEffectivelyVisible, Is.True);
                Assert.That(
                    useDefault.Content,
                    Is.EqualTo(string.Format(SettingsStrings.SettingsScope_UseDefaultOn, "MacBook Air"))
                );
            });
            await CaptureAsync(dialog, "other-environment-use-default");
            Click(useDefault);
            Assert.That(clicks, Is.EqualTo(2));

            await HeadlessTestHelpers.WaitUntilAsync(() => CloudOwnValue(SwapKey, mac.EnvironmentId) is null);
            await HeadlessTestHelpers.WaitUntilAsync(() => !Part(Row(page, SwapKey), "Mark").IsEffectivelyVisible);
            Assert.Multiple(() =>
            {
                Assert.That(CloudSlots(SwapKey)["default"]!.GetValue<bool>(), Is.False);
                Assert.That(
                    Toggle(page, SwapKey).IsChecked,
                    Is.False,
                    "The page shows the default the environment now uses."
                );
                Assert.That(here.Configuration.EditorConfig.SwapTimelineScrollDirection.Value, Is.False);
                Assert.That(here.Outbox, Is.Empty);
                Assert.That(MarkFlyout(Row(page, SwapKey)).IsOpen, Is.False);
            });

            await mac.SyncAsync();
            Assert.That(mac.Configuration.EditorConfig.SwapTimelineScrollDirection.Value, Is.False);

            // A per-environment row says whose value a change is.
            page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
            HeadlessTestHelpers.Render(3);
            Assert.That(
                ToolTip.GetTip(Part(Row(page, "Editor.IdleUnloadTimeoutMinutes"), "Badge")),
                Is.EqualTo(string.Format(SettingsStrings.SettingsScope_PerEnvironment_TipFor, "MacBook Air"))
            );

            void Click(Control control)
            {
                clicks++;
                HeadlessTestHelpers.Click(control, move: true, ticks: 3);
            }
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task When_the_environment_chosen_is_removed_the_selector_goes_back_to_all_environments()
    {
        await TestReset.ResetShellAsync();
        (DialogEnvironment here, SettingsSyncTestProcess mac, SettingsSyncTestProcess studio) =
            await LaunchThreeEnvironmentsAsync();
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = CreateDialog(viewModel);
        try
        {
            FAFrame frame = await ShowAsync(dialog, viewModel);
            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);
            page = await ChooseAsync(frame, mac.EnvironmentId);
            EditorSettingsPageViewModel macsEditor = viewModel.Editor;
            Assert.That(Toggle(page, SwapKey).IsChecked, Is.True);

            // Removed on another PC, which this one learns at its next sync.
            await studio.Service.RemoveEnvironmentAsync(mac.EnvironmentId);
            await here.Service.SyncNowAsync();
            page = await WaitForOtherViewModelAsync(frame, macsEditor);

            Assert.Multiple(() =>
            {
                ComboBox scopeBox = ScopeBox(page);
                Assert.That(
                    ((SettingsSyncScopeOption)scopeBox.SelectedItem!).Scope,
                    Is.EqualTo(SettingsSyncEditScope.AllEnvironments)
                );
                Assert.That(
                    scopeBox.Items.Cast<SettingsSyncScopeOption>().Select(option => option.EnvironmentId),
                    Is.EqualTo(new[] { null, null, studio.EnvironmentId })
                );
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
                Assert.That(viewModel.Editor, Is.Not.SameAs(macsEditor));
                Assert.That(page.DataContext, Is.SameAs(viewModel.Editor));
                Assert.That(Toggle(page, SwapKey).IsChecked, Is.False, "This PC's value again.");
                Assert.That(viewModel.SettingsSync.IsEditingOtherEnvironment, Is.False);
            });

            // An edit is this PC's again, for every environment.
            HeadlessTestHelpers.Click(Toggle(page, SeekKey), move: true, ticks: 3);
            Assert.Multiple(() =>
            {
                Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
                Assert.That(
                    here.Outbox.Select(entry => (entry.Key, entry.Slot, entry.EnvironmentId)),
                    Does.Contain((SeekKey, SettingsSyncSlot.Default, (string?)null))
                );
            });

            // Turning sync off for settings ends it the same way, also for an environment that is still there.
            page = await ChooseAsync(frame, studio.EnvironmentId);
            Assert.That(viewModel.SettingsSync.IsEditingOtherEnvironment, Is.True);
            await here.Service.DisableAsync([Settings]);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return !viewModel.SettingsSync.IsEditingOtherEnvironment
                    && frame.Content is Control shown
                    && ReferenceEquals(shown.DataContext, viewModel.Editor);
            });
            Assert.Multiple(() =>
            {
                Assert.That(Selector((Control)frame.Content!).IsEffectivelyVisible, Is.False);
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
            });
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A sync can bring the environment a value the page shown does not take as it is: a slider puts an exposure beyond
    // its range back into it. That is the page's doing while the sync's values go in, and no edit.
    [AvaloniaTest]
    public async Task What_a_sync_brings_for_the_environment_is_not_recorded_where_the_page_shown_puts_it_into_its_range()
    {
        await TestReset.ResetShellAsync();
        (DialogEnvironment here, SettingsSyncTestProcess mac, _) = await LaunchThreeEnvironmentsAsync();
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = CreateDialog(viewModel);
        try
        {
            FAFrame frame = await ShowAsync(dialog, viewModel);
            Control page = Navigate(frame, typeof(PreviewSettingsPage), viewModel.Preview);
            page = await ChooseAsync(frame, mac.EnvironmentId);
            Slider exposure = Row(page, "Editor.ToneMappingExposure")
                .ActionButton!.GetVisualDescendants()
                .OfType<Slider>()
                .Single();
            Assert.That(exposure.Value, Is.Zero);

            // As that environment, or a newer build on it, wrote them.
            _server.Update(Account, Settings, content =>
            {
                JsonObject values = content["values"]!.AsObject();
                SetOwn(values, "Editor.ToneMappingExposure", mac.EnvironmentId, 9);
                SetOwn(values, "Editor.PreviewGuideOpacity", mac.EnvironmentId, 3);
                SetOwn(values, "Editor.DisplayPeakLuminance", mac.EnvironmentId, 20000);
            });
            await here.Service.SyncNowAsync();
            HeadlessTestHelpers.Render(3);
            await Task.Delay(100);
            HeadlessTestHelpers.Render(3);

            Assert.Multiple(() =>
            {
                Assert.That(exposure.Value, Is.EqualTo(exposure.Maximum), "The page shows what its slider can.");
                Assert.That(here.Outbox, Is.Empty);
                Assert.That(
                    CloudOwnValue("Editor.ToneMappingExposure", mac.EnvironmentId)!.GetValue<double>(),
                    Is.EqualTo(9)
                );
            });

            // The page still records the user's edits.
            HeadlessTestHelpers.Click(Toggle(page, "Editor.UseHdrPreview"), move: true, ticks: 3);
            Assert.That(here.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "Editor.UseHdrPreview" }));
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The dialog stops recording for the environment when it closes, so that what its pages write while they are taken
    // down is no edit. A number box takes a number as it is typed, not when it loses the focus, so closing right after
    // typing loses nothing.
    [AvaloniaTest]
    public async Task A_number_typed_for_another_environment_is_kept_when_the_dialog_closes()
    {
        await TestReset.ResetShellAsync();
        (DialogEnvironment here, SettingsSyncTestProcess mac, _) = await LaunchThreeEnvironmentsAsync();
        SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = CreateDialog(viewModel);
        try
        {
            FAFrame frame = await ShowAsync(dialog, viewModel);
            Control page = Navigate(frame, typeof(VersionControlSettingsPage), viewModel.VersionControl);
            page = await ChooseAsync(frame, mac.EnvironmentId);
            var box = (NumericUpDown)Row(page, "VersionControl.LargeMediaWarningThresholdMb").ActionButton!;
            TextBox text = box.GetVisualDescendants().OfType<TextBox>().First();
            text.Focus();
            HeadlessTestHelpers.Render(2);
            text.Text = "123";
            HeadlessTestHelpers.Render(2);
            Assert.That(
                here.Outbox.Select(entry => entry.Key),
                Is.EqualTo(new[] { "VersionControl.LargeMediaWarningThresholdMb" })
            );
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }

        IReadOnlyList<SettingsSyncOutboxEntry> afterClosing = here.Outbox;
        viewModel.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(
                afterClosing.Select(entry => (entry.Key, entry.Value?.ToJsonString(), entry.EnvironmentId)),
                Is.EqualTo(new[] { ("VersionControl.LargeMediaWarningThresholdMb", "123", (string?)mac.EnvironmentId) })
            );
            Assert.That(here.Configuration.VersionControlConfig.LargeMediaWarningThresholdMb.Value, Is.EqualTo(50));
        });
    }

    // A row hidden for the environment chosen still counts for its page's selector, which is what can choose another
    // one. A row its page hides does not: nothing shows it, whatever is chosen.
    [AvaloniaTest]
    public void A_row_hidden_for_the_environment_keeps_what_its_page_says_of_its_visibility()
    {
        var shown = new OptionsDisplayItem();
        var hiddenByItsPage = new OptionsDisplayItem { IsVisible = false };
        var bound = new OptionsDisplayItem { DataContext = false };
        bound.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding("."));
        Assert.Multiple(() =>
        {
            Assert.That(SettingsSyncRow.IsShownByItsPage(shown), Is.True);
            Assert.That(SettingsSyncRow.IsShownByItsPage(hiddenByItsPage), Is.False);
            Assert.That(SettingsSyncRow.IsShownByItsPage(bound), Is.False);
        });

        // As SettingsSyncRow hides a row for another environment, over what the page says.
        using (shown.SetValue(Visual.IsVisibleProperty, false, Avalonia.Data.BindingPriority.Animation))
        using (bound.SetValue(Visual.IsVisibleProperty, false, Avalonia.Data.BindingPriority.Animation))
        {
            bound.DataContext = true;
            Assert.Multiple(() =>
            {
                Assert.That(shown.IsVisible, Is.False);
                Assert.That(SettingsSyncRow.IsShownByItsPage(shown), Is.True);
                Assert.That(bound.IsVisible, Is.False);
                Assert.That(SettingsSyncRow.IsShownByItsPage(bound), Is.True);
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(shown.IsVisible, Is.True);
            Assert.That(bound.IsVisible, Is.True);
        });
    }

    // The pages with synced settings, with the view model the dialog opens each with.
    private static readonly (Type Page, Func<SettingsDialogViewModel, object> Context)[] s_syncedPages =
    [
        (typeof(ViewSettingsPage), viewModel => viewModel.View),
        (typeof(EditorSettingsPage), viewModel => viewModel.Editor),
        (typeof(PreviewSettingsPage), viewModel => viewModel.Preview),
        (typeof(PerformanceSettingsPage), viewModel => viewModel.Performance),
        (typeof(VersionControlSettingsPage), viewModel => viewModel.VersionControl),
        (typeof(TerminalSettingsPage), viewModel => viewModel.Terminal),
        (typeof(AiAgentSettingsPage), viewModel => viewModel.AiAgent),
        (typeof(ExtensionsSettingsPage), viewModel => viewModel.ExtensionsPage),
        (typeof(InformationPage), viewModel => viewModel.Information),
    ];

    // This PC with two other environments. The Studio PC registers before the MacBook Air and is listed after it. The
    // MacBook Air has its own value of the scroll direction, and values of its own PC that this one only shows.
    private async Task<(
        DialogEnvironment Here,
        SettingsSyncTestProcess Mac,
        SettingsSyncTestProcess Studio
    )> LaunchThreeEnvironmentsAsync()
    {
        DialogEnvironment here = Launch("PC-1");
        await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncTestProcess studio = LaunchOther("Studio PC", OSPlatform.Windows);
        await studio.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        SettingsSyncTestProcess mac = LaunchOther("MacBook Air", OSPlatform.OSX);
        mac.Configuration.EditorConfig.AutoUnloadIdleProject.Value = false;
        mac.Configuration.GraphicsConfig.SelectedGpuName.Value = "Apple M3";
        mac.Configuration.AiAgentConfig.DefaultPermissionMode.Value = "Supervised";
        mac.Configuration.AiAgentConfig.DefaultRuntimeProviderId.Value = "codex";
        mac.Configuration.AiAgentConfig.DefaultModel.Value = "a-model";
        await mac.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        mac.Service.EditScope = SettingsSyncEditScope.ThisEnvironment;
        mac.Configuration.EditorConfig.SwapTimelineScrollDirection.Value = true;
        mac.Service.EditScope = SettingsSyncEditScope.Auto;
        await mac.SyncAsync();
        await here.Service.SyncNowAsync();
        return (here, mac, studio);
    }

    private SettingsSyncTestProcess LaunchOther(string machineName, OSPlatform platform)
    {
        var process = new SettingsSyncTestProcess(_server, NewHome(), machineName, platform);
        _disposables.Add(process);
        process.SignIn(Account);
        return process;
    }

    private static SettingsDialog CreateDialog(SettingsDialogViewModel viewModel)
    {
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        return dialog;
    }

    // Shows the dialog on its About page, which needs no account, with its navigation pane open.
    private static async Task<FAFrame> ShowAsync(SettingsDialog dialog, SettingsDialogViewModel viewModel)
    {
        viewModel.GoToSettingsPage();
        dialog.Show();
        HeadlessTestHelpers.Render(3);
        FANavigationView nav = dialog.FindControl<FANavigationView>("nav")!;
        FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
        nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Left;
        nav.IsPaneOpen = true;
        await WaitForEntranceAsync(frame);
        return frame;
    }

    // Chooses in the page's selector, with two real clicks: another environment by its id, or one of the two choices
    // of this PC by its scope. Returns the page the dialog then shows.
    private static async Task<Control> ChooseAsync(
        FAFrame frame,
        string? environmentId,
        SettingsSyncEditScope scope = SettingsSyncEditScope.Auto
    )
    {
        var page = (Control)frame.Content!;
        ComboBox box = ScopeBox(page);
        HeadlessTestHelpers.Click(box, move: true, ticks: 3);
        int index = box
            .Items.Cast<SettingsSyncScopeOption>()
            .ToList()
            .FindIndex(option => option.EnvironmentId == environmentId && option.Scope == scope);
        Assert.That(index, Is.GreaterThanOrEqualTo(0), "The selector lists the choice.");
        object? shownOver = page.DataContext;
        HeadlessTestHelpers.Click((Control)box.ContainerFromIndex(index)!, move: true, ticks: 3);
        return await WaitForOtherViewModelAsync(frame, shownOver);
    }

    // Until the dialog shows its page over another view model than the one given, and has laid it out. The frame keeps
    // one page of each kind, so it is the same page that is shown again.
    private static async Task<Control> WaitForOtherViewModelAsync(FAFrame frame, object? shownOver)
    {
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return frame.Content is Control { DataContext: { } context } && !ReferenceEquals(context, shownOver);
            },
            message: "The dialog did not show the page again."
        );
        HeadlessTestHelpers.Render(3);
        return (Control)frame.Content!;
    }

    private static ToggleSwitch Toggle(Control page, string key) => (ToggleSwitch)Row(page, key).ActionButton!;

    private static bool IsShown(Control control) => control.IsAttachedToVisualTree() && control.IsEffectivelyVisible;

    // The rows of the page without a synced setting.
    private static OptionsDisplayItem[] UnsyncedRows(Control page) =>
        [
            .. page.GetVisualDescendants()
                .OfType<OptionsDisplayItem>()
                .Where(row =>
                    row.GetVisualAncestors().OfType<OptionsDisplayItem>().FirstOrDefault() is null
                    && SettingsSyncRow.GetKeys(row) is null
                ),
        ];

    // What a row shows where its editor was, for a setting only its own PC sets.
    private static string? ReadOnlyText(OptionsDisplayItem row) =>
        row.ActionButton is Border { Name: "ReadOnlyValue", Child: TextBlock text } ? text.Text : null;

    private static Button UseDefaultButton(ItemsControl list) =>
        list.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("use-default"));

    private static void SetOwn(JsonObject values, string key, string environmentId, JsonNode? value)
    {
        JsonObject slots = values[key] as JsonObject ?? [];
        values[key] = slots;
        JsonObject own = slots["environments"] as JsonObject ?? [];
        slots["environments"] = own;
        own[environmentId] = value;
    }

    // The sequence of the last write recorded for any of the keys, or 0. A write that replaces an entry has a new one.
    private static long LastWrite(DialogEnvironment environment, string[] keys) =>
        environment
            .Outbox.Where(entry => keys.Contains(entry.Key))
            .Select(entry => entry.Sequence)
            .DefaultIfEmpty(0)
            .Max();

    // Every section of a configuration as settings.json would hold it.
    private static string Snapshot(GlobalConfiguration configuration) =>
        string.Join(
            "\n",
            configuration.Sections.Select(section =>
                $"{section.Key}: {CoreSerializer.SerializeToJsonObject(section.Config).ToJsonString()}"
            )
        );

    // The synced settings in the cloud without one environment's own values: the defaults and everyone else's.
    private string CloudWithout(string environmentId)
    {
        JsonObject values = _server.Read(Account, Settings)!["values"]!.AsObject();
        foreach ((string _, JsonNode? node) in values)
        {
            if (
                node is JsonObject slots
                && slots["environments"] is JsonObject own
                && own.Remove(environmentId)
                && own.Count == 0
            )
                slots.Remove("environments");
        }

        return values.ToJsonString();
    }

    // Changes what a row's editor holds, as the user's hand does: a click where a click does it, and otherwise the
    // editor's own value, which its binding then writes as it writes the user's choice. False when the row has no
    // editor this knows, and null when its list has nothing else to choose.
    private static bool? Edit(OptionsDisplayItem row)
    {
        if ((row.ActionButton ?? row.Content as Control) is not { } host)
            return false;

        // The accent color row starts from the app's theme when its check box is ticked, which the test app has none
        // of; one of its colors sets both of its settings.
        if (host.GetVisualDescendants().OfType<ListBox>().FirstOrDefault() is { ItemCount: > 1 } colors)
        {
            colors.SelectedIndex = (colors.SelectedIndex + 2) % colors.ItemCount;
            return true;
        }

        foreach (Control control in host.GetSelfAndVisualDescendants().OfType<Control>())
        {
            switch (control)
            {
                case ToggleSwitch { IsEffectivelyEnabled: true } toggle:
                    HeadlessTestHelpers.Click(toggle, move: true, ticks: 2);
                    return true;
                case ToggleSwitch toggle:
                    toggle.IsChecked = toggle.IsChecked != true;
                    return true;
                case CheckBox check:
                    check.IsChecked = check.IsChecked != true;
                    return true;
                case ComboBox { ItemCount: > 1 } box:
                    box.SelectedIndex = (Math.Max(box.SelectedIndex, 0) + 1) % box.ItemCount;
                    return true;
                case ComboBox:
                    return null;
                case NumericUpDown number:
                    decimal value = number.Value ?? 0;
                    number.Value = value + 1 <= number.Maximum ? value + 1 : value - 1;
                    return true;
                case Slider slider:
                    double step = slider.TickFrequency > 0 ? slider.TickFrequency : 1;
                    slider.Value = slider.Value + step <= slider.Maximum ? slider.Value + step : slider.Value - step;
                    return true;
                case SimpleColorPickerButton picker:
                    picker.Color = picker.Color == Colors.Crimson ? Colors.SeaGreen : Colors.Crimson;
                    return true;
                case TextBox text:
                    text.Text = double.TryParse(text.Text, CultureInfo.CurrentCulture, out double number2)
                        ? (number2 + 1).ToString(CultureInfo.CurrentCulture)
                        : text.Text + "x";
                    return true;
            }
        }

        return false;
    }
}
