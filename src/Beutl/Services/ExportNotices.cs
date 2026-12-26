using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What the user is told of an export, whether an output profile or an agent ran it.
internal static class ExportNotices
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(ExportNotices));

    internal static void ShowCompleted(INotificationService notifications, string path)
    {
        try
        {
            string fileName = Path.GetFileName(path);
            notifications.ShowSuccess(
                Strings.Completed,
                string.Format(MessageStrings.ExportCompleted_File, fileName),
                expiration: TimeSpan.FromSeconds(5),
                actions: [new(Strings.OpenFolder, () => OpenContainingFolder(path))]
            );
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Failed to show completion notification.");
        }
    }

    private static void OpenContainingFolder(string filePath)
    {
        try
        {
            string? folder = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(folder))
                return;

            if (OperatingSystem.IsWindows())
            {
                if (File.Exists(filePath))
                {
                    var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
                    psi.ArgumentList.Add($"/select,{filePath}");
                    Process.Start(psi);
                }
                else
                {
                    Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo("open") { UseShellExecute = false };
                if (File.Exists(filePath))
                {
                    psi.ArgumentList.Add("-R");
                    psi.ArgumentList.Add(filePath);
                }
                else
                {
                    psi.ArgumentList.Add(folder);
                }
                Process.Start(psi);
            }
            else
            {
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Failed to open containing folder for {Path}", filePath);
        }
    }
}
