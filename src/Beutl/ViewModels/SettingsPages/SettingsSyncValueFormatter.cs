using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Converters;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.Models;
using Beutl.Media.Proxy;
using Beutl.Pages.SettingsPages;

namespace Beutl.ViewModels.SettingsPages;

// Writes a synced setting's value as its row in the Settings dialog shows it (#5089): On and Off, the names of the row's
// own choices and its unit. A value without an entry here is written as it is.
internal static class SettingsSyncValueFormatter
{
    private const double BytesPerGiB = 1024d * 1024d * 1024d;

    // Each key whose row shows something other than the stored value. A formatter returns null for a value it cannot
    // read, such as one a newer build wrote, which is then written as it is.
    private static readonly Dictionary<string, Func<JsonNode?, string?>> s_formatters = new(StringComparer.Ordinal)
    {
        ["View.Theme"] = value => ReadString(value) is { } id ? ThemeRegistry.Resolve(id)?.DisplayName : null,
        ["View.AppIcon"] = EnumName<AppIconMode>(mode => mode switch
        {
            AppIconMode.Dark => SettingsStrings.Dark,
            AppIconMode.Light => SettingsStrings.Light,
            AppIconMode.FollowTheme => SettingsStrings.AppIcon_FollowTheme,
            _ => null,
        }),
        ["View.UICulture"] = FormatCulture,
        ["Editor.TimelineLayerSize"] = EnumName<TimelineLayerSize>(size => size switch
        {
            TimelineLayerSize.Small => SettingsStrings.TimelineLayerSize_Small,
            TimelineLayerSize.Medium => SettingsStrings.TimelineLayerSize_Medium,
            TimelineLayerSize.Large => SettingsStrings.TimelineLayerSize_Large,
            _ => null,
        }),
        ["Editor.ClippingMarkThreshold"] = NumberText(decibels => $"{decibels.ToString("F1", CultureInfo.CurrentCulture)} dB"),
        ["Editor.TimelineAutoScrollMode"] = EnumName<TimelineAutoScrollMode>(mode => mode switch
        {
            TimelineAutoScrollMode.None => SettingsStrings.TimelineAutoScrollMode_None,
            TimelineAutoScrollMode.AlwaysFollow => SettingsStrings.TimelineAutoScrollMode_AlwaysFollow,
            TimelineAutoScrollMode.PageScroll => SettingsStrings.TimelineAutoScrollMode_PageScroll,
            _ => null,
        }),
        ["Editor.TimeDisplayFormat"] = EnumName<TimeDisplayFormat>(format => format switch
        {
            TimeDisplayFormat.Time => SettingsStrings.TimeDisplayFormat_Time,
            TimeDisplayFormat.Timecode => SettingsStrings.TimeDisplayFormat_Timecode,
            TimeDisplayFormat.Frames => SettingsStrings.TimeDisplayFormat_Frames,
            _ => null,
        }),
        ["Editor.FileDoubleClickAction"] = EnumName<FileDoubleClickAction>(action => action switch
        {
            FileDoubleClickAction.AddAtPlayhead => Strings.Library_AddAtPlayhead,
            FileDoubleClickAction.OpenWithDefaultApp => Strings.FileBrowser_OpenWithDefaultApp,
            FileDoubleClickAction.Preview => Strings.Preview,
            _ => null,
        }),
        ["Editor.ToneMappingMode"] = EnumName<UIToneMappingOperator>(mode => mode switch
        {
            UIToneMappingOperator.Auto => SettingsStrings.ToneMappingMode_Auto,
            UIToneMappingOperator.None => SettingsStrings.ToneMappingMode_None,
            UIToneMappingOperator.Reinhard => SettingsStrings.ToneMappingMode_Reinhard,
            UIToneMappingOperator.ACES => SettingsStrings.ToneMappingMode_ACES,
            UIToneMappingOperator.Hable => SettingsStrings.ToneMappingMode_Hable,
            UIToneMappingOperator.FitToDisplay => SettingsStrings.ToneMappingMode_FitToDisplay,
            _ => null,
        }),
        ["Editor.ToneMappingExposure"] = NumberText(exposure => exposure.ToString("F1", CultureInfo.CurrentCulture)),
        ["Editor.PreviewSourceMode"] = EnumName<PreviewSourceMode>(mode => mode switch
        {
            PreviewSourceMode.PreferProxy => Strings.PreviewSourcePreferProxy,
            PreviewSourceMode.ForceOriginal => Strings.PreviewSourceForceOriginal,
            _ => null,
        }),
        ["Editor.PreviewGuideKinds"] = EnumName<PreviewGuideKinds>(FormatGuideKinds),
        ["Editor.PreviewGuideOpacity"] = NumberText(opacity => opacity.ToString("P0", CultureInfo.CurrentCulture)),
        ["Editor.FrameCacheMaxSize"] = NumberText(megabytes => $"{megabytes.ToString("0.##", CultureInfo.CurrentCulture)} MB"),
        ["Editor.FrameStorageMaxSize"] = NumberText(gibibytes => $"{gibibytes.ToString("0.##", CultureInfo.CurrentCulture)} GiB"),
        ["Editor.FrameCacheScale"] = EnumName<FrameCacheConfigScale>(scale => scale switch
        {
            FrameCacheConfigScale.Original => SettingsStrings.FrameCacheScale_Original,
            FrameCacheConfigScale.FitToPreviewer => SettingsStrings.FrameCacheScale_FitToPreviewer,
            FrameCacheConfigScale.Half => SettingsStrings.FrameCacheScale_Half,
            FrameCacheConfigScale.Quarter => SettingsStrings.FrameCacheScale_Quarter,
            _ => null,
        }),
        ["Editor.FrameCacheColorType"] = EnumName<FrameCacheConfigColorType>(type => type switch
        {
            FrameCacheConfigColorType.RGBA => SettingsStrings.FrameCacheColorType_Quality,
            FrameCacheConfigColorType.YUV => SettingsStrings.FrameCacheColorType_Size,
            _ => null,
        }),
        ["Terminal.ColorScheme"] = EnumName<TerminalColorScheme>(scheme => scheme switch
        {
            TerminalColorScheme.FollowApplication => SettingsStrings.TerminalFollowApplication,
            TerminalColorScheme.Dark => SettingsStrings.Dark,
            TerminalColorScheme.Light => SettingsStrings.Light,
            _ => null,
        }),
        ["Terminal.FontFamily"] = value => ReadString(value) is { } name
            ? TerminalSettingsPage.FontLabel.Convert(name, typeof(string), null, CultureInfo.CurrentCulture) as string
            : null,
        ["Graphics.SelectedGpuName"] = value => value is null ? SettingsStrings.SelectedGpu_Auto : null,
        ["ProxyStore.MaxTotalBytes"] = NumberText(
            bytes => $"{(bytes / BytesPerGiB).ToString("0.##", CultureInfo.CurrentCulture)} GiB"),
        ["ProxyStore.DefaultPreset"] = EnumName<ProxyPreset>(preset => Enum.IsDefined(preset)
            ? ProxyPresetNameConverter.Instance.Convert(preset, typeof(string), null, CultureInfo.CurrentCulture) as string
            : null),
        ["Update.ExtensionUpdates"] = EnumName<ExtensionUpdateMode>(mode => mode switch
        {
            ExtensionUpdateMode.NotifyOnly => SettingsStrings.ExtensionUpdates_NotifyOnly,
            ExtensionUpdateMode.WithAppUpdate => SettingsStrings.ExtensionUpdates_WithAppUpdate,
            ExtensionUpdateMode.Always => SettingsStrings.ExtensionUpdates_Always,
            _ => null,
        }),
        // A provider the user added has a name only on its own PC.
        ["AiAgent.DefaultRuntimeProviderId"] = value => ReadString(value) switch
        {
            null => null,
            "" => SettingsStrings.AiAgents_RuntimeAuto,
            "claude" => AgentProviderDescriptor.ClaudeCode.DisplayName,
            "codex" => AgentProviderDescriptor.Codex.DisplayName,
            var id => AgentProviderPresets.Find(id)?.DisplayName,
        },
        ["AiAgent.DefaultPermissionMode"] = value => ReadString(value) is { } mode
            ? AgentRuntimeConfiguration.ParsePermissionMode(mode) switch
            {
                AgentPermissionMode.Supervised => AgentStrings.Supervised,
                AgentPermissionMode.AutoAcceptEdits => AgentStrings.AutoAcceptEdits,
                AgentPermissionMode.Auto => AgentStrings.Auto,
                AgentPermissionMode.FullAccess => AgentStrings.FullAccess,
                _ => null,
            }
            : null,
        ["AiAgent.DefaultModel"] = value => ReadString(value) is { Length: 0 }
            ? AgentStrings.ModelProviderDefault
            : null,
        ["AiAgent.DefaultReasoningEffort"] = value => ReadString(value) is { } effort
            ? effort.Length == 0 ? AgentStrings.EffortDefault : AgentModelPickerRows.EffortLabel(effort)
            : null,
        ["AiAgent.SteerOnSend"] = value => value?.GetValueKind() switch
        {
            JsonValueKind.True => AgentStrings.SteerNow,
            JsonValueKind.False => AgentStrings.QueueMessage,
            _ => null,
        },
        ["AiAgent.ComposerSendKey"] = EnumName<AgentComposerSendKey>(key => key switch
        {
            AgentComposerSendKey.Enter => SettingsStrings.AiAgents_RuntimeComposerSendKeyEnter,
            AgentComposerSendKey.CtrlEnter => OperatingSystem.IsMacOS()
                ? SettingsStrings.AiAgents_RuntimeComposerSendKeyCommandEnter
                : SettingsStrings.AiAgents_RuntimeComposerSendKeyCtrlEnter,
            _ => null,
        }),
    };

    // What a row that edits several settings calls each of them.
    private static readonly Dictionary<string, Func<string>> s_labels = new(StringComparer.Ordinal)
    {
        ["View.UseCustomAccentColor"] = () => SettingsStrings.UseCustomAccentColor,
        ["View.CustomAccentColor"] = () => SettingsStrings.CustomColor,
        ["AiAgent.DefaultRuntimeProviderId"] = () => AgentStrings.Provider,
        ["AiAgent.DefaultModel"] = () => AgentStrings.Model,
        ["AiAgent.DefaultReasoningEffort"] = () => AgentStrings.ReasoningEffort,
    };

    // Settings that narrow the one before them in their row, and say nothing more while they are left open.
    private static readonly HashSet<string> s_details = ["AiAgent.DefaultModel", "AiAgent.DefaultReasoningEffort"];

    // The values of all the settings a row edits, as one text.
    public static string Format(IReadOnlyList<string> keys, Func<string, JsonNode?> read)
        => string.Join(
            CultureInfo.CurrentCulture.TextInfo.ListSeparator + " ",
            keys.Where(key => !s_details.Contains(key) || ReadString(read(key)) is not { Length: 0 })
                .Select(key => Format(key, read(key))));

    public static string Format(string key, JsonNode? value)
    {
        if (s_formatters.TryGetValue(key, out Func<JsonNode?, string?>? format) && format(value) is { Length: > 0 } text)
            return text;

        switch (value?.GetValueKind())
        {
            case JsonValueKind.True:
                return Strings.On;
            case JsonValueKind.False:
                return Strings.Off;
            case JsonValueKind.Number when TryReadNumber(value, out double number):
                return number.ToString("0.###", CultureInfo.CurrentCulture);
            case JsonValueKind.String when ReadString(value) is { Length: > 0 } plain:
                return plain;
            case null or JsonValueKind.Null or JsonValueKind.String:
                return SettingsStrings.SettingsScope_NotSet;
            default:
                return value!.ToJsonString();
        }
    }

    // The name of one setting of a row that edits several.
    public static string GetLabel(string key)
        => s_labels.TryGetValue(key, out Func<string>? label) ? label() : key[(key.IndexOf('.') + 1)..];

    private static string? ReadString(JsonNode? value)
        => value is JsonValue json && json.TryGetValue(out string? text) ? text : null;

    // The server writes numbers its own way, so a whole number can come back with or without a fraction.
    private static bool TryReadNumber(JsonNode? value, out double number)
    {
        number = 0;
        return value is JsonValue json && json.GetValueKind() == JsonValueKind.Number
               && double.TryParse(json.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static Func<JsonNode?, string?> NumberText(Func<double, string?> format)
        => value => TryReadNumber(value, out double number) ? format(number) : null;

    // settings.json holds an enum as its number, or as its name when the type asks for that.
    private static Func<JsonNode?, string?> EnumName<T>(Func<T, string?> name)
        where T : struct, Enum
        => value =>
        {
            if (TryReadNumber(value, out double number) && number == Math.Floor(number))
                return name((T)Enum.ToObject(typeof(T), (long)number));

            return ReadString(value) is { } text && Enum.TryParse(text, out T parsed) ? name(parsed) : null;
        };

    private static string? FormatCulture(JsonNode? value)
    {
        if (ReadString(value) is not { Length: > 0 } name)
            return null;

        try
        {
            return CultureInfo.GetCultureInfo(name).NativeName;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static string? FormatGuideKinds(PreviewGuideKinds kinds)
    {
        (PreviewGuideKinds Kind, string Name)[] names =
        [
            (PreviewGuideKinds.TitleSafe, Strings.PreviewGuide_TitleSafe),
            (PreviewGuideKinds.ActionSafe, Strings.PreviewGuide_ActionSafe),
            (PreviewGuideKinds.RuleOfThirds, Strings.PreviewGuide_RuleOfThirds),
            (PreviewGuideKinds.CenterCross, Strings.PreviewGuide_CenterCross),
            (PreviewGuideKinds.Diagonals, Strings.PreviewGuide_Diagonals),
            (PreviewGuideKinds.CustomGrid, Strings.PreviewGuide_CustomGrid),
            (PreviewGuideKinds.AspectRatio, Strings.PreviewGuide_AspectRatio),
            .. AppSafeArea.All.Select(area => (area.Kind, area.DisplayName)),
        ];
        string joined = string.Join(
            CultureInfo.CurrentCulture.TextInfo.ListSeparator + " ",
            names.Where(pair => kinds.HasFlag(pair.Kind)).Select(pair => pair.Name));
        return joined.Length > 0 ? joined : SettingsStrings.SettingsScope_NotSet;
    }
}
