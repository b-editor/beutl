using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// What makes a home one environment: the machine, its OS and where the home is. A home whose stored identity differs, as
// after copying it to another machine, a VM clone or moving it, becomes a new environment, so that two machines never
// write one environment's values.
//
// The machine is told by the hash of the id its OS gives it (SettingsSyncMachineId), which a renamed machine keeps, and
// by its name only where no id can be read. The name is otherwise kept for the default environment name and for display.
internal sealed record SettingsSyncEnvironmentIdentity(
    string MachineName,
    string? MachineIdHash,
    string Os,
    string HomePath,
    string DefaultName
)
{
    // machineId is the machine's id itself, of which only the hash is kept. Null is a machine whose id cannot be read.
    public static SettingsSyncEnvironmentIdentity Create(
        string machineName,
        string os,
        string homePath,
        string? machineId = null
    ) =>
        new(
            machineName,
            SettingsSyncMachineId.Hash(machineId),
            os,
            NormalizeHomePath(homePath),
            NativeOAuthClient.DeviceName(machineName)
        );

    // The OS is spelled as the keymap document spells platforms. readMachineId replaces the OS's id in tests.
    public static SettingsSyncEnvironmentIdentity ForThisMachine(
        string homePath,
        Func<string?>? readMachineId = null
    ) =>
        Create(
            Environment.MachineName,
            ContextCommandManager.CurrentPlatform.ToString(),
            homePath,
            (readMachineId ?? SettingsSyncMachineId.Read)()
        );

    // What an OS is called where it is shown, from how ForThisMachine spells it. Another spelling, such as that of an
    // OS a newer build runs on, is shown as it is.
    public static string OsDisplayName(string os) =>
        os.ToUpperInvariant() switch
        {
            "WINDOWS" => "Windows",
            "OSX" => "macOS",
            "LINUX" => "Linux",
            _ => os,
        };

    // Home paths are case-insensitive on Windows and macOS.
    public bool Matches(SettingsSyncEnvironmentFile file) =>
        IsSameMachine(file)
        && string.Equals(file.Os, Os, StringComparison.Ordinal)
        && string.Equals(
            NormalizeHomePath(file.HomePath),
            HomePath,
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase
        );

    // By the machine id when this machine and the file both have one. Otherwise by the machine name, which is
    // case-insensitive on every OS Beutl runs on: this machine's id cannot be read, or the file is from a build that
    // did not write it.
    private bool IsSameMachine(SettingsSyncEnvironmentFile file) =>
        MachineIdHash is not null && !string.IsNullOrEmpty(file.MachineIdHash)
            ? string.Equals(file.MachineIdHash, MachineIdHash, StringComparison.Ordinal)
            : string.Equals(file.MachineName, MachineName, StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeHomePath(string path)
    {
        // A root keeps its separator.
        return string.IsNullOrWhiteSpace(path) ? "" : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    // This home's environment.json, or a new one when it is missing, unreadable or names another identity. A new
    // environment drops the outbox: what it holds was recorded for the environment the home was copied from, whose own
    // machine still pushes it.
    internal static SettingsSyncEnvironmentFile LoadOrCreate(
        SettingsSyncLocalStore store,
        SettingsSyncEnvironmentIdentity identity
    ) =>
        store.Locked(() =>
        {
            SettingsSyncEnvironmentFile? stored = store.ReadEnvironment();
            if (stored is { Id.Length: > 0 } && identity.Matches(stored))
            {
                if (string.IsNullOrWhiteSpace(stored.Name))
                    stored.Name = identity.DefaultName;

                // A file without a machine id takes this machine's, and a renamed machine's file takes the new name.
                // The file keeps its machine id while this machine's cannot be read.
                string? machineIdHash = identity.MachineIdHash ?? stored.MachineIdHash;
                if (stored.MachineIdHash != machineIdHash || stored.MachineName != identity.MachineName)
                {
                    stored.MachineIdHash = machineIdHash;
                    stored.MachineName = identity.MachineName;
                    store.WriteEnvironment(stored);
                }

                return stored;
            }

            var created = new SettingsSyncEnvironmentFile
            {
                Id = Guid.NewGuid().ToString("D"),
                MachineName = identity.MachineName,
                MachineIdHash = identity.MachineIdHash,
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
                Log.CreateLogger<SettingsSyncEnvironmentFile>()
                    .LogInformation(
                        "This home was settings sync environment {Previous}; it is a new environment {Id} here.",
                        stored.Id,
                        created.Id
                    );
            }

            return created;
        });
}
