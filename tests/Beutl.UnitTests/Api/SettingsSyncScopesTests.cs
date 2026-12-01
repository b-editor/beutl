using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;

namespace Beutl.UnitTests.Api;

// Settings sync needs a scope for every key settings.json writes (#5085), so a new setting fails here until
// SettingsSyncScopes gives it one, and a removed setting fails here until its scope goes too.
[TestFixture]
public class SettingsSyncScopesTests
{
    [Test]
    public void Every_key_settings_json_writes_has_a_scope()
    {
        string[] missing =
        [
            .. WrittenKeys()
                .Where(key => !SettingsSyncScopes.TryGetScope(key.Section, key.Key, out _))
                .Select(key => $"{key.Section}.{key.Key}")
                .Order(StringComparer.Ordinal)
        ];

        Assert.That(missing, Is.Empty, $"Add a scope in SettingsSyncScopes for: {string.Join(", ", missing)}");
    }

    [Test]
    public void Every_key_with_a_scope_is_written_to_settings_json()
    {
        HashSet<string> written = [.. WrittenKeys().Select(key => $"{key.Section}.{key.Key}")];
        string[] stale =
        [
            .. SettingsSyncScopes.All.Keys
                .Where(key => !written.Contains(key))
                .Order(StringComparer.Ordinal)
        ];

        Assert.That(
            stale,
            Is.Empty,
            $"Remove from SettingsSyncScopes the keys settings.json does not write: {string.Join(", ", stale)}");
    }

    // The tests above compare keys only, so a key listed under the wrong scope passes them. A new setting changes the
    // count of its scope here too.
    [Test]
    public void Each_scope_holds_the_keys_decided_for_it()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Count(SettingSyncScope.Shared), Is.EqualTo(45));
            Assert.That(Count(SettingSyncScope.PerEnvironment), Is.EqualTo(27));
            Assert.That(Count(SettingSyncScope.NotSynced), Is.EqualTo(34));
        });

        static int Count(SettingSyncScope scope) => SettingsSyncScopes.All.Values.Count(value => value == scope);
    }

    // Every member of every section that Save writes, with a value set for each member it writes only when set.
    private static List<(string Section, string Key)> WrittenKeys()
    {
        string directory = Directory.CreateTempSubdirectory("settings-sync-scopes").FullName;
        try
        {
            var config = new GlobalConfiguration();
            config.ViewConfig.WindowPosition.Value = (10, 20);
            config.ViewConfig.WindowSize.Value = (800, 600);
            // Left out while blank, not only while empty.
            config.AiAgentConfig.LiveMcpToken.Value = "token";

            string path = Path.Combine(directory, "settings.json");
            config.Save(path);

            var keys = new List<(string Section, string Key)>();
            foreach ((string section, JsonNode? members) in (JsonObject)JsonNode.Parse(File.ReadAllText(path))!)
            {
                // The version of the build that saved the file, not a section.
                if (section == "Version")
                    continue;

                // Every other top-level value is a section, and anything else fails here instead of being skipped.
                foreach ((string key, _) in (JsonObject)members!)
                {
                    if (key != "$type")
                        keys.Add((section, key));
                }
            }

            return keys;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
