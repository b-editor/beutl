using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Beutl.Api.Services.SettingsSync;

// The id the OS gives this machine, which a renamed machine and a changed network keep (#5136). Settings sync stores
// and compares only its hash: the id itself is never written to a file or a log.
internal static class SettingsSyncMachineId
{
    // The hashes in every home's environment.json start from this prefix and from how Hash spells an id. Changing
    // either one turns every home into a new environment.
    private const string HashPrefix = "beutl-settings-sync-machine-id-v1:";

    private static readonly string[] s_linuxFiles = ["/etc/machine-id", "/var/lib/dbus/machine-id"];

    // This machine's id, or null where none can be read, which leaves the machine name to tell machines apart. It never
    // throws: it runs while the app starts.
    public static string? Read()
    {
        string? id;
        try
        {
            id =
                OperatingSystem.IsWindows() ? ReadWindows()
                : OperatingSystem.IsMacOS() ? ReadMacOS()
                : OperatingSystem.IsLinux() ? ReadLinux(s_linuxFiles)
                : null;
        }
        catch (Exception ex)
        {
            Log.CreateLogger(typeof(SettingsSyncMachineId))
                .LogWarning(ex, "Could not read this machine's id; settings sync tells this machine by its name.");
            return null;
        }

        // A missing or invalid id throws nothing, and is worth a line as well: without an id, renaming the machine makes
        // its home a new environment.
        if (id is null)
        {
            Log.CreateLogger(typeof(SettingsSyncMachineId))
                .LogWarning("This machine has no id that can be read; settings sync tells this machine by its name.");
        }

        return id;
    }

    // SHA-256 of the prefix and the id, as lowercase hex. The id counts without its case and the whitespace around it.
    // Null for no id.
    public static string? Hash(string? machineId)
    {
        if (string.IsNullOrWhiteSpace(machineId))
            return null;

        string id = machineId.Trim().ToLowerInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(HashPrefix + id)));
    }

    // A GUID in any spelling, as Windows' MachineGuid and a Mac's hardware UUID are. The empty GUID is no id.
    internal static string? ParseGuid(string? text) =>
        Guid.TryParse(text, out Guid id) && id != Guid.Empty ? id.ToString("D") : null;

    // machine-id(5): 32 hexadecimal digits and a newline. Anything else is no id, as an empty file in an image and
    // "uninitialized" during a first boot are.
    internal static string? ParseLinux(string? text)
    {
        string id = (text ?? "").Trim();
        return id.Length == 32 && id.All(char.IsAsciiHexDigit) && id.Any(digit => digit != '0')
            ? id.ToLowerInvariant()
            : null;
    }

    // The first of the files that holds an id. Flatpak shows the host's /etc/machine-id inside its sandbox.
    internal static string? ReadLinux(IEnumerable<string> files)
    {
        foreach (string file in files)
        {
            try
            {
                if (File.Exists(file) && ParseLinux(File.ReadAllText(file)) is { } id)
                    return id;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file that cannot be read counts as missing.
            }
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadWindows()
    {
        // The 64-bit view: a 32-bit process is otherwise redirected to WOW6432Node, which has no MachineGuid.
        using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? key = machine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return ParseGuid(key?.GetValue("MachineGuid") as string);
    }

    // The hardware UUID, the one System Information shows.
    [SupportedOSPlatform("macos")]
    private static unsafe string? ReadMacOS()
    {
        byte* uuid = stackalloc byte[16];
        // The longest the call may wait for the UUID. A zero time would wait without a limit.
        var wait = new Timespec { Seconds = 1 };
        return gethostuuid(uuid, &wait) == 0
            ? ParseGuid(new Guid(new ReadOnlySpan<byte>(uuid, 16), bigEndian: true).ToString("D"))
            : null;
    }

    // int gethostuuid(uuid_t id, const struct timespec *wait): 0, or -1 with errno.
    [DllImport("/usr/lib/libSystem.dylib")]
    private static extern unsafe int gethostuuid(byte* uuid, Timespec* wait);

    // struct timespec on 64-bit macOS: two longs.
    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }
}
