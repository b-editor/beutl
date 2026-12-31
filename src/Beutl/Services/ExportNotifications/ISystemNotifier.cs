using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ExportNotifications;

// A notification of the operating system. One with the Id of another takes its place. Picture is a file that belongs to the
// notification from then on. A click on Button brings Beutl to the front only with ButtonNeedsBeutl.
internal sealed record SystemNotification(
    string Id, string Title, string Body, string? Button = null, bool ButtonNeedsBeutl = false, string? Picture = null);

internal readonly record struct SystemNotificationClick(string Id, bool IsButton);

// The notifications of one operating system. Everything can be called from any thread.
internal interface ISystemNotifier
{
    // Raised on any thread.
    event Action<SystemNotificationClick>? Clicked;

    // Has the system ask the user for the permission, where it does and has not done so yet.
    Task PrepareAsync();

    // Whether the user, or whoever runs the computer, has turned the notifications of Beutl off.
    Task<bool> IsTurnedOffAsync();

    Task ShowAsync(SystemNotification notification);

    // Opens the page of the system's settings where they are turned on.
    void OpenSettings();
}

internal static class SystemNotifiers
{
    // Null where Beutl cannot show any, as macOS allows them to app bundles only.
    public static ISystemNotifier? ForCurrentOS()
    {
        try
        {
            if (OperatingSystem.IsMacOS()) return MacOSNotifier.TryCreate();
            if (OperatingSystem.IsWindows()) return new WindowsNotifier();
            if (OperatingSystem.IsLinux()) return new LinuxNotifier();
        }
        catch (Exception ex)
        {
            Log.CreateLogger(typeof(SystemNotifiers)).LogWarning(ex, "The notifications of the system cannot be used.");
        }

        return null;
    }
}
