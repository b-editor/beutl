using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.Models;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;

namespace Beutl.ViewModels.SettingsPages;

// A row of a settings page, as the search of the settings dialog finds it. The title is the row's header, by which the
// page finds the row again.
internal sealed record SettingsSearchRow(string Title, string? Description = null)
{
    // The title above the row's group.
    public string? Section { get; init; }

    // What else the row has the words of, such as the choices of its list.
    public string[] Choices { get; init; } = [];

    // Whether the row hides while another environment is chosen in the dialog's scope selector, see SettingsSyncRow.
    public bool ThisEnvironmentOnly { get; init; }

    // Whether the page shows the row. Null for a row that is always there.
    public Func<SettingsDialogViewModel, bool>? IsShown { get; init; }

    // The page that a click on the row opens, which the search opens at once.
    public Func<SettingsDialogViewModel, object>? Opens { get; init; }
}

// The rows of a page, by the type of its view model, and what the page says apart from them.
internal sealed record SettingsSearchPage(Type Context, SettingsSearchRow[] Rows, string? Description = null);

// What is on the settings pages, in the order of the pages. The pages are not created for a search, so their rows are
// listed here. SettingsSearchIndexTests compares the list with the pages.
internal static class SettingsSearchIndex
{
    // Reads the texts in the language of the thread.
    public static SettingsSearchPage[] Read() =>
    [
        new(typeof(AccountSettingsPageViewModel),
        [
            new(SettingsStrings.ChangeAccountSettings) { IsShown = settings => settings.Account.SignedIn.Value },
            // Found without an account too: the page asks to sign in, which the sync needs.
            new(SettingsStrings.SettingsSync),
            new(SettingsStrings.RemoteControl, SettingsStrings.RemoteControl_Description)
            {
                IsShown = settings => settings.Account.RemoteControl.IsAvailable,
            },
            new(SettingsStrings.OtherComputers, SettingsStrings.OtherComputers_Description)
            {
                IsShown = settings => settings.Account.OtherComputers.IsAvailable,
            },
        ]),
        new(typeof(ViewSettingsPageViewModel),
        [
            new(SettingsStrings.Theme, SettingsStrings.Theme_Tip)
            {
                Choices = [SettingsStrings.Dark, SettingsStrings.Light, SettingsStrings.HighContrast, SettingsStrings.FollowSystem],
            },
            new(SettingsStrings.AppIcon, SettingsStrings.AppIcon_Description)
            {
                Choices = [SettingsStrings.Dark, SettingsStrings.Light, SettingsStrings.AppIcon_FollowTheme],
            },
            new(SettingsStrings.Language) { Choices = [.. LocalizeService.Instance.SupportedCultures().Select(culture => culture.NativeName)] },
            new(SettingsStrings.AccentColor)
            {
                Choices = [SettingsStrings.UseCustomAccentColor, SettingsStrings.ColorPalette, SettingsStrings.CustomColor],
            },
            new(SettingsStrings.UseNativeContextMenus, SettingsStrings.UseNativeContextMenus_Description)
            {
                IsShown = settings => settings.View.IsNativeContextMenuSupported,
            },
            new(SettingsStrings.ReduceMotion, SettingsStrings.ReduceMotion_Description),
        ]),
        new(typeof(EditorSettingsPageViewModel),
        [
            .. Section(Strings.Timeline,
                new(SettingsStrings.AutoAdjustSceneDuration, SettingsStrings.AutoAdjustSceneDuration_Description),
                new(SettingsStrings.SwapTimelineScrollDirection),
                new(SettingsStrings.SeekOnTimelineClick, SettingsStrings.SeekOnTimelineClick_Description),
                new(SettingsStrings.TimelineAutoScrollMode, SettingsStrings.TimelineAutoScrollMode_Description)
                {
                    Choices =
                    [
                        SettingsStrings.TimelineAutoScrollMode_None,
                        SettingsStrings.TimelineAutoScrollMode_AlwaysFollow,
                        SettingsStrings.TimelineAutoScrollMode_PageScroll,
                    ],
                },
                new(SettingsStrings.TimeDisplayFormat, SettingsStrings.TimeDisplayFormat_Description)
                {
                    Choices =
                    [
                        SettingsStrings.TimeDisplayFormat_Time,
                        SettingsStrings.TimeDisplayFormat_Timecode,
                        SettingsStrings.TimeDisplayFormat_Frames,
                    ],
                },
                new(SettingsStrings.ClampResizeToOriginalLength, SettingsStrings.ClampResizeToOriginalLength_Description),
                new(SettingsStrings.ShowTimelineThumbnailsByDefault, SettingsStrings.ShowTimelineThumbnailsByDefault_Description),
                new(SettingsStrings.ClippingMarkThreshold, SettingsStrings.ClippingMarkThreshold_Description),
                new(SettingsStrings.TimelineLayerSize)
                {
                    Choices =
                    [
                        SettingsStrings.TimelineLayerSize_Small,
                        SettingsStrings.TimelineLayerSize_Medium,
                        SettingsStrings.TimelineLayerSize_Large,
                    ],
                }),
            .. Section(SettingsStrings.PropertyEditor,
                new SettingsSearchRow(SettingsStrings.EnablePointerLockInProperty, SettingsStrings.EnablePointerLockInProperty_Description)),
            .. Section(ExportStrings.Title,
                new SettingsSearchRow(SettingsStrings.NotifiesExportEnd, SettingsStrings.NotifiesExportEnd_Description)),
            .. Section(Strings.FileBrowser,
                new SettingsSearchRow(SettingsStrings.FileDoubleClickAction, SettingsStrings.FileDoubleClickAction_Description)
                {
                    Choices = [Strings.Library_AddAtPlayhead, Strings.FileBrowser_OpenWithDefaultApp, Strings.Preview],
                }),
            .. Section(Strings.Project,
                new(SettingsStrings.DefaultProjectDirectory, SettingsStrings.DefaultProjectDirectory_Description) { ThisEnvironmentOnly = true },
                new(SettingsStrings.AutoUnloadIdleProject, SettingsStrings.AutoUnloadIdleProject_Description),
                new(SettingsStrings.IdleUnloadTimeoutMinutes, SettingsStrings.IdleUnloadTimeoutMinutes_Description)),
            .. Section(SettingsStrings.SharedMediaFolders,
                new SettingsSearchRow(SettingsStrings.SharedMediaFolder_Add, SettingsStrings.SharedMediaFolders_Description) { ThisEnvironmentOnly = true }),
        ]),
        new(typeof(PreviewSettingsPageViewModel),
        [
            new(Strings.PreviewSource) { Choices = [Strings.PreviewSourcePreferProxy, Strings.PreviewSourceForceOriginal] },
            new(Strings.PreviewBar, Strings.PreviewBar_Description),
            new(Strings.PreviewMotionPath, Strings.PreviewMotionPath_Description),
            .. Section(SettingsStrings.ToneMapping,
                new(SettingsStrings.UseHdrPreview, SettingsStrings.UseHdrPreview_Description),
                new(SettingsStrings.ToneMappingMode, SettingsStrings.ToneMappingMode_Description)
                {
                    Choices =
                    [
                        SettingsStrings.ToneMappingMode_Auto,
                        SettingsStrings.ToneMappingMode_None,
                        SettingsStrings.ToneMappingMode_Reinhard,
                        SettingsStrings.ToneMappingMode_ACES,
                        SettingsStrings.ToneMappingMode_Hable,
                        SettingsStrings.ToneMappingMode_FitToDisplay,
                    ],
                },
                new(SettingsStrings.ToneMappingExposure, SettingsStrings.ToneMappingExposure_Description),
                new(SettingsStrings.DisplayPeakLuminance) { IsShown = settings => settings.Preview.IsDisplayPeakLuminanceSupported }),
            .. Section(Strings.PreviewGuides,
                new(SettingsStrings.ShowPreviewGuides, SettingsStrings.ShowPreviewGuides_Description),
                new(SettingsStrings.PreviewGuideKinds)
                {
                    Choices =
                    [
                        Strings.PreviewGuide_TitleSafe,
                        Strings.PreviewGuide_ActionSafe,
                        Strings.PreviewGuide_RuleOfThirds,
                        Strings.PreviewGuide_CenterCross,
                        Strings.PreviewGuide_Diagonals,
                        Strings.PreviewGuide_CustomGrid,
                        Strings.PreviewGuide_AspectRatio,
                        .. AppSafeArea.All.Select(area => area.DisplayName),
                    ],
                },
                new(Strings.PreviewGuide_Color),
                new(Strings.PreviewGuide_Opacity),
                new(Strings.PreviewGuide_GridColumns),
                new(Strings.PreviewGuide_GridRows),
                new(Strings.PreviewGuide_AspectRatios, Strings.PreviewGuide_AspectRatios_Tip)
                {
                    Choices = [.. PreviewGuideAspectRatioPreset.All.Select(preset => preset.ToString()!)],
                }),
        ]),
        new(typeof(PerformanceSettingsPageViewModel),
        [
            .. Section(SettingsStrings.Graphics,
                new SettingsSearchRow(SettingsStrings.SelectedGpu, SettingsStrings.SelectedGpu_Description)),
            .. Section(SettingsStrings.VideoDecoding,
                new(Strings.HardwareAcceleration)
                {
                    ThisEnvironmentOnly = true,
                    IsShown = settings => settings.Performance.Video?.ShowsDecoding.Value == true,
                },
                new(Strings.ThreadCount, Strings.ThreadCount_Description)
                {
                    ThisEnvironmentOnly = true,
                    IsShown = settings => settings.Performance.Video?.ShowsDecoding.Value == true,
                },
                new(SettingsStrings.DecoderPriority)
                {
                    ThisEnvironmentOnly = true,
                    Opens = settings => settings.Performance.DecoderPriority,
                }),
            .. Section(SettingsStrings.VideoEncoding,
                new(Strings.HardwareAcceleration)
                {
                    ThisEnvironmentOnly = true,
                    IsShown = settings => settings.Performance.Video?.ShowsEncoding.Value == true,
                },
                new(Strings.ThreadCount, Strings.ThreadCount_Description)
                {
                    ThisEnvironmentOnly = true,
                    IsShown = settings => settings.Performance.Video?.ShowsEncoding.Value == true,
                }),
            .. Section(Strings.FrameCache,
                new(Strings.RenderSkippedParts, Strings.RenderSkippedParts_Description),
                new(SettingsStrings.EnableFrameCache),
                new(SettingsStrings.FrameCacheMaxSize, SettingsStrings.FrameCacheMaxSize_Description),
                new(SettingsStrings.FrameStorageMaxSize, SettingsStrings.FrameStorageMaxSize_Description),
                new(SettingsStrings.FrameStoragePath, SettingsStrings.FrameStoragePath_Description) { ThisEnvironmentOnly = true },
                new(SettingsStrings.FrameCacheScale)
                {
                    Choices =
                    [
                        SettingsStrings.FrameCacheScale_Original,
                        SettingsStrings.FrameCacheScale_FitToPreviewer,
                        SettingsStrings.FrameCacheScale_Half,
                        SettingsStrings.FrameCacheScale_Quarter,
                    ],
                },
                new(SettingsStrings.FrameCacheColorType)
                {
                    Choices = [SettingsStrings.FrameCacheColorType_Quality, SettingsStrings.FrameCacheColorType_Size],
                }),
            .. Section(SettingsStrings.NodeCache,
                new SettingsSearchRow(SettingsStrings.EnableNodeCache)),
            .. Section(SettingsStrings.ProxyMedia,
                new(SettingsStrings.ProxyStoreRootPath, SettingsStrings.ProxyStoreRootPath_Description) { ThisEnvironmentOnly = true },
                new(SettingsStrings.ProxyStoreMaxTotalGiB, SettingsStrings.ProxyStoreMaxTotalGiB_Description),
                new(SettingsStrings.ProxyDefaultPreset, SettingsStrings.ProxyDefaultPreset_Description)
                {
                    Choices = [Strings.ProxyPresetHalf, Strings.ProxyPresetQuarter, Strings.ProxyPresetEighth],
                }),
        ]),
        new(typeof(VersionControlSettingsPageViewModel),
        [
            new(SettingsStrings.VersionControl_EnableForNewProjects, SettingsStrings.VersionControl_EnableForNewProjects_Description),
            new(SettingsStrings.VersionControl_AutoCommitOnSave, SettingsStrings.VersionControl_AutoCommitOnSave_Description),
            new(SettingsStrings.VersionControl_AutoCommitOnClose, SettingsStrings.VersionControl_AutoCommitOnClose_Description),
            new(SettingsStrings.VersionControl_GitExecutablePath, SettingsStrings.VersionControl_GitExecutablePath_Description)
            {
                ThisEnvironmentOnly = true,
            },
            new(SettingsStrings.VersionControl_UseLfsWhenAvailable, SettingsStrings.VersionControl_UseLfsWhenAvailable_Description),
            new(SettingsStrings.VersionControl_LargeMediaWarningThresholdMb,
                SettingsStrings.VersionControl_LargeMediaWarningThresholdMb_Description),
        ]),
        new(typeof(FontSettingsPageViewModel), [], SettingsStrings.FontDirectories_Description),
        new(typeof(ExtensionsSettingsPageViewModel),
        [
            new(SettingsStrings.ExtensionUpdates, SettingsStrings.ExtensionUpdates_Description)
            {
                Choices =
                [
                    SettingsStrings.ExtensionUpdates_NotifyOnly,
                    SettingsStrings.ExtensionUpdates_WithAppUpdate,
                    SettingsStrings.ExtensionUpdates_Always,
                ],
            },
            new(SettingsStrings.Editor_Extension_Priority)
            {
                ThisEnvironmentOnly = true,
                Opens = settings => settings.ExtensionsPage.EditorPriority,
            },
            new(SettingsStrings.ExtensionsSettings)
            {
                ThisEnvironmentOnly = true,
                IsShown = settings => settings.ExtensionsPage.Extensions.Count > 0,
            },
        ]),
        new(typeof(AiAgentSettingsPageViewModel),
        [
            .. Section(SettingsStrings.AiAgents_RuntimeProviders,
                new SettingsSearchRow(SettingsStrings.AiAgents_RuntimeAddProvider, SettingsStrings.AiAgents_RuntimeAddProvider_Description)
                {
                    Choices = [SettingsStrings.AiAgents_RuntimeProviders_Description, SettingsStrings.AiAgents_RuntimeAddByCommand],
                    ThisEnvironmentOnly = true,
                }),
            .. Section(SettingsStrings.AiAgents_NewThreads,
                new(AgentStrings.Model),
                new(AgentStrings.PermissionMode) { Choices = [.. AgentPermissionChoiceItem.CreateAll().Select(choice => choice.Label)] }),
            .. Section(SettingsStrings.AiAgents_Messages,
                new(SettingsStrings.AiAgents_RuntimeComposerSendKey)
                {
                    Choices =
                    [
                        SettingsStrings.AiAgents_RuntimeComposerSendKeyEnter,
                        OperatingSystem.IsMacOS()
                            ? SettingsStrings.AiAgents_RuntimeComposerSendKeyCommandEnter
                            : SettingsStrings.AiAgents_RuntimeComposerSendKeyCtrlEnter,
                    ],
                },
                new(AgentStrings.ActiveRunSendAction) { Choices = [AgentStrings.QueueMessage, AgentStrings.SteerNow] },
                new(SettingsStrings.AiAgents_SuggestNextMessage, SettingsStrings.AiAgents_SuggestNextMessage_Description),
                new(SettingsStrings.AiAgents_EnableNotifications, SettingsStrings.AiAgents_EnableNotifications_Description),
                new(SettingsStrings.AiAgents_EnableNotificationSound, SettingsStrings.AiAgents_EnableNotificationSound_Description)),
            .. Section(SettingsStrings.AiAgents_Editing,
                new(SettingsStrings.AiAgents_FollowLiveMcpEdits, SettingsStrings.AiAgents_FollowLiveMcpEdits_Description),
                new(SettingsStrings.AiAgents_FilmCraftSkill, SettingsStrings.AiAgents_FilmCraftSkill_Description) { ThisEnvironmentOnly = true },
                new(SettingsStrings.AiAgents_FootageEditingSkill, SettingsStrings.AiAgents_FootageEditingSkill_Description) { ThisEnvironmentOnly = true }),
            .. Section(SettingsStrings.AiAgents_ExternalAgents,
                new SettingsSearchRow(SettingsStrings.AiAgents_InstallTo, SettingsStrings.AiAgents_InstallTo_Description)
                {
                    Choices = [SettingsStrings.AiAgents_ExternalAgents_Description],
                    ThisEnvironmentOnly = true,
                }),
        ]),
        new(typeof(BrowserSettingsPageViewModel),
        [
            .. Section(Strings.BrowserSearchSection,
                new(Strings.BrowserSearchEngine, Strings.BrowserSearchEngineDescription) { Choices = BrowserSettingsPageViewModel.AllEngines },
                new(Strings.BrowserSuggestionsTitle, Strings.BrowserRemoteSuggestions)),
            .. Section(Strings.BrowserPrivacySection,
                new(Strings.BrowserBlockAds, Strings.BrowserBlockAdsDescription),
                new(Strings.BrowserRecordDownloads, Strings.BrowserRecordDownloadsDescription),
                new(Strings.BrowserClearHistory, Strings.BrowserHistoryDescription),
                new(Strings.BrowserAgentsAllowed, Strings.BrowserAgentsAllowedDescription),
                new(Strings.BrowserClearCookies, Strings.BrowserCookiesDescription)),
        ]),
        new(typeof(TerminalSettingsPageViewModel),
        [
            .. Section(Strings.View,
                new(SettingsStrings.Theme)
                {
                    Choices = [SettingsStrings.TerminalFollowApplication, SettingsStrings.Dark, SettingsStrings.Light],
                },
                new(SettingsStrings.Font),
                new(SettingsStrings.TerminalFontSize),
                new(SettingsStrings.TerminalScrollback)),
            .. Section(SettingsStrings.TerminalShell,
                new(SettingsStrings.TerminalShellPath, SettingsStrings.TerminalShellDescription) { ThisEnvironmentOnly = true },
                new(SettingsStrings.TerminalShellArguments, SettingsStrings.TerminalShellArgumentsDescription) { ThisEnvironmentOnly = true }),
        ]),
        new(typeof(PrivacySettingsPageViewModel),
        [
            .. Section(SettingsStrings.Telemetry,
                new SettingsSearchRow(SettingsStrings.Telemetry_Level, SettingsStrings.Telemetry_Level_UsageAndLogs_Description)
                {
                    Choices =
                    [
                        SettingsStrings.Telemetry_Level_None,
                        SettingsStrings.Telemetry_Level_Usage,
                        SettingsStrings.Telemetry_Level_UsageAndLogs,
                    ],
                }),
        ]),
        new(typeof(InformationPageViewModel),
        [
            new(SettingsStrings.AutoDownloadUpdates, SettingsStrings.AutoDownloadUpdates_Description)
            {
                IsShown = settings => settings.Information.CanDownloadUpdatesAutomatically,
            },
            new(SettingsStrings.Links)
            {
                Choices = [SettingsStrings.SourceCode, SettingsStrings.License, SettingsStrings.ThirdPartyLicenses],
                ThisEnvironmentOnly = true,
            },
            new(SettingsStrings.DeviceInformation)
            {
                Choices =
                [
                    SettingsStrings.VulkanVersion,
                    SettingsStrings.SelectedGpu,
                    SettingsStrings.AvailableMemory,
                    SettingsStrings.AvailableGPUs,
                    SettingsStrings.EnabledExtensions,
                ],
                ThisEnvironmentOnly = true,
            },
        ]),
    ];

    private static IEnumerable<SettingsSearchRow> Section(string title, params SettingsSearchRow[] rows)
        => rows.Select(row => row with { Section = title });
}
