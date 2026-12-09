namespace Beutl.Services;

// The app icon once the setting is resolved: Follow theme has become one of these.
internal enum AppIconVariant
{
    Dark,
    Light,
}

// One OS's place for the app icon outside Beutl's windows, such as the macOS Dock. AppIconService calls Apply when it
// starts and again whenever the resolved icon changes, never twice in a row with the same icon. It logs an exception
// and goes on, so a failure here never reaches the UI. Each later stage of #5454 adds one implementation to
// AppIconPlatformIntegrations.ForCurrentOS.
internal interface IAppIconPlatformIntegration
{
    // True to run on the UI thread, as AppKit calls must. False to run on a background thread, one call at a time and
    // in order, for file or COM work that would stall the UI.
    bool RunsOnUIThread { get; }

    void Apply(AppIconVariant icon);
}

internal static class AppIconPlatformIntegrations
{
    // The integrations of the OS Beutl runs on. Only the app asks for these: a test passes its own list, so the Dock
    // and the shortcuts of the machine that runs it stay as they are.
    public static IReadOnlyList<IAppIconPlatformIntegration> ForCurrentOS()
    {
        var integrations = new List<IAppIconPlatformIntegration>();
        if (OperatingSystem.IsMacOS())
        {
            integrations.Add(new MacOSAppIconIntegration());
            if (MacOSDockTileIntegration.IsInstalled)
                integrations.Add(new MacOSDockTileIntegration());
        }
        else if (OperatingSystem.IsWindows())
            integrations.Add(new WindowsAppIconIntegration());
        else if (OperatingSystem.IsLinux())
            integrations.Add(new LinuxAppIconIntegration());

        return integrations;
    }
}
