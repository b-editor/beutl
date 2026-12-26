using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Language;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using Microsoft.Extensions.Time.Testing;
using OverlayLayer = Avalonia.Controls.Primitives.OverlayLayer;

namespace Beutl.HeadlessUITests;

// The Settings dialog with settings sync on (#5089): the scope selector, the rows' badges and marks, and the mark's
// flyout, driven with real clicks against the real service and the in-memory server.
[TestFixture, NonParallelizable]
public sealed partial class SettingsSyncDialogTests
{
    private const string Account = "user-1";
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string SeekKey = "Editor.SeekOnTimelineClick";
    private const string SwapKey = "Editor.SwapTimelineScrollDirection";

    // Every row of the Settings dialog that edits a synced setting, by page.
    private static readonly (Type Page, string[] Keys)[] s_rows =
    [
        (
            typeof(ViewSettingsPage),
            [
                "View.Theme",
                "View.AppIcon",
                "View.UICulture",
                "View.UseCustomAccentColor",
                "View.CustomAccentColor",
                "View.UseNativeContextMenus",
                "View.ReduceMotion",
            ]
        ),
        (
            typeof(EditorSettingsPage),
            [
                "Editor.AutoAdjustSceneDuration",
                "Editor.SwapTimelineScrollDirection",
                "Editor.SeekOnTimelineClick",
                "Editor.TimelineAutoScrollMode",
                "Editor.TimeDisplayFormat",
                "Editor.ClampResizeToOriginalLength",
                "Editor.ShowTimelineThumbnailsByDefault",
                "Editor.TimelineLayerSize",
                "Editor.EnablePointerLockInProperty",
                "Editor.AutoUnloadIdleProject",
                "Editor.IdleUnloadTimeoutMinutes",
            ]
        ),
        (
            typeof(PreviewSettingsPage),
            [
                "Editor.PreviewSourceMode",
                "Editor.UseHdrPreview",
                "Editor.ToneMappingMode",
                "Editor.ToneMappingExposure",
                "Editor.DisplayPeakLuminance",
                "Editor.IsPreviewGuideEnabled",
                "Editor.PreviewGuideKinds",
                "Editor.PreviewGuideColor",
                "Editor.PreviewGuideOpacity",
                "Editor.PreviewGuideGridColumns",
                "Editor.PreviewGuideGridRows",
                "Editor.PreviewGuideAspectRatios",
            ]
        ),
        (
            typeof(PerformanceSettingsPage),
            [
                "Graphics.SelectedGpuName",
                "Editor.IsFrameCacheEnabled",
                "Editor.FrameCacheMaxSize",
                "Editor.FrameCacheScale",
                "Editor.FrameCacheColorType",
                "Editor.IsNodeCacheEnabled",
                "Editor.NodeCacheMaxPixels",
                "Editor.NodeCacheMinPixels",
                "ProxyStore.MaxTotalBytes",
                "ProxyStore.DefaultPreset",
            ]
        ),
        (
            typeof(VersionControlSettingsPage),
            [
                "VersionControl.EnableForNewProjects",
                "VersionControl.AutoCommitOnSave",
                "VersionControl.AutoCommitOnClose",
                "VersionControl.UseLfsWhenAvailable",
                "VersionControl.LargeMediaWarningThresholdMb",
            ]
        ),
        (
            typeof(TerminalSettingsPage),
            ["Terminal.ColorScheme", "Terminal.FontFamily", "Terminal.FontSize", "Terminal.ScrollbackLines"]
        ),
        (
            typeof(AiAgentSettingsPage),
            [
                "AiAgent.DefaultRuntimeProviderId",
                "AiAgent.DefaultModel",
                "AiAgent.DefaultReasoningEffort",
                "AiAgent.DefaultPermissionMode",
                "AiAgent.ComposerSendKey",
                "AiAgent.SteerOnSend",
                "AiAgent.SuggestNextMessage",
                "AiAgent.EnableNotifications",
                "AiAgent.EnableNotificationSound",
                "AiAgent.FollowLiveMcpEdits",
            ]
        ),
        (typeof(ExtensionsSettingsPage), ["Update.ExtensionUpdates"]),
        (typeof(InformationPage), ["Update.AutoDownload"]),
    ];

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

    // A mistyped key shows nothing, so each page's keys are pinned here and checked against the settings' scopes. A page
    // with synced settings has one scope selector: without it, its edits would follow a choice the page does not show.
    [AvaloniaTest]
    public void Every_row_key_names_a_synced_setting_and_its_page_has_one_scope_selector()
    {
        foreach ((Type pageType, string[] expected) in s_rows)
        {
            var page = (Control)Activator.CreateInstance(pageType)!;
            string[] keys = Keys(page);
            Assert.Multiple(() =>
            {
                Assert.That(keys, Is.EqualTo(expected), pageType.Name);
                Assert.That(
                    page.GetLogicalDescendants().OfType<SettingsSyncScopeSelector>().Count(),
                    Is.EqualTo(1),
                    $"{pageType.Name} needs one scope selector."
                );
                foreach (string key in keys)
                {
                    Assert.That(
                        SettingsSyncScopes.All.TryGetValue(key, out SettingSyncScope scope)
                            && scope != SettingSyncScope.NotSynced,
                        Is.True,
                        $"{key} on {pageType.Name} is not a synced setting."
                    );
                }
            });
        }

        // A page without synced settings has neither.
        foreach (
            Type pageType in new[] { typeof(PrivacySettingsPage), typeof(KeyMapSettingsPage), typeof(FontSettingsPage) }
        )
        {
            var page = (Control)Activator.CreateInstance(pageType)!;
            Assert.Multiple(() =>
            {
                Assert.That(Keys(page), Is.Empty, pageType.Name);
                Assert.That(page.GetLogicalDescendants().OfType<SettingsSyncScopeSelector>(), Is.Empty, pageType.Name);
            });
        }

        static string[] Keys(Control page) =>
            [
                .. page.GetLogicalDescendants()
                    .OfType<OptionsDisplayItem>()
                    .SelectMany(row => SettingsSyncRow.SplitKeys(SettingsSyncRow.GetKeys(row))),
            ];
    }

    [AvaloniaTest]
    public async Task The_dialog_splits_joins_and_unifies_a_setting_in_the_issue_s_click_counts()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = await LaunchTwoEnvironmentsAsync();
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            // The dialog opens on its Account page otherwise, which this test has no account for.
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FANavigationView nav = dialog.FindControl<FANavigationView>("nav")!;
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Left;
            nav.IsPaneOpen = true;
            await WaitForEntranceAsync(frame);
            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);

            // The selector is at the right end of the title's row, and takes no room of its own: the page starts where
            // the frame does.
            ComboBox scopeBox = ScopeBox(page);
            Assert.Multiple(() =>
            {
                Assert.That(scopeBox.IsEffectivelyVisible, Is.True);
                Assert.That(Offset(page, frame), Is.LessThan(0.5), "The page starts where the frame does.");
                Assert.That(
                    ((SettingsSyncScopeOption)scopeBox.SelectedItem!).Scope,
                    Is.EqualTo(SettingsSyncEditScope.AllEnvironments)
                );
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
            });
            AssertOnTitleRow(dialog, page);

            // The other environment's own value marks its row; a per-environment row has the badge, and the mark too
            // when the environments differ. A row whose values agree shows nothing.
            Assert.Multiple(() =>
            {
                Assert.That(Part(Row(page, SwapKey), "Mark").IsEffectivelyVisible, Is.True);
                Assert.That(Part(Row(page, SwapKey), "Badge").IsEffectivelyVisible, Is.False);
                Assert.That(Part(Row(page, SeekKey), "Mark").IsEffectivelyVisible, Is.False);
                Assert.That(Part(Row(page, SeekKey), "Badge").IsEffectivelyVisible, Is.False);
                Assert.That(Part(Row(page, "Editor.AutoUnloadIdleProject"), "Badge").IsEffectivelyVisible, Is.True);
                Assert.That(Part(Row(page, "Editor.AutoUnloadIdleProject"), "Mark").IsEffectivelyVisible, Is.True);
                Assert.That(Part(Row(page, "Editor.IdleUnloadTimeoutMinutes"), "Badge").IsEffectivelyVisible, Is.True);
                Assert.That(Part(Row(page, "Editor.IdleUnloadTimeoutMinutes"), "Mark").IsEffectivelyVisible, Is.False);
            });
            await CaptureAsync(dialog, "rows-with-mark");

            // Split a setting on this environment: the selector, "This environment", the value.
            int clicks = 0;
            Rect seekRow = Row(page, SeekKey).Bounds;
            Click(scopeBox);
            Assert.That(scopeBox.IsDropDownOpen, Is.True);
            await CaptureAsync(dialog, "scope-selector-open");
            Click((Control)scopeBox.ContainerFromIndex(1)!);
            Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
            Click((Control)Row(page, SeekKey).ActionButton!);
            Assert.Multiple(() =>
            {
                Assert.That(clicks, Is.EqualTo(3));
                Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            });
            await here.PushEditsAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => Part(Row(page, SeekKey), "Mark").IsEffectivelyVisible);
            HeadlessTestHelpers.Render(3);
            Assert.That(Row(page, SeekKey).Bounds, Is.EqualTo(seekRow), "A mark that appears must not move its row.");
            Assert.Multiple(() =>
            {
                Assert.That(CloudSlots(SeekKey)["default"]!.GetValue<bool>(), Is.True);
                Assert.That(CloudOwnValue(SeekKey, here.Service.EnvironmentId)!.GetValue<bool>(), Is.False);
            });

            // Use the default again: the mark, the item.
            clicks = 0;
            Click(Part(Row(page, SeekKey), "Mark"));
            ItemsControl list = Part<ItemsControl>(Row(page, SeekKey), "SectionList");
            await WaitForFlyoutAsync(list);
            await CaptureAsync(dialog, "mark-flyout");
            Button useDefault = list.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.Classes.Contains("use-default"));
            Assert.That(useDefault.IsEffectivelyVisible, Is.True);
            Click(useDefault);
            Assert.That(clicks, Is.EqualTo(2));
            await HeadlessTestHelpers.WaitUntilAsync(() => CloudOwnValue(SeekKey, here.Service.EnvironmentId) is null);
            await HeadlessTestHelpers.WaitUntilAsync(() => !Part(Row(page, SeekKey), "Mark").IsEffectivelyVisible);
            Assert.Multiple(() =>
            {
                Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
                Assert.That(((ToggleSwitch)Row(page, SeekKey).ActionButton!).IsChecked, Is.True);
                Assert.That(MarkFlyout(Row(page, SeekKey)).IsOpen, Is.False, "The flyout closes with its mark.");
            });

            // Set every environment to one value: the mark, the group's chevron, the item.
            clicks = 0;
            Click(Part(Row(page, SwapKey), "Mark"));
            list = Part<ItemsControl>(Row(page, SwapKey), "SectionList");
            await WaitForFlyoutAsync(list);
            Button[] groups =
            [
                .. list.GetVisualDescendants()
                    .OfType<Button>()
                    .Where(button => button.Classes.Contains("group") && button.IsEffectivelyVisible),
            ];
            Assert.Multiple(() =>
            {
                Assert.That(
                    groups.Select(group => ((SettingsSyncValueGroup)group.DataContext!).ValueText),
                    Is.EqualTo(new[] { Strings.Off, Strings.On })
                );
                Assert.That(
                    list.GetVisualDescendants()
                        .OfType<Button>()
                        .Single(button => button.Classes.Contains("use-default"))
                        .IsEffectivelyVisible,
                    Is.False,
                    "This environment uses the default already."
                );
            });
            Click(groups[1]);
            MenuItem setEvery = null!;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                setEvery = dialog
                    .GetVisualDescendants()
                    .OfType<MenuItem>()
                    .FirstOrDefault(item => item.IsEffectivelyVisible)!;
                return setEvery is not null;
            });
            Assert.That(setEvery.Header, Is.EqualTo(SettingsStrings.SettingsScope_SetEveryEnvironment));
            await CaptureAsync(dialog, "mark-flyout-set-every");
            Click(setEvery);
            Assert.That(clicks, Is.EqualTo(3));
            await HeadlessTestHelpers.WaitUntilAsync(() => !CloudSlots(SwapKey).ContainsKey("environments"));
            await HeadlessTestHelpers.WaitUntilAsync(() => !Part(Row(page, SwapKey), "Mark").IsEffectivelyVisible);
            Assert.Multiple(() =>
            {
                Assert.That(CloudSlots(SwapKey)["default"]!.GetValue<bool>(), Is.True);
                Assert.That(here.Configuration.EditorConfig.SwapTimelineScrollDirection.Value, Is.True);
                Assert.That(((ToggleSwitch)Row(page, SwapKey).ActionButton!).IsChecked, Is.True);
            });

            // A per-environment setting's flyout only shows who uses which value.
            OptionsDisplayItem unload = Row(page, "Editor.AutoUnloadIdleProject");
            page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
            HeadlessTestHelpers.Render(3);

            // A per-environment row has an icon where it had words, which the tooltip and assistive technology still get.
            // Its header fills its line in Japanese; the header wraps there, and the icon stays on the header's first line.
            OptionsDisplayItem timeout = Row(page, "Editor.IdleUnloadTimeoutMinutes");
            Control icon = Part(timeout, "Badge");
            Control header = timeout.GetVisualDescendants().OfType<OptionsDisplayItemHeaderPanel>().Single().Children[
                0
            ];
            Rect iconBounds = BoundsIn(icon, timeout);
            Rect headerBounds = BoundsIn(header, timeout);
            AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(icon);
            Assert.Multiple(() =>
            {
                Assert.That(
                    icon.GetVisualDescendants().OfType<FluentIcons.Avalonia.Fluent.FluentIcon>().Single().Icon,
                    Is.EqualTo(FluentIcons.Common.Icon.Laptop)
                );
                Assert.That(icon.GetVisualDescendants().OfType<TextBlock>(), Is.Empty, "No words on the row.");
                Assert.That(ToolTip.GetTip(icon), Is.EqualTo(SettingsStrings.SettingsScope_PerEnvironment_Tip));
                Assert.That(peer.GetName(), Is.EqualTo(SettingsStrings.SettingsScope_PerEnvironment));
                Assert.That(peer.IsContentElement(), Is.True);
                Assert.That(iconBounds.Left, Is.GreaterThanOrEqualTo(headerBounds.Right - 0.5), "Right of the header.");
                Assert.That(
                    iconBounds.Top,
                    Is.GreaterThanOrEqualTo(headerBounds.Top - 1),
                    "On the header's first line."
                );
                Assert.That(
                    iconBounds.Bottom,
                    Is.LessThanOrEqualTo(headerBounds.Top + 22),
                    "On the header's first line."
                );
                Assert.That(
                    iconBounds.Right,
                    Is.LessThanOrEqualTo(BoundsIn((Control)timeout.ActionButton!, timeout).Left)
                );
            });
            await CaptureAsync(dialog, "per-environment-rows");
            Click(Part(unload, "Mark"));
            list = Part<ItemsControl>(unload, "SectionList");
            await WaitForFlyoutAsync(list);
            Assert.That(
                list.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible),
                Is.Empty
            );
            await CaptureAsync(dialog, "per-environment-flyout");
            MarkFlyout(unload).Hide();
            HeadlessTestHelpers.Render(3);

            // The mark of a row that expands opens its flyout and leaves the row as it is.
            page = Navigate(frame, typeof(ViewSettingsPage), viewModel.View);
            OptionsDisplayItem accent = Row(page, "View.UseCustomAccentColor View.CustomAccentColor");
            Assert.That(accent.Expands && !accent.IsExpanded, Is.True);
            Click(Part(accent, "Mark"));
            list = Part<ItemsControl>(accent, "SectionList");
            await WaitForFlyoutAsync(list);
            Assert.That(accent.IsExpanded, Is.False);
            await CaptureAsync(dialog, "row-of-two-settings-flyout");
            MarkFlyout(accent).Hide();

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

        // The view model is disposed as the dialog's owner does, which puts the edit scope back.
        viewModel.Dispose();
        Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
    }

    [AvaloniaTest]
    public async Task Without_sync_the_dialog_has_no_selector_and_its_rows_show_nothing()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = Launch("PC-1");
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        try
        {
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            await WaitForEntranceAsync(frame);
            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);
            // The box inside a selector that was never shown is not in the tree, so the selector itself is asked.
            SettingsSyncScopeSelector selector = Selector(page);
            TextBlock title = Title(page)!;
            Rect titleBounds = BoundsIn(title, dialog);
            Rect firstRow = BoundsIn(Row(page, "Editor.AutoAdjustSceneDuration"), dialog);
            Rect perEnvironmentRow = BoundsIn(Row(page, "Editor.AutoUnloadIdleProject"), dialog);
            Assert.Multiple(() =>
            {
                Assert.That(selector.IsEffectivelyVisible, Is.False);
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
                Assert.That(
                    page.GetVisualDescendants()
                        .OfType<SettingsSyncRowIndicator>()
                        .Where(indicator => indicator.IsVisible),
                    Is.Empty
                );
            });

            // Turning sync on from the dialog shows the selector and the rows' indicators at once, and moves nothing.
            await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return selector.IsEffectivelyVisible;
            });
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
                Assert.That(Part(Row(page, "Editor.AutoUnloadIdleProject"), "Badge").IsEffectivelyVisible, Is.True);
                Assert.That(
                    BoundsIn(title, dialog),
                    Is.EqualTo(titleBounds),
                    "The selector takes no room from the title."
                );
                Assert.That(
                    BoundsIn(Row(page, "Editor.AutoAdjustSceneDuration"), dialog),
                    Is.EqualTo(firstRow),
                    "The page does not move."
                );
                Assert.That(
                    BoundsIn(Row(page, "Editor.AutoUnloadIdleProject"), dialog),
                    Is.EqualTo(perEnvironmentRow),
                    "The icon is on the header's line and leaves the row's height as it is."
                );
            });
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The user asked for the selector at the right end of the page title's row. Titles are each page's own, so each page
    // with synced settings has the selector in its row; the About page has no title and has it on the same line.
    [AvaloniaTest]
    public async Task The_selector_is_at_the_right_end_of_the_title_row_on_every_page_with_synced_settings()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = Launch("PC-1");
        await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FANavigationView nav = dialog.FindControl<FANavigationView>("nav")!;
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Left;
            nav.IsPaneOpen = true;
            await WaitForEntranceAsync(frame);
            (Type Page, object Context)[] pages = PagesWithSyncedSettings(viewModel);
            Assert.That(pages.Select(page => page.Page), Is.EquivalentTo(s_rows.Select(rows => rows.Page)));

            // As on Windows, with its caption buttons over the top right corner, and as on macOS and Linux.
            foreach (bool windows in new[] { true, false })
            {
                ShowAsOnWindows(dialog, windows);
                var tops = new List<double>();
                foreach ((Type pageType, object context) in pages)
                {
                    Control page = Navigate(frame, pageType, context);
                    tops.Add(AssertOnTitleRow(dialog, page));
                    string suffix = windows ? "-windows" : "";
                    if (pageType == typeof(PreviewSettingsPage))
                        await CaptureAsync(dialog, "scope-selector-title-row" + suffix);
                    else if (pageType == typeof(InformationPage))
                        await CaptureAsync(dialog, "scope-selector-about" + suffix);
                }

                Assert.That(
                    tops.Max() - tops.Min(),
                    Is.LessThanOrEqualTo(0.5),
                    "The selector is on the same line on every page."
                );
            }
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The dialog sets no minimum width. 480 is the narrowest the settings pages' layout tests go, and there the navigation
    // pane is closed.
    [AvaloniaTest]
    public async Task In_a_narrow_dialog_the_selector_gives_way_and_does_not_cover_the_title()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = Launch("PC-1");
        await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 480;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FANavigationView nav = dialog.FindControl<FANavigationView>("nav")!;
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            nav.IsPaneOpen = false;
            await WaitForEntranceAsync(frame);
            (Type Page, object Context)[] pages = PagesWithSyncedSettings(viewModel);

            foreach (bool windows in new[] { true, false })
            {
                ShowAsOnWindows(dialog, windows);
                foreach ((Type pageType, object context) in pages)
                {
                    Control page = Navigate(frame, pageType, context);
                    AssertOnTitleRow(dialog, page);
                    ComboBox scopeBox = ScopeBox(page);
                    Assert.That(
                        scopeBox.Bounds.Width,
                        Is.GreaterThan(40),
                        $"{pageType.Name}: the choice stays when the words go."
                    );
                    string suffix = windows ? "-windows" : "";
                    if (pageType == typeof(VersionControlSettingsPage))
                        await CaptureAsync(dialog, "scope-selector-narrow" + suffix);
                    else if (pageType == typeof(InformationPage))
                        await CaptureAsync(dialog, "scope-selector-narrow-about" + suffix);
                }
            }

            // Narrower still, the title leaves too little room for the sentence: its words give way and the choice stays.
            dialog.Width = 400;
            ShowAsOnWindows(dialog, true);
            Control narrow = Navigate(frame, typeof(VersionControlSettingsPage), viewModel.VersionControl);
            AssertOnTitleRow(dialog, narrow);
            await CaptureAsync(dialog, "scope-selector-narrowest-windows");
            TextBlock title = Title(narrow)!;
            Rect titleBounds = BoundsIn(title, dialog);
            TextBlock words = Selector(narrow)
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .First(text => text.Text == viewModel.SettingsSync.LabelBefore);
            Assert.Multiple(() =>
            {
                Assert.That(words.Bounds.Width, Is.Zero, "The words gave way.");
                Assert.That(
                    ToolTip.GetTip(ScopeBox(narrow)),
                    Is.EqualTo(viewModel.SettingsSync.Sentence.Value),
                    "The tooltip keeps the sentence."
                );
            });

            // Without sync the title is where it is with the selector beside it.
            await here.Service.DisableAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return !Selector(narrow).IsEffectivelyVisible;
            });
            HeadlessTestHelpers.Render(3);
            Assert.That(BoundsIn(title, dialog), Is.EqualTo(titleBounds));
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // On a page without synced settings nothing would follow a selector, so such a page has none.
    [AvaloniaTest]
    public async Task The_selector_shows_only_on_a_page_with_rows_of_synced_settings()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = Launch("PC-1");
        await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FANavigationView nav = dialog.FindControl<FANavigationView>("nav")!;
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Left;
            nav.IsPaneOpen = true;
            await WaitForEntranceAsync(frame);

            // The About page's one synced setting is hidden where updates cannot download by themselves.
            var about = (Control)frame.Content!;
            Assert.That(
                Selector(about).IsEffectivelyVisible,
                Is.EqualTo(Row(about, "Update.AutoDownload").IsEffectivelyVisible)
            );

            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);
            ComboBox scopeBox = ScopeBox(page);
            Assert.That(scopeBox.IsEffectivelyVisible, Is.True);
            HeadlessTestHelpers.Click(scopeBox, move: true, ticks: 3);
            HeadlessTestHelpers.Click((Control)scopeBox.ContainerFromIndex(1)!, move: true, ticks: 3);
            Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));

            // The privacy settings are not synced: the page has rows, but none with a setting a selector would act on.
            page = Navigate(frame, typeof(PrivacySettingsPage), viewModel.Privacy);
            Assert.Multiple(() =>
            {
                Assert.That(page.GetVisualDescendants().OfType<OptionsDisplayItem>(), Is.Not.Empty);
                Assert.That(page.GetVisualDescendants().OfType<SettingsSyncScopeSelector>(), Is.Empty);
                Assert.That(viewModel.SettingsSync.IsSelectorVisible.Value, Is.False);
                Assert.That(Offset(page, frame), Is.LessThan(0.5), "The page starts where the frame does.");
            });
            await CaptureAsync(dialog, "page-without-synced-rows");

            // The key map syncs as its own document, which has no scope.
            page = Navigate(frame, typeof(KeyMapSettingsPage), viewModel.KeyMap);
            Assert.That(page.GetVisualDescendants().OfType<SettingsSyncScopeSelector>(), Is.Empty);

            // Another page with synced settings has its own selector, which shows the choice made on the first one. The
            // first page's box left the dialog on the way and did not take the choice with it.
            page = Navigate(frame, typeof(PreviewSettingsPage), viewModel.Preview);
            ComboBox other = ScopeBox(page);
            Assert.Multiple(() =>
            {
                Assert.That(other, Is.Not.SameAs(scopeBox));
                Assert.That(other.IsEffectivelyVisible, Is.True);
                Assert.That(
                    ((SettingsSyncScopeOption)other.SelectedItem!).Scope,
                    Is.EqualTo(SettingsSyncEditScope.ThisEnvironment)
                );
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
            });

            // A second Settings dialog, as a browser tab opens one, takes the scope with its own choice. This dialog
            // takes it back with the focus, so an edit here follows the selector shown here.
            using var second = new SettingsSyncScopeViewModel(here.Service, here.Configuration);
            second.Open();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => here.Service.EditScope == SettingsSyncEditScope.AllEnvironments,
                message: "The dialog opened last decides until another takes the focus."
            );
            dialog.Activate();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => here.Service.EditScope == SettingsSyncEditScope.ThisEnvironment,
                message: "Activating the dialog makes its choice the one in effect."
            );
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The selector is a compact dropdown inside a sentence, so a long environment name must not push the sentence over the
    // title or out of the dialog: the box and its list trim the name.
    [AvaloniaTest]
    public async Task A_long_environment_name_is_trimmed_in_the_selector_and_in_its_list()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = Launch("PC-1");
        await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await here.Service.RenameEnvironmentAsync("The editing workstation in the studio upstairs, next to the window");
        string label = string.Format(SettingsStrings.SettingsScope_ThisEnvironment, here.Service.EnvironmentName);
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            await WaitForEntranceAsync(frame);
            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);
            ComboBox scopeBox = ScopeBox(page);
            Assert.That(scopeBox.Theme, Is.SameAs(dialog.FindResource("LiteComboBoxStyle")));

            HeadlessTestHelpers.Click(scopeBox, move: true, ticks: 3);
            var item = (ComboBoxItem)scopeBox.ContainerFromIndex(1)!;
            TextBlock listed = item.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(listed.Text, Is.EqualTo(label));
                Assert.That(listed.Bounds.Width, Is.LessThanOrEqualTo(328));
                Assert.That(listed.TextLayout.TextLines[0].HasCollapsed, Is.True, "The list trims the name.");
            });
            await CaptureAsync(dialog, "scope-selector-long-name-open");

            HeadlessTestHelpers.Click(item, move: true, ticks: 3);
            TextBlock shown = scopeBox.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == label);
            Assert.Multiple(() =>
            {
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
                Assert.That(scopeBox.Bounds.Width, Is.LessThanOrEqualTo(360));
                Assert.That(shown.TextLayout.TextLines[0].HasCollapsed, Is.True, "The box trims the name.");
                Assert.That(
                    ToolTip.GetTip(scopeBox),
                    Is.EqualTo(string.Format(SettingsStrings.SettingsScope_ApplyChangesTo, label)),
                    "The tooltip has the whole name."
                );
            });
            AssertOnTitleRow(dialog, page);
            await CaptureAsync(dialog, "scope-selector-long-name");
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private const string CaptionButtonsName = "CaptionButtons";

    // Windows draws its caption buttons over the top right corner of the dialog's content, and there the dialog has the
    // selector sit below them. A headless window has no such buttons, so this draws FluentAvalonia's where its window
    // decorations have them: three of its buttons, as high as the title bar its decorations default to, which the dialog
    // leaves as it is.
    private static void ShowAsOnWindows(SettingsDialog dialog, bool windows)
    {
        SettingsSyncScopeSelector.SetSitsBelowCaptionButtons(dialog, windows);
        ShowCaptionButtons(dialog, windows);
    }

    private static void ShowCaptionButtons(SettingsDialog dialog, bool show)
    {
        OverlayLayer layer = OverlayLayer.GetOverlayLayer(dialog)!;
        if (CaptionButtons(dialog) is { } shown)
            layer.Children.Remove(shown);

        if (show)
        {
            var decorations = (ControlTheme)dialog.FindResource(typeof(WindowDrawnDecorations))!;
            double height = (double)
                decorations
                    .Setters.OfType<Setter>()
                    .First(setter => setter.Property == WindowDrawnDecorations.DefaultTitleBarHeightProperty)
                    .Value!;
            var theme = (ControlTheme)dialog.FindResource("FluentDrawnCaptionButton")!;
            var buttons = new StackPanel
            {
                Name = CaptionButtonsName,
                Height = height,
                Orientation = Orientation.Horizontal,
            };
            buttons.Children.Add(new Button { Theme = theme, Content = "\uE738" });
            buttons.Children.Add(new Button { Theme = theme, Content = "\uE739" });
            buttons.Children.Add(
                new Button
                {
                    Theme = theme,
                    Content = "\uE711",
                    FontSize = 16,
                }
            );
            Canvas.SetTop(buttons, 0);
            Canvas.SetRight(buttons, 0);
            layer.Children.Add(buttons);
        }

        HeadlessTestHelpers.Render(3);
    }

    private static Control? CaptionButtons(SettingsDialog dialog) =>
        OverlayLayer.GetOverlayLayer(dialog)!.Children.FirstOrDefault(child => child.Name == CaptionButtonsName);

    private static (Type Page, object Context)[] PagesWithSyncedSettings(SettingsDialogViewModel viewModel) =>
        [
            (typeof(ViewSettingsPage), viewModel.View),
            (typeof(EditorSettingsPage), viewModel.Editor),
            (typeof(PreviewSettingsPage), viewModel.Preview),
            (typeof(PerformanceSettingsPage), viewModel.Performance),
            (typeof(VersionControlSettingsPage), viewModel.VersionControl),
            (typeof(TerminalSettingsPage), viewModel.Terminal),
            (typeof(AiAgentSettingsPage), viewModel.AiAgent),
            (typeof(ExtensionsSettingsPage), viewModel.ExtensionsPage),
            (typeof(InformationPage), viewModel.Information),
        ];

    private static SettingsSyncScopeSelector Selector(Control page) =>
        page.GetVisualDescendants().OfType<SettingsSyncScopeSelector>().Single();

    private static ComboBox ScopeBox(Control page) => Selector(page).FindControl<ComboBox>("ScopeBox")!;

    // The title a page has its selector beside; the About page has none.
    private static TextBlock? Title(Control page) =>
        Selector(page).Parent is Grid { Children: [TextBlock title, ..] } ? title : null;

    // How far a page is from where its frame starts. A page that has just entered can be a hair off.
    private static double Offset(Control page, FAFrame frame)
    {
        Point origin = page.TranslatePoint(default, frame)!.Value;
        return Math.Max(Math.Abs(origin.X), Math.Abs(origin.Y));
    }

    private static Rect BoundsIn(Visual visual, Visual relativeTo) =>
        new(visual.TranslatePoint(default, relativeTo)!.Value, visual.Bounds.Size);

    private static Button CopyVersionButton(Control page) =>
        page.GetVisualDescendants()
            .OfType<Button>()
            .Single(button =>
                button
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(text => text.Text == SettingsStrings.CopyVersionInfo)
            );

    private static SettingsSyncScopeSentencePanel Sentence(Control page) =>
        Selector(page).GetVisualDescendants().OfType<SettingsSyncScopeSentencePanel>().Single();

    // The selector is shown at the right end of the title's row: in the row, right of the title without covering it, and
    // ending where the page's rows end. It is on the title's line or, below caption buttons, at the row's bottom, clear of
    // them. Returns its top in the dialog.
    private static double AssertOnTitleRow(SettingsDialog dialog, Control page)
    {
        string name = page.GetType().Name;
        SettingsSyncScopeSelector selector = Selector(page);
        Rect sentence = BoundsIn(Sentence(page), dialog);
        Border rows = page.GetVisualDescendants()
            .OfType<Border>()
            .First(border => border.Classes.Contains("options-group"));
        Rect row = BoundsIn((Control)selector.Parent!, dialog);
        Assert.Multiple(() =>
        {
            Assert.That(selector.IsEffectivelyVisible, Is.True, name);
            Assert.That(sentence.Width, Is.GreaterThan(0), name);
            Assert.That(
                sentence.Right,
                Is.EqualTo(BoundsIn(rows, dialog).Right).Within(0.5),
                $"{name}: ends where the rows end."
            );
            Assert.That(sentence.Top, Is.GreaterThanOrEqualTo(row.Top - 0.5), $"{name}: in the title's row.");
            Assert.That(sentence.Bottom, Is.LessThanOrEqualTo(row.Bottom + 0.5), $"{name}: in the title's row.");
            if (CaptionButtons(dialog) is { } captionButtons)
            {
                Assert.That(
                    sentence.Intersects(BoundsIn(captionButtons, dialog)),
                    Is.False,
                    $"{name}: clear of the caption buttons."
                );
            }

            if (Title(page) is { } title)
            {
                Rect titleBounds = BoundsIn(title, dialog);
                Assert.That(
                    sentence.Left,
                    Is.GreaterThanOrEqualTo(titleBounds.Right - 0.5),
                    $"{name}: right of the title."
                );
                if (!SettingsSyncScopeSelector.GetSitsBelowCaptionButtons(dialog))
                    Assert.That(
                        sentence.Center.Y,
                        Is.EqualTo(titleBounds.Center.Y).Within(1.5),
                        $"{name}: on the title's line."
                    );

                Assert.That(
                    title.Bounds.Width,
                    Is.GreaterThanOrEqualTo(title.DesiredSize.Width - title.Margin.Left - title.Margin.Right - 0.5),
                    $"{name}: the title keeps its width."
                );
            }
            else
            {
                // The About page: its button to copy the version is below the selector's row.
                Assert.That(
                    BoundsIn(CopyVersionButton(page), dialog).Top,
                    Is.GreaterThanOrEqualTo(row.Bottom - 0.5),
                    $"{name}: above the copy button."
                );
            }
        });
        return sentence.Top;
    }

    // The first page enters on real time, and a navigation that cuts its entrance short leaves the next page offset.
    private static Task WaitForEntranceAsync(FAFrame frame) =>
        HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return frame.Content is Control page
                && page.TranslatePoint(default, frame) is { } origin
                && Math.Abs(origin.X) < 0.01
                && Math.Abs(origin.Y) < 0.01;
        });

    private static Control Navigate(FAFrame frame, Type pageType, object context)
    {
        frame.Navigate(pageType, context, new FASuppressNavigationTransitionInfo());
        HeadlessTestHelpers.Render(3);
        return (Control)frame.Content!;
    }

    private static OptionsDisplayItem Row(Control page, string keys) =>
        page.GetVisualDescendants().OfType<OptionsDisplayItem>().Single(row => SettingsSyncRow.GetKeys(row) == keys);

    private static Control Part(OptionsDisplayItem row, string name) => Part<Control>(row, name);

    private static T Part<T>(OptionsDisplayItem row, string name)
        where T : Control => ((SettingsSyncRowIndicator)row.HeaderAccessory!).FindControl<T>(name)!;

    private static Avalonia.Controls.Primitives.FlyoutBase MarkFlyout(OptionsDisplayItem row) =>
        ((Button)Part(row, "Mark")).Flyout!;

    // Until the open flyout has drawn its groups.
    private static Task WaitForFlyoutAsync(ItemsControl list) =>
        HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return TopLevel.GetTopLevel(list) is not null && list.GetVisualDescendants().OfType<TextBlock>().Any();
        });

    // Popups fade in on real time, so a capture waits for them rather than ticking frames. Where the dialog lays its pages
    // out as on Windows, which it does when the tests run there, the picture has the caption buttons that go with it.
    private static async Task CaptureAsync(SettingsDialog dialog, string name)
    {
        if (!HeadlessCapture.IsRequested)
            return;

        bool addsCaptionButtons =
            SettingsSyncScopeSelector.GetSitsBelowCaptionButtons(dialog) && CaptionButtons(dialog) is null;
        if (addsCaptionButtons)
            ShowCaptionButtons(dialog, true);

        await Task.Delay(500);
        HeadlessTestHelpers.Render(5);
        HeadlessCapture.SaveIfRequested(dialog, "settings-sync", name);
        if (addsCaptionButtons)
            ShowCaptionButtons(dialog, false);
    }

    // This environment with a second one on macOS. The second has its own value of the scroll direction, of the
    // accent color and, per environment, of unloading idle projects.
    private async Task<DialogEnvironment> LaunchTwoEnvironmentsAsync()
    {
        DialogEnvironment here = Launch("PC-1");
        await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        string home = NewHome();
        var other = new SettingsSyncTestProcess(_server, home, "MacBook Air", OSPlatform.OSX);
        _disposables.Add(other);
        other.SignIn(Account);
        other.Configuration.EditorConfig.AutoUnloadIdleProject.Value = false;
        await other.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        other.Service.EditScope = SettingsSyncEditScope.ThisEnvironment;
        other.Configuration.EditorConfig.SwapTimelineScrollDirection.Value = true;
        other.Configuration.ViewConfig.UseCustomAccentColor.Value = true;
        other.Service.EditScope = SettingsSyncEditScope.Auto;
        await other.SyncAsync();
        await here.Service.SyncNowAsync();
        return here;
    }

    private DialogEnvironment Launch(string machineName)
    {
        var environment = new DialogEnvironment(_server, NewHome(), machineName);
        _disposables.Add(environment);
        environment.Accounts.OnNext(new SettingsSyncAccount(Account, _server.For(Account)));
        return environment;
    }

    private string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-dialog-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        return home;
    }

    // The dialog on the environment's own configuration and service, and the shell's other services.
    private static SettingsDialogViewModel CreateDialogViewModel(DialogEnvironment environment)
    {
        MainViewModel main = TestShell.MainViewModel;
        return new SettingsDialogViewModel(
            new DialogServices(main.AppServices, environment.Service, environment.Configuration),
            main._beutlClients,
            TestShell.Extensions
        );
    }

    private JsonObject CloudSlots(string key) => _server.Read(Account, Settings)!["values"]![key]!.AsObject();

    private JsonNode? CloudOwnValue(string key, string environmentId) =>
        _server.Read(Account, Settings)!["values"]![key]?["environments"]?[environmentId];

    private sealed class DialogServices(
        IServiceProvider shell,
        SettingsSyncService service,
        GlobalConfiguration configuration
    ) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(SettingsSyncService) ? service
            : serviceType == typeof(GlobalConfiguration) ? configuration
            : shell.GetService(serviceType);
    }

    // An environment whose configuration the dialog's pages bind to: its own GlobalConfiguration on its own home, and a
    // service that applies on the UI thread as the app's does. Time is a fake clock, so an edit is pushed when the test
    // opens the window.
    private sealed class DialogEnvironment : IDisposable
    {
        public DialogEnvironment(FakeSettingsSyncServer server, string home, string machineName)
        {
            Home = home;
            Directory.CreateDirectory(home);
            Configuration.Save(Path.Combine(home, "settings.json"));
            Store = new SettingsSyncLocalStore(home, SettingsSyncTestProcess.ServerKey);
            Service = new SettingsSyncService(
                Store,
                Configuration,
                null,
                Accounts,
                action =>
                    Dispatcher.UIThread.CheckAccess() ? Run(action) : Dispatcher.UIThread.InvokeAsync(action).GetTask(),
                Time,
                SettingsSyncEnvironmentIdentity.Create(machineName, OSPlatform.Windows.ToString(), home),
                "1.0.0-test"
            );
            Service.Start();
        }

        public string Home { get; }

        public GlobalConfiguration Configuration { get; } = new();

        public BehaviorSubject<SettingsSyncAccount?> Accounts { get; } = new(null);

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));

        public SettingsSyncLocalStore Store { get; }

        public SettingsSyncService Service { get; }

        // The edits not pushed yet.
        public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Store.Locked(() => Store.ReadOutbox().Entries);

        // Opens the window that follows an edit and waits for the cycle it starts.
        public async Task PushEditsAsync()
        {
            Time.Advance(SettingsSyncService.DebounceDelay);
            await Service.LastTriggeredSync;
        }

        public void Dispose()
        {
            Service.Dispose();
            Accounts.Dispose();
        }

        private static Task Run(Action action)
        {
            action();
            return Task.CompletedTask;
        }
    }
}
