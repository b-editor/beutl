using System.Diagnostics;
using Beutl.Logging;
using Beutl.Services;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.Helpers;

// macOS can deny access to removable and network volumes without showing its consent prompt
// (macOS 27.2 does), so point the user at Full Disk Access instead of only saying that the
// file could not be read or written.
internal static class MacFileAccessPermission
{
    private const string FullDiskAccessSettingsUrl =
        "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?Privacy_AllFiles";

    private static readonly ILogger s_logger = Log.CreateLogger(typeof(MacFileAccessPermission));

    internal static bool IsDenied(Exception exception)
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        if (ExceptionHelpers.Find<UnauthorizedAccessException>(exception) is not null)
            return true;

        IOException? io = ExceptionHelpers.Find<IOException>(exception);
        return io is not null && IsPermissionError(io);
    }

    // Returns false for failures that are not a macOS file-access denial, so the caller can
    // show its own message.
    internal static bool TryShow(INotificationService notifications, Exception exception)
    {
        if (!IsDenied(exception))
            return false;

        notifications.ShowError(
            MessageStrings.FileAccessDenied,
            MessageStrings.FileAccessDeniedMac,
            expiration: TimeSpan.FromSeconds(15),
            actions: [new NotificationAction(Strings.OpenFullDiskAccessSettings, OpenSettings)]);
        return true;
    }

    private static bool IsPermissionError(IOException exception)
    {
        // Most file APIs surface EPERM as UnauthorizedAccessException. A few keep it as an
        // IOException, so also recognize the errno in the HRESULT and the system message.
        int errno = exception.HResult & 0xFFFF;
        return errno is 1 or 13
               || exception.Message.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase)
               || exception.Message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase);
    }

    private static void OpenSettings()
    {
        try
        {
            using Process? _ = Process.Start(
                new ProcessStartInfo(FullDiskAccessSettingsUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Failed to open the Full Disk Access settings.");
        }
    }
}
