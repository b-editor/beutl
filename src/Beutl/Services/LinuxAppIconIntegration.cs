using System.Runtime.Versioning;
using System.Text;
using Avalonia.Platform;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// The Linux launcher that installed Beutl, as LinuxAppIconIntegration tells it from the running process.
internal enum LinuxAppLauncher
{
    // A zip, a source build or a layout Beutl does not know: no launcher to change.
    None,
    Flatpak,
    Debian,
}

// Linux: keeps the chosen icon on the launcher that installed Beutl, so the dash and the app grid show it while Beutl
// is quit too (#5458). Window.Icon covers the running windows. Each change writes or removes a file in the user's data
// directory, which the desktop reads before the system's:
// - Flatpak: the desktop file names the theme icon net.beditor.Beutl, which Flatpak exports to a system data
//   directory. Light puts the light tile under that name in the user's hicolor theme, and Dark takes it away.
// - deb: the desktop file names /usr/share/pixmaps/beutl_icon.png. Light writes a marked copy of the system's
//   beutl.desktop whose Icon= names the light tile, and Dark removes it.
// A file that Beutl did not write stays as it is.
[SupportedOSPlatform("linux")]
internal sealed class LinuxAppIconIntegration : IAppIconPlatformIntegration
{
    internal const string FlatpakAppId = "net.beditor.Beutl";

    // The key that tells Beutl's override of beutl.desktop from one the user wrote.
    internal const string OverrideMarker = "X-Beutl-AppIconOverride";

    // Where the deb installs Beutl. Environment.ProcessPath resolves the /usr/bin/beutl symlink to it.
    internal const string DebianProgram = "/usr/lib/beutl/Beutl";

    private const string DesktopEntryGroup = "[Desktop Entry]";
    private const string DesktopFileName = "beutl.desktop";

    private static readonly ILogger s_logger = Log.CreateLogger<LinuxAppIconIntegration>();

    private readonly string _systemDesktopFile;
    private readonly string? _dataHome;
    private readonly byte[]? _lightIcon;

    public LinuxAppIconIntegration()
        : this("/", Environment.GetEnvironmentVariable, Environment.ProcessPath, LoadLightIcon)
    {
    }

    // root stands for "/" in the paths of the system's files, so that a test can put them in a temporary folder.
    internal LinuxAppIconIntegration(
        string root, Func<string, string?> environment, string? processPath, Func<byte[]> loadLightIcon)
    {
        _systemDesktopFile = Path.Combine(root, "usr", "share", "applications", DesktopFileName);
        string? home = environment("HOME");
        if (File.Exists(Path.Combine(root, ".flatpak-info")))
        {
            // Inside the sandbox XDG_DATA_HOME is the app's own ~/.var/app/<id>/data, which the desktop never reads.
            // Flatpak passes the host's value as HOST_XDG_DATA_HOME when the host sets one; the home directory is the
            // host's, as --filesystem=host shares it.
            _dataHome = DataHome(environment("HOST_XDG_DATA_HOME"), home);
            if (environment("FLATPAK_ID") == FlatpakAppId && _dataHome != null)
                Launcher = LinuxAppLauncher.Flatpak;
        }
        else if (processPath == DebianProgram && File.Exists(_systemDesktopFile))
        {
            _dataHome = DataHome(environment("XDG_DATA_HOME"), home);
            if (_dataHome != null)
                Launcher = LinuxAppLauncher.Debian;
        }

        // Read here, on the UI thread that makes the integrations, as Beutl reads its other Avalonia assets; Apply
        // runs on a background thread. A zip or a source build reads nothing.
        if (Launcher != LinuxAppLauncher.None)
        {
            try
            {
                _lightIcon = loadLightIcon();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                s_logger.LogWarning(ex, "Could not read the light app icon, so the launcher keeps its icon.");
                Launcher = LinuxAppLauncher.None;
            }
        }
    }

    public LinuxAppLauncher Launcher { get; }

    public bool RunsOnUIThread => false;

    private byte[] LightIcon => _lightIcon!;

    // The 256 px light tile, the size of the icon that the Flatpak exports.
    internal static byte[] LoadLightIcon()
    {
        using Stream stream = AssetLoader.Open(new Uri("avares://Beutl.Controls/Assets/logo-light.png"));
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    public void Apply(AppIconVariant icon)
    {
        switch (Launcher)
        {
            case LinuxAppLauncher.Flatpak:
                ApplyToFlatpak(icon);
                break;
            case LinuxAppLauncher.Debian:
                ApplyToDebian(icon);
                break;
        }
    }

    private void ApplyToFlatpak(AppIconVariant icon)
    {
        string theme = Path.Combine(_dataHome!, "icons", "hicolor");
        string path = Path.Combine(theme, "256x256", "apps", FlatpakAppId + ".png");
        // An icon of the same name that the user put there is theirs, so Light leaves it in place of the light tile.
        bool? changed = icon == AppIconVariant.Light
            ? Step("write", path, () => PutLightIcon(path, replaceOtherImage: false))
            : Step("remove", path, () => RemoveLightIcon(path));

        // GTK trusts the theme's icon-theme.cache only while it is newer than the theme directory, and a file added
        // to or removed from 256x256/apps does not change that directory's time.
        if (changed == true)
            Step("touch", theme, () => Touch(theme));
    }

    // The override goes beside the user's other desktop files and names its icon by path, as the system's file does,
    // so that no icon theme or theme cache stands between it and the light tile.
    private void ApplyToDebian(AppIconVariant icon)
    {
        string desktopFile = Path.Combine(_dataHome!, "applications", DesktopFileName);
        string iconPath = Path.Combine(_dataHome!, "icons", "hicolor", "256x256", "apps", "beutl-light.png");

        // An override without the marker is the user's own, which Beutl neither replaces nor removes, nor takes the
        // icon away from.
        if (!TryReadText(desktopFile, out string? existing))
            return;

        if (existing != null && !IsMarked(existing))
        {
            s_logger.LogInformation("{Path} is not Beutl's own, so the launcher keeps its icon.", desktopFile);
            return;
        }

        if (icon == AppIconVariant.Light)
        {
            // Made again from the system's file on every apply, so that a package update to Exec= or the rest
            // reaches the override the next time Beutl starts.
            if (!TryReadText(_systemDesktopFile, out string? system)
                || system == null
                || CreateOverride(system, iconPath) is not { } wanted)
            {
                return;
            }

            // The icon first, so that the override never names a file that is not there.
            if (Step("write", iconPath, () => PutLightIcon(iconPath, replaceOtherImage: true)) == null)
                return;

            if (wanted != existing)
                Step("write", desktopFile, () => Write(desktopFile, new UTF8Encoding(false).GetBytes(wanted)));
        }
        else
        {
            // The override first, so that an override left by a failed removal still has its icon.
            if (existing != null && Step("remove", desktopFile, () => Delete(desktopFile)) == null)
                return;

            Step("remove", iconPath, () => RemoveLightIcon(iconPath));
        }
    }

    // The system's desktop file with Icon= in [Desktop Entry] naming iconPath and the marker beside it. Every other
    // line stays as it was, but for TryExec=, which is added when the file has none: it names the program of Exec=,
    // so that the override hides itself once the package is removed rather than leave a launcher that starts nothing.
    // null when the file has no [Desktop Entry].
    internal static string? CreateOverride(string systemFile, string iconPath)
    {
        List<string> lines = [.. systemFile.Split('\n')];
        int start = lines.FindIndex(line => line.Trim() == DesktopEntryGroup);
        if (start < 0)
            return null;

        int end = lines.FindIndex(start + 1, line => line.TrimStart().StartsWith('['));
        if (end < 0)
            end = lines.Count;

        int icon = -1;
        string? tryExec = null;
        string? exec = null;
        int last = start;
        for (int i = start + 1; i < end; i++)
        {
            switch (KeyOf(lines[i], out string value))
            {
                case null:
                    continue;
                case "Icon":
                    icon = i;
                    break;
                case "TryExec":
                    tryExec = value;
                    break;
                case "Exec":
                    exec = value;
                    break;
            }

            last = i;
        }

        var added = new List<string>(3);
        if (icon >= 0)
            lines.RemoveAt(icon);

        added.Add("Icon=" + Escape(iconPath));
        added.Add(OverrideMarker + "=true");
        if (tryExec == null && ProgramOf(exec) is { } program)
            added.Add("TryExec=" + program);

        // Where Icon= was, or after the group's last key, before the blank lines that end it.
        lines.InsertRange(icon >= 0 ? icon : last + 1, added);
        return string.Join('\n', lines);
    }

    // Whether [Desktop Entry] carries the marker, so the file is Beutl's.
    internal static bool IsMarked(string desktopFile)
    {
        bool inEntry = false;
        foreach (string line in desktopFile.Split('\n'))
        {
            if (line.TrimStart().StartsWith('['))
            {
                inEntry = line.Trim() == DesktopEntryGroup;
            }
            else if (inEntry && KeyOf(line, out string value) == OverrideMarker)
            {
                return value == "true";
            }
        }

        return false;
    }

    // The key of a "Key=Value" line, or null for a comment, a blank line or a group header.
    private static string? KeyOf(string line, out string value)
    {
        value = "";
        string trimmed = line.TrimEnd('\r');
        int equals = trimmed.IndexOf('=');
        if (equals <= 0 || trimmed.TrimStart().StartsWith('#'))
            return null;

        value = trimmed[(equals + 1)..].Trim();
        return trimmed[..equals].Trim();
    }

    // The program that Exec= runs, unless it is quoted, which this does not take apart.
    private static string? ProgramOf(string? exec)
    {
        string? program = exec?.Split(' ', 2)[0];
        return string.IsNullOrEmpty(program) || program.StartsWith('"') || program.Contains('%') ? null : program;
    }

    // The desktop entry spec's escapes for a string value.
    private static string Escape(string value) => value
        .Replace("\\", "\\\\")
        .Replace("\n", "\\n")
        .Replace("\r", "\\r")
        .Replace("\t", "\\t");

    // XDG_DATA_HOME when it holds an absolute path, which is all the XDG base directory spec accepts; otherwise
    // ~/.local/share. null without a home directory.
    private static string? DataHome(string? xdgDataHome, string? home)
    {
        if (!string.IsNullOrEmpty(xdgDataHome) && Path.IsPathFullyQualified(xdgDataHome))
            return xdgDataHome;

        return !string.IsNullOrEmpty(home) && Path.IsPathFullyQualified(home)
            ? Path.Combine(home, ".local", "share")
            : null;
    }

    // Writes the light tile to path unless it is there already. With replaceOtherImage false, another image at path
    // is the user's, which stays. True when it wrote.
    private bool PutLightIcon(string path, bool replaceOtherImage)
    {
        byte[] light = LightIcon;
        if (File.Exists(path))
        {
            if (File.ReadAllBytes(path).AsSpan().SequenceEqual(light))
                return false;

            if (!replaceOtherImage)
            {
                s_logger.LogInformation("{Path} is an icon of the user's, so the launcher keeps it.", path);
                return false;
            }
        }

        Write(path, light);
        return true;
    }

    // Removes path only when it holds the light tile, never an icon of the user's. True when it removed.
    private bool RemoveLightIcon(string path)
    {
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(LightIcon))
            return false;

        File.Delete(path);
        return true;
    }

    // The desktop watches these folders for *.desktop and *.png files, so the file is written under a name it skips
    // and then renamed over the old one.
    private static bool Write(string path, byte[] bytes)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Environment.ProcessId}.tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }

        return true;
    }

    private static bool Delete(string path)
    {
        File.Delete(path);
        return true;
    }

    private static bool Touch(string directory)
    {
        Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow);
        return true;
    }

    // The text of path, or null when there is no such file. False when it could not be read, which is logged.
    private static bool TryReadText(string path, out string? text)
    {
        string? read = null;
        bool done = Step("read", path, () =>
        {
            if (File.Exists(path))
                read = File.ReadAllText(path);

            return true;
        }) != null;
        text = read;
        return done;
    }

    // Runs one step of an apply and logs its failure, so that a failed step stops only what depends on it. null when
    // it failed, else whether it changed a file.
    private static bool? Step(string action, string path, Func<bool> step)
    {
        try
        {
            return step();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not {Action} {Path} for the app icon.", action, path);
            return null;
        }
    }
}
