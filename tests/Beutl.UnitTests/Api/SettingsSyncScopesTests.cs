using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;

namespace Beutl.UnitTests.Api;

// Settings sync needs a scope for every key settings.json writes (#5085), so a new setting fails here until it or its
// section carries a [SyncScope] attribute.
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
                .Order(StringComparer.Ordinal),
        ];

        Assert.That(missing, Is.Empty, $"Add a [SyncScope] attribute to: {string.Join(", ", missing)}");
    }

    [Test]
    public void Every_key_with_a_scope_is_written_to_settings_json()
    {
        HashSet<string> written = [.. WrittenKeys().Select(key => $"{key.Section}.{key.Key}")];
        string[] stale =
        [
            .. SettingsSyncScopes.All.Keys.Where(key => !written.Contains(key)).Order(StringComparer.Ordinal),
        ];

        Assert.That(
            stale,
            Is.Empty,
            $"These properties have a scope, but settings.json does not write them: {string.Join(", ", stale)}"
        );
    }

    // The tests above compare keys only, so a key listed under the wrong scope passes them. A new setting changes the
    // count of its scope here too.
    [Test]
    public void Each_scope_holds_the_keys_decided_for_it()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Count(SettingSyncScope.Shared), Is.EqualTo(51));
            Assert.That(Count(SettingSyncScope.PerEnvironment), Is.EqualTo(28));
            Assert.That(Count(SettingSyncScope.NotSynced), Is.EqualTo(40));
        });

        static int Count(SettingSyncScope scope) => SettingsSyncScopes.All.Values.Count(value => value == scope);
    }

    // Two keys that swap scopes keep every count, so the decisions that protect the user are pinned by name: secrets
    // never leave the machine, and a permission mode loosened on one machine must not loosen another.
    [Test]
    public void Secrets_stay_here_and_the_permission_mode_stays_per_environment()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SettingsSyncScopes.All["AiAgent.LiveMcpToken"], Is.EqualTo(SettingSyncScope.NotSynced));
            Assert.That(
                SettingsSyncScopes.All["AiAgent.CustomRuntimeProvidersJson"],
                Is.EqualTo(SettingSyncScope.NotSynced)
            );
            Assert.That(
                SettingsSyncScopes.All["AiAgent.DefaultPermissionMode"],
                Is.EqualTo(SettingSyncScope.PerEnvironment)
            );
        });
    }

    // The projects that the windows showed are files of this machine, which crash recovery opens again on it (#5307).
    [Test]
    public void The_projects_of_the_windows_stay_here()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SettingsSyncScopes.All["View.WindowProjectFiles"], Is.EqualTo(SettingSyncScope.NotSynced));
            Assert.That(SettingsSyncScopes.IsSynced("View.WindowProjectFiles"), Is.False);
        });
    }

    // The settings another environment may show and never write (#5192): those chosen from what a machine has, and the
    // permission mode, which one machine must not loosen for another. Each keeps its own value per environment.
    [Test]
    public void The_settings_only_their_own_environment_sets_are_the_ones_decided()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                SettingsSyncScopes.OwnEnvironmentOnly,
                Is.EquivalentTo(
                    new[]
                    {
                        "Graphics.SelectedGpuName",
                        "AiAgent.DefaultRuntimeProviderId",
                        "AiAgent.DefaultModel",
                        "AiAgent.DefaultReasoningEffort",
                        "AiAgent.DefaultPermissionMode",
                    }
                )
            );
            Assert.That(
                SettingsSyncScopes.OwnEnvironmentOnly.Select(key => SettingsSyncScopes.All[key]),
                Is.All.EqualTo(SettingSyncScope.PerEnvironment)
            );
            Assert.That(SettingsSyncScopes.IsOwnEnvironmentOnly("AiAgent.DefaultPermissionMode"), Is.True);
            Assert.That(SettingsSyncScopes.IsOwnEnvironmentOnly("Editor.FrameCacheMaxSize"), Is.False);
            Assert.That(SettingsSyncScopes.IsOwnEnvironmentOnly("Editor.NoSuchSetting"), Is.False);
        });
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
