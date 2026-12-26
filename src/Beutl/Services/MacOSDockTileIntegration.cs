using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Beutl.Services;

// macOS: keeps the chosen app icon in the Dock while Beutl is quit (#5457). The Dock draws a quit app's tile with the
// NSDockTilePlugIn that the app's Info.plist names, BeutlDockTile.docktileplugin (src/Beutl/native/BeutlDockTile).
// The plug-in runs in a process of the Dock's, so each apply writes the resolved icon to Beutl's preferences, where the
// plug-in reads it, and posts the notification the plug-in waits for. Follow theme reaches the plug-in already
// resolved, so if the system's appearance changes while Beutl is quit, the Dock keeps the icon of the last run.
// The Dock looks for the plug-in only when a tile is pinned (its dock-extra flag), so a tile pinned before Beutl had
// the plug-in shows the bundle's icon while Beutl is quit until the user pins it again.
[SupportedOSPlatform("macos")]
[ExcludeFromCodeCoverage(Justification = "CoreFoundation interop runs only on macOS; CI collects coverage on Linux.")]
internal sealed partial class MacOSDockTileIntegration : IAppIconPlatformIntegration
{
    // These must match BeutlDockTilePlugIn.swift. The domain is the bundle identifier (CFBundleIdentifier).
    private const string Domain = "net.beditor.beutl";
    private const string VariantKey = "AppIconVariant";
    private const string ChangedNotification = "net.beditor.beutl.AppIconChanged";

    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    // Only the app bundle that BundleApp makes carries the plug-in. A dev build leaves the preferences, and so the
    // tile of an installed Beutl, alone.
    public static bool IsInstalled =>
        Directory.Exists(Path.Combine(AppContext.BaseDirectory, "..", "PlugIns", "BeutlDockTile.docktileplugin"));

    // Preferences go through cfprefsd, so this stays off the UI thread.
    public bool RunsOnUIThread => false;

    public void Apply(AppIconVariant icon)
    {
        nint domain = 0,
            key = 0,
            value = 0,
            name = 0;
        try
        {
            domain = CreateString(Domain);
            key = CreateString(VariantKey);
            value = CreateString(icon == AppIconVariant.Light ? "light" : "dark");
            name = CreateString(ChangedNotification);

            CFPreferencesSetAppValue(key, value, domain);
            if (!CFPreferencesAppSynchronize(domain))
                throw new InvalidOperationException("macOS could not save the app icon for the Dock.");

            CFNotificationCenterPostNotification(CFNotificationCenterGetDistributedCenter(), name, 0, 0, true);
        }
        finally
        {
            Release(name);
            Release(value);
            Release(key);
            Release(domain);
        }
    }

    // A CFString that the caller releases.
    private static nint CreateString(string value)
    {
        nint result = CFStringCreateWithCharacters(0, value, value.Length);
        return result != 0 ? result : throw new InvalidOperationException("CoreFoundation could not create a string.");
    }

    // CFRelease crashes on null.
    private static void Release(nint cf)
    {
        if (cf != 0)
            CFRelease(cf);
    }

    [LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CFStringCreateWithCharacters(nint allocator, string characters, nint length);

    [LibraryImport(CoreFoundation)]
    private static partial void CFPreferencesSetAppValue(nint key, nint value, nint applicationId);

    [LibraryImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool CFPreferencesAppSynchronize(nint applicationId);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFNotificationCenterGetDistributedCenter();

    [LibraryImport(CoreFoundation)]
    private static partial void CFNotificationCenterPostNotification(
        nint center,
        nint name,
        nint obj,
        nint userInfo,
        [MarshalAs(UnmanagedType.U1)] bool deliverImmediately
    );

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint cf);
}
