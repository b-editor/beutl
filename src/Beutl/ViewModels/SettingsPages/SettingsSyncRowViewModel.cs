using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using FluentIcons.Common;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

// One row of a settings page for settings sync (#5089): whether its settings are per environment and, while the
// environments' values differ, which environments use which value.
internal sealed class SettingsSyncRowViewModel
{
    private readonly SettingsSyncScopeViewModel _owner;
    private readonly bool _isPerEnvironment;

    internal SettingsSyncRowViewModel(SettingsSyncScopeViewModel owner, IEnumerable<string> keys)
    {
        _owner = owner;
        // A setting that is not synced, or that this build does not know, shows nothing.
        Keys = [.. keys.Where(SettingsSyncScopes.IsSynced)];
        _isPerEnvironment = Keys.Any(key => SettingsSyncScopes.All[key] == SettingSyncScope.PerEnvironment);
    }

    // The row's synced settings, as "Section.Key".
    public IReadOnlyList<string> Keys { get; }

    public ReactivePropertySlim<bool> IsBadgeVisible { get; } = new();

    public ReactivePropertySlim<bool> IsMarkVisible { get; } = new();

    // Whether the row takes part, which it does while sync is on. The mark keeps its place then even while there is none,
    // so that a mark that appears does not move the row.
    public ReactivePropertySlim<bool> IsVisible { get; } = new();

    // The settings whose values differ between the environments, which the mark's flyout lists.
    public ReactivePropertySlim<IReadOnlyList<SettingsSyncValueSection>> Sections { get; } = new([]);

    // What the badge's tooltip says: whose value a change of a per-environment setting made here is.
    public ReactivePropertySlim<string> BadgeTip { get; } = new(SettingsStrings.SettingsScope_PerEnvironment_Tip);

    // How the row shows while another environment is chosen (#5192): as it is, with its value as text in place of its
    // editor, or not at all. A row without a synced setting has this too.
    public ReactivePropertySlim<SettingsSyncRowPresentation> Presentation { get; } =
        new(SettingsSyncRowPresentation.Editable);

    // A row follows the syncs only while it is attached, so that the pages not shown cost nothing.
    public void Attach() => _owner.Attach(this);

    public void Detach()
    {
        _owner.Detach(this);
        Presentation.Value = SettingsSyncRowPresentation.Editable;
    }

    public Task UseDefaultAsync(SettingsSyncValueSection section) => _owner.UseDefaultAsync(section.Key);

    public Task SetEveryEnvironmentAsync(SettingsSyncValueGroup group) =>
        _owner.SetEveryEnvironmentAsync(group.Key, group.Value);

    internal void Clear() => Show(false, false, []);

    // The values hold the row's settings among those its owner read together. edited is the other environment the
    // dialog shows, when one is chosen in its selector.
    internal void Update(
        IReadOnlyList<SettingsSyncEnvironmentInfo> environments,
        IReadOnlyDictionary<string, SettingsSyncKeyValues> values,
        SettingsSyncEnvironmentInfo? edited = null
    )
    {
        var sections = new List<SettingsSyncValueSection>();
        foreach (string key in Keys)
        {
            if (
                values.TryGetValue(key, out SettingsSyncKeyValues? keyValues)
                && BuildSection(keyValues, environments, Keys.Count > 1, edited) is { } section
            )
            {
                sections.Add(section);
            }
        }

        BadgeTip.Value = edited is null
            ? SettingsStrings.SettingsScope_PerEnvironment_Tip
            : string.Format(SettingsStrings.SettingsScope_PerEnvironment_TipFor, edited.Name);
        Show(Keys.Count > 0, _isPerEnvironment, sections);
    }

    private void Show(bool visible, bool badge, IReadOnlyList<SettingsSyncValueSection> sections)
    {
        Sections.Value = sections;
        IsBadgeVisible.Value = badge;
        IsMarkVisible.Value = sections.Count > 0;
        IsVisible.Value = visible;
    }

    // The groups of a setting, or null while fewer than two environments have a value or all of them use the same one.
    // "Use the default" is offered for the environment the dialog shows: edited, or else this one.
    internal static SettingsSyncValueSection? BuildSection(
        SettingsSyncKeyValues values,
        IReadOnlyList<SettingsSyncEnvironmentInfo> environments,
        bool withTitle,
        SettingsSyncEnvironmentInfo? edited = null
    )
    {
        // An environment without a value, such as one that has not uploaded a per-environment setting yet, is left out.
        var users = new List<(SettingsSyncEnvironmentInfo Environment, JsonNode? Value, bool IsOwn)>();
        foreach (SettingsSyncEnvironmentInfo environment in environments)
        {
            if (values.TryGetEffectiveValue(environment.Id, out JsonNode? value))
                users.Add((environment, value, values.EnvironmentValues.ContainsKey(environment.Id)));
        }

        // The server writes numbers its own way, so the values are compared as JSON values, not as text.
        if (users.Count < 2 || users.TrueForAll(user => SettingsSyncJson.DeepEquals(user.Value, users[0].Value)))
            return null;

        // One group for the environments on the default, and one per value that environments have as their own. An own
        // value equal to the default stays apart from it: that environment does not follow the default.
        var groups = new List<(JsonNode? Value, bool IsDefault, List<SettingsSyncEnvironmentInfo> Environments)>();
        foreach ((SettingsSyncEnvironmentInfo environment, JsonNode? value, bool isOwn) in users)
        {
            int index = groups.FindIndex(group =>
                group.IsDefault == !isOwn && SettingsSyncJson.DeepEquals(group.Value, value)
            );
            if (index < 0)
            {
                groups.Add((value, !isOwn, []));
                index = groups.Count - 1;
            }

            groups[index].Environments.Add(environment);
        }

        bool isShared = values.Scope == SettingSyncScope.Shared;
        // This environment's group first, then the default, then the rest as the environments are listed.
        SettingsSyncValueGroup[] ordered =
        [
            .. groups
                .Select((group, index) => (Group: group, Index: index))
                .OrderBy(item => item.Group.Environments.Exists(environment => environment.IsThisEnvironment) ? 0 : 1)
                .ThenBy(item => item.Group.IsDefault ? 0 : 1)
                .ThenBy(item => item.Index)
                .Select(item => new SettingsSyncValueGroup(
                    values.Key,
                    item.Group.Value,
                    SettingsSyncValueFormatter.Format(values.Key, item.Group.Value),
                    item.Group.IsDefault,
                    isShared,
                    [
                        .. item
                            .Group.Environments.OrderBy(environment => environment.IsThisEnvironment ? 0 : 1)
                            .Select(environment => new SettingsSyncGroupEnvironment(
                                environment.Id,
                                environment.Name,
                                environment.Os,
                                environment.IsThisEnvironment
                            )),
                    ]
                )),
        ];

        return new SettingsSyncValueSection(
            values.Key,
            withTitle ? SettingsSyncValueFormatter.GetLabel(values.Key) : null,
            ordered,
            isShared && (edited is null ? values.HasOwnValue : values.EnvironmentValues.ContainsKey(edited.Id)),
            edited is null
                ? SettingsStrings.SettingsScope_UseDefault
                : string.Format(SettingsStrings.SettingsScope_UseDefaultOn, edited.Name)
        );
    }
}

// A setting whose value differs between the environments, with a group per value. CanUseDefault is whether the
// environment the dialog shows has its own value of a Shared setting, which it can give up for the default;
// UseDefaultText names that environment.
internal sealed record SettingsSyncValueSection(
    string Key,
    string? Title,
    IReadOnlyList<SettingsSyncValueGroup> Groups,
    bool CanUseDefault,
    string UseDefaultText
)
{
    public bool HasTitle => Title is not null;
}

internal enum SettingsSyncRowMode
{
    Editable,

    // The value as text in place of the editor: a setting of another environment that only its own PC sets.
    ReadOnly,

    // Not shown: this PC does not know the other environment's value.
    Hidden,
}

internal sealed record SettingsSyncRowPresentation(
    SettingsSyncRowMode Mode,
    string? ValueText = null,
    string? ToolTip = null
)
{
    public static SettingsSyncRowPresentation Editable { get; } = new(SettingsSyncRowMode.Editable);

    public static SettingsSyncRowPresentation Hidden { get; } = new(SettingsSyncRowMode.Hidden);
}

// The environments that use one value: the default's users, or those that have the value as their own. Every
// environment can be set to the value of a Shared setting's group.
internal sealed record SettingsSyncValueGroup(
    string Key,
    JsonNode? Value,
    string ValueText,
    bool IsDefault,
    bool CanSetEveryEnvironment,
    IReadOnlyList<SettingsSyncGroupEnvironment> Environments
)
{
    public string KindText =>
        IsDefault ? SettingsStrings.SettingsScope_Default : SettingsStrings.SettingsScope_Environment;
}

internal sealed record SettingsSyncGroupEnvironment(string Id, string Name, string Os, bool IsThisEnvironment)
{
    public string DisplayName =>
        IsThisEnvironment ? string.Format(SettingsStrings.SettingsScope_ThisEnvironmentMark, Name) : Name;

    // The OS as the environments document spells it, which is how the keymap spells platforms.
    public Icon Icon =>
        Os.ToUpperInvariant() switch
        {
            "OSX" => Icon.DesktopMac,
            "LINUX" => Icon.DesktopTower,
            _ => Icon.Desktop,
        };

    public string OsName => SettingsSyncEnvironmentIdentity.OsDisplayName(Os);
}
