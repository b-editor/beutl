using System.Collections.Frozen;
using System.Reflection;
using Beutl.Configuration;

namespace Beutl.Api.Services.SettingsSync;

// The scope of every setting (#5085), read from the [SyncScope] attributes of the settings sections: a setting's own
// attribute, otherwise its section's. A setting with neither has no scope and fails SettingsSyncScopesTests, so each new
// setting gets a decision in its own PR.
internal static class SettingsSyncScopes
{
    private static readonly (
        FrozenDictionary<string, SettingSyncScope> Scopes,
        FrozenSet<string> OwnEnvironmentOnly
    ) s_settings = ReadAttributes();

    // Keyed by "Section.Key": the top-level key of settings.json, then a member of it.
    public static readonly FrozenDictionary<string, SettingSyncScope> All = s_settings.Scopes;

    // The settings only their own environment can set (#5192), by the same keys.
    public static readonly FrozenSet<string> OwnEnvironmentOnly = s_settings.OwnEnvironmentOnly;

    // False for a key this build does not know, such as one a newer build wrote.
    public static bool TryGetScope(string section, string key, out SettingSyncScope scope) =>
        All.TryGetValue($"{section}.{key}", out scope);

    // The scope of a synced setting, by its "Section.Key". False for a key this build does not know and for a NotSynced
    // one.
    public static bool IsSynced(string key, out SettingSyncScope scope) =>
        All.TryGetValue(key, out scope) && scope != SettingSyncScope.NotSynced;

    public static bool IsSynced(string key) => IsSynced(key, out _);

    // Whether the setting is a Shared one: the only kind an environment can split from the default and put back on it.
    public static bool IsShared(string key) =>
        All.TryGetValue(key, out SettingSyncScope scope) && scope == SettingSyncScope.Shared;

    // Whether another environment may only show the setting. Every place that writes for another environment asks here.
    public static bool IsOwnEnvironmentOnly(string key) => OwnEnvironmentOnly.Contains(key);

    // The settings a settings class declares a scope for, each under the name it is saved under: every public property
    // with a [SyncScope] of its own, or of the class that declares the property. A property with neither is left out.
    // Read anew at every call and kept by no type, so that an extension's types can still unload.
    public static IEnumerable<(string Name, SettingSyncScope Scope, bool OwnEnvironmentOnly)> Read(Type settingsType)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (Type? type = settingsType; type is not null && type != typeof(object); type = type.BaseType)
        {
            SyncScopeAttribute? classAttribute = type.GetCustomAttribute<SyncScopeAttribute>(inherit: false);
            foreach (
                PropertyInfo property in type.GetProperties(
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )
            )
            {
                // A property a derived class declares again hides this one.
                if (
                    !seen.Add(property.Name)
                    || (property.GetCustomAttribute<SyncScopeAttribute>() ?? classAttribute) is not { } attribute
                )
                {
                    continue;
                }

                yield return (
                    property.Name,
                    attribute.Scope,
                    property.GetCustomAttribute<SyncOwnEnvironmentOnlyAttribute>() is not null
                );
            }
        }
    }

    private static (FrozenDictionary<string, SettingSyncScope>, FrozenSet<string>) ReadAttributes()
    {
        var scopes = new Dictionary<string, SettingSyncScope>(StringComparer.Ordinal);
        var ownEnvironmentOnly = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string section, ConfigurationBase config) in new GlobalConfiguration().Sections)
        {
            foreach ((string name, SettingSyncScope scope, bool own) in Read(config.GetType()))
            {
                string key = $"{section}.{name}";
                scopes.Add(key, scope);
                if (own)
                    ownEnvironmentOnly.Add(key);
            }
        }

        return (
            scopes.ToFrozenDictionary(StringComparer.Ordinal),
            ownEnvironmentOnly.ToFrozenSet(StringComparer.Ordinal)
        );
    }
}
