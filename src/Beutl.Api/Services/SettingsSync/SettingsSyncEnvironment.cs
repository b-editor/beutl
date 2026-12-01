using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// What makes a home one environment: the machine, its OS and where the home is. A home whose stored identity differs, as
// after copying it to another machine, a VM clone or moving it, becomes a new environment, so that two machines never
// write one environment's values.
internal sealed record SettingsSyncEnvironmentIdentity(string MachineName, string Os, string HomePath, string DefaultName)
{
    public static SettingsSyncEnvironmentIdentity Create(string machineName, string os, string homePath)
        => new(machineName, os, NormalizeHomePath(homePath), NativeOAuthClient.DeviceName(machineName));

    // The OS is spelled as the keymap document spells platforms.
    public static SettingsSyncEnvironmentIdentity ForThisMachine(string homePath)
        => Create(Environment.MachineName, ContextCommandManager.CurrentPlatform.ToString(), homePath);

    // Machine names are case-insensitive on every OS Beutl runs on, and so are home paths on Windows and macOS.
    public bool Matches(SettingsSyncEnvironmentFile file)
        => string.Equals(file.MachineName, MachineName, StringComparison.OrdinalIgnoreCase)
           && string.Equals(file.Os, Os, StringComparison.Ordinal)
           && string.Equals(
               NormalizeHomePath(file.HomePath),
               HomePath,
               OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeHomePath(string path)
    {
        // A root keeps its separator.
        return string.IsNullOrWhiteSpace(path) ? "" : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    // This home's environment.json, or a new one when it is missing, unreadable or names another identity. A new
    // environment drops the outbox: what it holds was recorded for the environment the home was copied from, whose own
    // machine still pushes it.
    internal static SettingsSyncEnvironmentFile LoadOrCreate(SettingsSyncLocalStore store, SettingsSyncEnvironmentIdentity identity)
        => store.Locked(() =>
        {
            SettingsSyncEnvironmentFile? stored = store.ReadEnvironment();
            if (stored is { Id.Length: > 0 } && identity.Matches(stored))
            {
                if (string.IsNullOrWhiteSpace(stored.Name))
                    stored.Name = identity.DefaultName;

                return stored;
            }

            var created = new SettingsSyncEnvironmentFile
            {
                Id = Guid.NewGuid().ToString("D"),
                MachineName = identity.MachineName,
                Os = identity.Os,
                HomePath = identity.HomePath,
                Name = identity.DefaultName,
            };
            store.WriteEnvironment(created);

            SettingsSyncOutboxFile outbox = store.ReadOutbox();
            if (outbox.Entries.Count > 0)
            {
                outbox.Entries.Clear();
                store.WriteOutbox(outbox);
            }

            if (stored is not null)
            {
                Log.CreateLogger<SettingsSyncEnvironmentFile>().LogInformation(
                    "This home was settings sync environment {Previous}; it is a new environment {Id} here.",
                    stored.Id, created.Id);
            }

            return created;
        });
}
