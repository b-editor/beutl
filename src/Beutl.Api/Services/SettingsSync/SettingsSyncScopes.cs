using System.Collections.Frozen;
using System.Reflection;
using Beutl.Configuration;

namespace Beutl.Api.Services.SettingsSync;

// The scope of every setting (#5085), read from the [SyncScope] attributes of the settings sections: a setting's own
// attribute, otherwise its section's. A setting with neither has no scope and fails SettingsSyncScopesTests, so each new
// setting gets a decision in its own PR.
internal static class SettingsSyncScopes
{
    private static readonly (FrozenDictionary<string, SettingSyncScope> Scopes, FrozenSet<string> OwnEnvironmentOnly) s_settings =
        ReadAttributes();

    // Keyed by "Section.Key": the top-level key of settings.json, then a member of it.
    public static readonly FrozenDictionary<string, SettingSyncScope> All = s_settings.Scopes;

    // The settings only their own environment can set (#5192), by the same keys.
    public static readonly FrozenSet<string> OwnEnvironmentOnly = s_settings.OwnEnvironmentOnly;

    // False for a key this build does not know, such as one a newer build wrote.
    public static bool TryGetScope(string section, string key, out SettingSyncScope scope)
        => All.TryGetValue($"{section}.{key}", out scope);

    // Whether another environment may only show the setting. Every place that writes for another environment asks here.
    public static bool IsOwnEnvironmentOnly(string key) => OwnEnvironmentOnly.Contains(key);

    private static (FrozenDictionary<string, SettingSyncScope>, FrozenSet<string>) ReadAttributes()
    {
        var scopes = new Dictionary<string, SettingSyncScope>(StringComparer.Ordinal);
        var ownEnvironmentOnly = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string section, ConfigurationBase config) in new GlobalConfiguration().Sections)
        {
            Type type = config.GetType();
            SyncScopeAttribute? sectionAttribute = type.GetCustomAttribute<SyncScopeAttribute>();

            // Every public property a section declares is a setting, saved under its own name.
            foreach (PropertyInfo property in type.GetProperties(
                         BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if ((property.GetCustomAttribute<SyncScopeAttribute>() ?? sectionAttribute) is not { } attribute)
                    continue;

                string key = $"{section}.{property.Name}";
                scopes.Add(key, attribute.Scope);
                if (attribute.OwnEnvironmentOnly)
                    ownEnvironmentOnly.Add(key);
            }
        }

        return (scopes.ToFrozenDictionary(StringComparer.Ordinal), ownEnvironmentOnly.ToFrozenSet(StringComparer.Ordinal));
    }
}
