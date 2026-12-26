using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Windows: a pinned taskbar button shows its shortcut's icon even while Beutl runs, as do the Start menu and the
// desktop, so the window icon reaches none of them. Light points the user's shortcuts to the running Beutl.exe that
// show the exe's own icon at the light .ico that ships next to it; Dark gives back the exe's own icon to the shortcuts
// that Light changed. An icon that the user chose stays with either. Every other shortcut stays as it is, and so do the
// all-users ones, which a normal user cannot write. The installer recreates its shortcuts without an icon on update, and the next start applies again.
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "Shell link COM runs only on Windows; CI collects coverage on Linux.")]
internal sealed partial class WindowsAppIconIntegration : IAppIconPlatformIntegration
{
    // Explorer reloads its icons on this, and a pinned button changes at once.
    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0;

    private static readonly ILogger s_logger = Log.CreateLogger<WindowsAppIconIntegration>();
    private static readonly EnumerationOptions s_topLevel = new() { IgnoreInaccessible = true };
    private static readonly EnumerationOptions s_withSubfolders = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
    };

    private readonly string? _exePath;
    private readonly string _lightIconPath;
    private readonly IReadOnlyList<ShortcutFolder> _folders;
    private readonly Action _notifyShell;

    public WindowsAppIconIntegration()
        : this(
            OwnExePath(),
            Path.Combine(AppContext.BaseDirectory, "AppIcons", "logo-light.ico"),
            UserShortcutFolders(),
            NotifyShell
        ) { }

    // exePath is the program whose shortcuts follow the icon; null leaves every shortcut alone. notifyShell runs once
    // after an Apply that rewrote a shortcut.
    internal WindowsAppIconIntegration(
        string? exePath,
        string lightIconPath,
        IReadOnlyList<ShortcutFolder> folders,
        Action notifyShell
    )
    {
        _exePath = exePath is null ? null : Path.GetFullPath(exePath);
        _lightIconPath = Path.GetFullPath(lightIconPath);
        _folders = folders;
        _notifyShell = notifyShell;
    }

    public bool RunsOnUIThread => false;

    public void Apply(AppIconVariant icon)
    {
        if (_exePath is null)
            return;

        // A shortcut that points at a missing file shows a blank icon.
        if (icon == AppIconVariant.Light && !File.Exists(_lightIconPath))
        {
            s_logger.LogWarning(
                "The light app icon {Path} is missing, so the shortcuts keep their icons.",
                _lightIconPath
            );
            return;
        }

        bool changed = false;
        List<string>? failed = null;
        Exception? firstFailure = null;
        foreach (ShortcutFolder folder in _folders)
        {
            string[] shortcuts;
            try
            {
                if (!Path.IsPathFullyQualified(folder.Path) || !Directory.Exists(folder.Path))
                    continue;

                shortcuts = Directory.GetFiles(
                    folder.Path,
                    "*.lnk",
                    folder.IncludeSubfolders ? s_withSubfolders : s_topLevel
                );
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail(folder.Path, ex);
                continue;
            }

            // One shortcut that is locked or unreadable does not stop the others.
            foreach (string shortcut in shortcuts)
            {
                try
                {
                    changed |= ApplyTo(shortcut, icon);
                }
                catch (Exception ex)
                {
                    Fail(shortcut, ex);
                }
            }
        }

        if (changed)
            _notifyShell();

        if (failed is not null)
        {
            s_logger.LogWarning(
                firstFailure,
                "Could not show the {Icon} app icon on {Count} shortcuts or folders: {Paths}",
                icon,
                failed.Count,
                failed
            );
        }

        void Fail(string path, Exception ex)
        {
            (failed ??= []).Add(path);
            firstFailure ??= ex;
        }
    }

    // True when the shortcut was rewritten. One whose icon is already right is not, so a start does not touch it.
    private bool ApplyTo(string shortcut, AppIconVariant icon)
    {
        using WindowsShellLink link = WindowsShellLink.Load(shortcut);
        if (!IsPath(link.GetTargetPath(), _exePath!))
            return false;

        (string iconPath, int index) = link.GetIconLocation();
        bool showsLight = IsPath(iconPath, _lightIconPath);
        // The exe's own icon: no path, as the installer writes it, or the exe itself.
        bool showsExe = iconPath.Length == 0 || IsPath(iconPath, _exePath!);
        string? newIconPath = icon switch
        {
            // An icon that the user chose stays, as it does with Dark.
            AppIconVariant.Light when showsExe || (showsLight && index != 0) => _lightIconPath,
            // An empty path is what the installer writes: the exe's own icon.
            AppIconVariant.Dark when showsLight => "",
            _ => null,
        };
        if (newIconPath is null)
            return false;

        link.SetIconLocation(newIconPath, 0);
        link.Save(shortcut);
        return true;
    }

    // Whether a path from a shortcut names fullPath. Shortcuts can hold environment variables.
    private static bool IsPath(string path, string fullPath)
    {
        return path.Length != 0
            && string.Equals(
                Path.GetFullPath(Environment.ExpandEnvironmentVariables(path)),
                fullPath,
                StringComparison.OrdinalIgnoreCase
            );
    }

    // The running Beutl.exe. Started as `dotnet Beutl.dll`, the process is dotnet.exe, whose shortcuts are not Beutl's.
    private static string? OwnExePath()
    {
        string? path = Environment.ProcessPath;
        return
            path is not null
            && string.Equals(
                Path.GetDirectoryName(path),
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                StringComparison.OrdinalIgnoreCase
            )
            ? path
            : null;
    }

    // The current user's Start menu programs, desktop and pinned taskbar buttons.
    private static ShortcutFolder[] UserShortcutFolders() =>
        [
            new(Environment.GetFolderPath(Environment.SpecialFolder.Programs), IncludeSubfolders: true),
            new(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), IncludeSubfolders: false),
            new(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft",
                    "Internet Explorer",
                    "Quick Launch",
                    "User Pinned",
                    "TaskBar"
                ),
                IncludeSubfolders: false
            ),
        ];

    private static void NotifyShell() => SHChangeNotify(ShcneAssocChanged, ShcnfIdList, 0, 0);

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);

    internal readonly record struct ShortcutFolder(string Path, bool IncludeSubfolders);
}
