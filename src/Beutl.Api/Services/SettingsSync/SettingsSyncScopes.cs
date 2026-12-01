using System.Collections.Frozen;

namespace Beutl.Api.Services.SettingsSync;

// The scope of every key settings.json writes (#5085). A setting added without a scope fails SettingsSyncScopesTests,
// so each new setting gets a decision in its own PR.
internal static class SettingsSyncScopes
{
    // Keyed by "Section.Key": the top-level key of settings.json, then a member of it.
    public static readonly FrozenDictionary<string, SettingSyncScope> All =
        new (SettingSyncScope Scope, string Section, string[] Keys)[]
        {
            // Shared: how the user likes to work, which means the same on every machine.
            (SettingSyncScope.Shared, "View",
            [
                "Theme", "UICulture", "UseCustomAccentColor", "CustomAccentColor", "RecentProjectsLayout",
                "IsProjectListExpanded", "UseNativeContextMenus", "PinnedToolTabs", "LastProjectTemplate",
            ]),
            (SettingSyncScope.Shared, "Editor",
            [
                "AutoAdjustSceneDuration", "EnablePointerLockInProperty", "SeekOnTimelineClick",
                "ClampResizeToOriginalLength", "ShowTimelineThumbnailsByDefault", "TimelineLayerSize",
                "TimelineAutoScrollMode", "TimeDisplayFormat", "SwapTimelineScrollDirection", "OnionSkinPrevCount",
                "OnionSkinNextCount", "OnionSkinPrevOpacity", "OnionSkinNextOpacity", "PreviewGuideKinds",
                "PreviewGuideColor", "PreviewGuideOpacity", "PreviewGuideGridColumns", "PreviewGuideGridRows",
                "PreviewGuideAspectRatios", "LibraryTabDisplayModes",
            ]),
            (SettingSyncScope.Shared, "Terminal", ["ColorScheme", "FontFamily", "FontSize", "ScrollbackLines"]),
            (SettingSyncScope.Shared, "VersionControl",
            [
                "EnableForNewProjects", "AutoCommitOnSave", "AutoCommitOnClose", "UseLfsWhenAvailable",
                "LargeMediaWarningThresholdMb",
            ]),
            (SettingSyncScope.Shared, "AiAgent",
                ["SteerOnSend", "ComposerSendKey", "EnableNotifications", "EnableNotificationSound"]),
            (SettingSyncScope.Shared, "Tutorial", ["CompletedTutorialIds"]),
            (SettingSyncScope.Shared, "Update", ["AutoDownload", "ExtensionUpdates"]),

            // PerEnvironment: values that suit one machine.
            // The editor's tools, which are turned on and off mid-edit.
            (SettingSyncScope.PerEnvironment, "Editor",
            [
                "IsTimelineSnapEnabled", "IsRippleEnabled", "IsOnionSkinEnabled", "IsPreviewGuideEnabled",
                "IsPreviewCheckerboardEnabled",
            ]),
            // The caches, which depend on the memory: FrameCacheMaxSize defaults to half of it.
            (SettingSyncScope.PerEnvironment, "Editor",
            [
                "IsFrameCacheEnabled", "FrameCacheMaxSize", "FrameCacheScale", "FrameCacheColorType",
                "IsNodeCacheEnabled", "NodeCacheMaxPixels", "NodeCacheMinPixels", "AutoUnloadIdleProject",
                "IdleUnloadTimeoutMinutes",
            ]),
            // The preview, which depends on the display and on the proxies.
            (SettingSyncScope.PerEnvironment, "Editor",
            [
                "ToneMappingMode", "ToneMappingExposure", "UseHdrPreview", "DisplayPeakLuminance",
                "PreviewSourceMode",
            ]),
            (SettingSyncScope.PerEnvironment, "Graphics", ["SelectedGpuName"]),
            // A permission mode loosened on one machine must not loosen another, and the runtimes depend on the CLIs
            // installed.
            (SettingSyncScope.PerEnvironment, "AiAgent",
            [
                "DefaultPermissionMode", "DefaultRuntimeProviderId", "DefaultModel", "DefaultReasoningEffort",
                "FollowLiveMcpEdits",
            ]),
            (SettingSyncScope.PerEnvironment, "ProxyStore", ["MaxTotalBytes", "DefaultPreset"]),

            // NotSynced: what has no meaning elsewhere or must stay here: paths, window geometry, recent files, the
            // agent setup installed here, a secret, telemetry consent and the priorities of the extensions installed.
            (SettingSyncScope.NotSynced, "View",
            [
                "WindowPosition", "WindowSize", "IsWindowMaximized", "RecentFiles", "RecentProjects",
                "LastOpenedProjectFile",
            ]),
            (SettingSyncScope.NotSynced, "Editor", ["LastMediaDirectory"]),
            (SettingSyncScope.NotSynced, "Terminal", ["ShellPath", "ShellArguments"]),
            (SettingSyncScope.NotSynced, "VersionControl", ["GitExecutablePath"]),
            (SettingSyncScope.NotSynced, "AiAgent",
            [
                "AgentId", "InstallScope", "ProjectRoot", "SkillsDirectory", "SubagentsDirectory", "InstallSkills",
                "InstallSubagents", "InstallMcp", "McpConfigFileName", "McpServersPropertyName", "StdioCommand",
                "StdioArguments", "ClaudeCodeExecutablePath", "CodexExecutablePath", "CustomRuntimeProvidersJson",
                "LiveMcpToken",
            ]),
            (SettingSyncScope.NotSynced, "ProxyStore", ["StoreRootPath"]),
            (SettingSyncScope.NotSynced, "Font", ["FontDirectories"]),
            (SettingSyncScope.NotSynced, "Extension", ["EditorExtensions", "DecoderPriority"]),
            (SettingSyncScope.NotSynced, "Telemetry",
                ["Beutl_Logging", "Beutl_Application", "Beutl_PackageManagement", "Beutl_Api_Client"]),
        }
        .SelectMany(group => group.Keys, (group, key) => (Key: $"{group.Section}.{key}", group.Scope))
        // Throws on a key listed twice, so no key holds two scopes.
        .ToDictionary(entry => entry.Key, entry => entry.Scope, StringComparer.Ordinal)
        .ToFrozenDictionary(StringComparer.Ordinal);

    // False for a key this build does not know, such as one a newer build wrote.
    public static bool TryGetScope(string section, string key, out SettingSyncScope scope)
        => All.TryGetValue($"{section}.{key}", out scope);
}
