using System.Text.Json.Nodes;
using Beutl.Configuration;

namespace Beutl.Api.Services.SettingsSync;

// The "settings" document: the Shared and PerEnvironment settings of settings.json, each with a default and the
// environments' own values (SettingsSyncScopedDocument). Its sections are those of settings.json, and SettingsSyncScopes
// tells each setting's scope.
internal sealed class SettingsSyncSettingsDocument : SettingsSyncScopedDocument
{
    public const string DocumentName = "settings";
    internal const string UICultureKey = "View.UICulture";

    private static readonly SettingsSyncKeyRules s_rules = new SettingsRules();

    private readonly GlobalConfiguration _configuration;
    private readonly Section[] _sections;

    public SettingsSyncSettingsDocument(GlobalConfiguration configuration)
    {
        _configuration = configuration;
        _sections = [.. configuration.Sections.Select(section => new Section(section.Key, section.Config))];
        foreach (Section section in _sections)
            Track(section);

        configuration.ConfigurationChanged += OnConfigurationChanged;
    }

    public override string Name => DocumentName;

    protected override IReadOnlyList<Section> Sections => _sections;

    protected override SettingsSyncKeyRules Rules => s_rules;

    public override void Dispose() => _configuration.ConfigurationChanged -= OnConfigurationChanged;

    // The document's own rules over what the outbox, a document's content and an environment's values hold.

    internal static void Overlay(
        JsonObject values,
        IEnumerable<SettingsSyncOutboxEntry> entries,
        string environmentId,
        IReadOnlySet<string>? environments = null
    ) => Overlay(s_rules, values, entries, environmentId, environments);

    internal static IEnumerable<string> SplitKeysOf(JsonObject content, string environmentId) =>
        SplitKeysOf(s_rules, content, environmentId);

    internal static Dictionary<string, SettingsSyncKeyValues> ReadKeys(
        JsonObject? content,
        IEnumerable<SettingsSyncOutboxEntry> pending,
        IEnumerable<string> keys,
        string environmentId
    ) => ReadKeys(s_rules, content, pending, keys, environmentId);

    internal static Dictionary<string, JsonNode?> ReadEnvironment(
        JsonObject? content,
        IEnumerable<SettingsSyncOutboxEntry> pending,
        string thisEnvironmentId,
        string environmentId
    ) => ReadEnvironment(s_rules, content, pending, thisEnvironmentId, environmentId);

    private void OnConfigurationChanged(object? sender, ConfigurationBase config)
    {
        Section section = Array.Find(_sections, section => ReferenceEquals(section.Config, config));
        if (section.Config is not null)
            OnSectionChanged(section);
    }

    private sealed class SettingsRules : SettingsSyncKeyRules
    {
        public override bool IsSynced(string key, out SettingSyncScope scope) =>
            SettingsSyncScopes.IsSynced(key, out scope);

        // Not a setting that can only be set on its own PC.
        public override bool CanWriteForOtherEnvironments(string key) => !SettingsSyncScopes.IsOwnEnvironmentOnly(key);
    }
}
