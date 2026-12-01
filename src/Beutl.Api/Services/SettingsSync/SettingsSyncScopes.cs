using System.Collections.Frozen;
using System.Reflection;
using Beutl.Configuration;

namespace Beutl.Api.Services.SettingsSync;

// The scope of every setting (#5085), read from the [SyncScope] attributes of the settings sections: a setting's own
// attribute, otherwise its section's. A setting with neither has no scope and fails SettingsSyncScopesTests, so each new
// setting gets a decision in its own PR.
internal static class SettingsSyncScopes
{
    // Keyed by "Section.Key": the top-level key of settings.json, then a member of it.
    public static readonly FrozenDictionary<string, SettingSyncScope> All = ReadAttributes();

    // False for a key this build does not know, such as one a newer build wrote.
    public static bool TryGetScope(string section, string key, out SettingSyncScope scope)
        => All.TryGetValue($"{section}.{key}", out scope);

    private static FrozenDictionary<string, SettingSyncScope> ReadAttributes()
    {
        var scopes = new Dictionary<string, SettingSyncScope>(StringComparer.Ordinal);
        foreach ((string section, ConfigurationBase config) in new GlobalConfiguration().Sections)
        {
            Type type = config.GetType();
            SettingSyncScope? sectionScope = type.GetCustomAttribute<SyncScopeAttribute>()?.Scope;

            // Every public property a section declares is a setting, saved under its own name.
            foreach (PropertyInfo property in type.GetProperties(
                         BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if ((property.GetCustomAttribute<SyncScopeAttribute>()?.Scope ?? sectionScope) is { } scope)
                    scopes.Add($"{section}.{property.Name}", scope);
            }
        }

        return scopes.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
