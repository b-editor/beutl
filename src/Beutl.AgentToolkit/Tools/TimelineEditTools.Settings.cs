using System.ComponentModel;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Language;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record CopyElementSettingsResponse(
    IReadOnlyList<string> Kinds,
    IReadOnlyList<string> ChangedElementIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? SkippedLockedElementIds = null);

public sealed partial class TimelineEditTools
{
    // What a file, a text or another object is stays with each element, so SettingKind.Content is none of them.
    private static readonly Dictionary<string, SettingKind> s_settingKinds = new()
    {
        ["own"] = SettingKind.Own,
        ["text"] = SettingKind.Text,
        ["volume"] = SettingKind.Volume,
        ["placement"] = SettingKind.Placement,
        ["appearance"] = SettingKind.Appearance,
        ["effects"] = SettingKind.Effects,
        ["speed"] = SettingKind.Speed,
    };

    private static readonly string s_settingKindNames = string.Join(", ", s_settingKinds.Keys);

    [McpServerTool(Name = "copy_element_settings")]
    [Description("Gives elements the settings of another one, as Paste Settings on the timeline does: values, keyframes and expressions go along, while what each element shows, says or plays, its timing and its layer stay. An effect replaces the one of its kind on the target, and the target's other effects stay, so copying again after a change does not pile them up. Objects are matched by type, so a text gives a text its look and a video gives a picture its placement. Returns the kinds that were copied and the elements that took some of them. One undo step.")]
    public ValueTask<ToolResult<CopyElementSettingsResponse>> CopyElementSettings(
        [Description("ID of the element to take the settings from.")]
        string sourceElementId,
        [Description("IDs of the elements to give them to. Locked ones are skipped and reported.")]
        string[] targetElementIds,
        [Description("What to copy, one or more of own (settings that only this type of object has), text (the look of a text), volume, placement (position, size, rotation), appearance (opacity, blend mode, fill, stroke), effects, speed. Omit to copy everything that the targets can take.")]
        string[]? kinds = null,
        [Description("ID of the project's scene that holds the source element, when it is another one than the edited scene.")]
        string? sourceSceneId = null,
        CancellationToken cancellationToken = default)
        => EditScene(CommandNames.PasteSettings, (scene, _) =>
        {
            HashSet<SettingKind>? wanted = kinds is null ? null : [.. kinds.Select(ReadSettingKind)];
            if (wanted is { Count: 0 })
                throw ReconcileException.Rejected($"Name at least one of {s_settingKindNames}, or omit kinds for all.", nameof(kinds));

            Element source = ReadElement(FindSourceScene(scene, sourceSceneId), sourceElementId);
            Element[] selected = ReadElements(scene, targetElementIds);
            if (selected.Contains(source))
                throw ReconcileException.Rejected("The source element cannot be one of the targets.", nameof(targetElementIds));

            Element[] targets = [.. selected.Where(element => !scene.IsElementLocked(element))];
            if (targets.Length == 0) throw LockedEdit(scene, selected[0]);

            SettingKind[] found = [.. ElementSettings.GetParts(source, targets).Select(part => part.Kind)];
            SettingKind[] copied = [.. found.Where(kind => wanted?.Contains(kind) != false)];
            if (copied.Length == 0)
            {
                throw ReconcileException.Rejected(
                    found.Length == 0
                        ? "The source element has no settings that these elements can take."
                        : $"The source element has none of these kinds that the targets can take. It has {string.Join(", ", found.Select(NameOf))}.",
                    found.Length == 0 ? nameof(sourceElementId) : nameof(kinds));
            }

            Element[] changed =
            [
                .. targets.Where(target => ElementSettings.GetParts(source, [target]).Any(part => copied.Contains(part.Kind))),
            ];
            ElementSettings.Paste(source, changed, copied);
            return new CopyElementSettingsResponse(
                [.. copied.Select(NameOf)],
                ElementIds(changed),
                targets.Length < selected.Length ? ElementIds(selected.Except(targets)) : null);
        }, cancellationToken);

    private static SettingKind ReadSettingKind(string name)
        => s_settingKinds.TryGetValue(name, out SettingKind kind)
            ? kind
            : throw ReconcileException.Rejected($"'{name}' is no kind of settings. Choose from {s_settingKindNames}.", "kinds");

    private static string NameOf(SettingKind kind) => s_settingKinds.First(entry => entry.Value == kind).Key;

    private static Scene FindSourceScene(Scene scene, string? sceneId)
    {
        if (ParseOptionalGuid(sceneId, "sourceSceneId") is not { } id || id == scene.Id.Value) return scene;

        Scene[] matches = scene.FindHierarchicalParent<Project>() is { } project
            ? [.. project.Items.OfType<Scene>().Where(other => other.Id.Value == id).Take(2)]
            : [];
        return matches is [var found]
            ? found
            : throw new ReconcileException(new ToolError(ErrorCode.StaleHandle, $"The project has no single scene with the ID '{id}'.", "sourceSceneId"));
    }
}
