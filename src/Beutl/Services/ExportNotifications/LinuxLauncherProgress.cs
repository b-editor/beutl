using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Tmds.DBus.Protocol;

namespace Beutl.Services.ExportNotifications;

// Linux: a signal that KDE, Ubuntu's dock and others show as a bar on the icon of the app. Nobody answers it, so a desktop that does
// not know it shows nothing.
[SupportedOSPlatform("linux")]
[ExcludeFromCodeCoverage(Justification = "Needs a session bus with a desktop behind it.")]
internal sealed class LinuxLauncherProgress : IExportProgressDisplay
{
    private readonly ILogger _logger = Log.CreateLogger<LinuxLauncherProgress>();
    // The name of the desktop file that each package installs.
    private readonly string _application = "application://" + (File.Exists("/.flatpak-info") ? LinuxAppIconIntegration.FlatpakAppId : "beutl") + ".desktop";
    private Task<DBusConnection?>? _connection;
    private Task _last = Task.CompletedTask;

    public void Show(double ratio) => Send(ratio, isVisible: true);

    public void Clear() => Send(0, isVisible: false);

    // One after another, so that the last one tells how it is.
    private void Send(double ratio, bool isVisible)
    {
        _connection ??= ConnectAsync();
        _last = SendAsync(_last, ratio, isVisible);
    }

    private async Task SendAsync(Task before, double ratio, bool isVisible)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (await _connection!.ConfigureAwait(false) is not { } connection) return;

        try
        {
            connection.TrySendMessage(CreateMessage(connection, ratio, isVisible));
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "The desktop does not hear how far the exports are.");
        }
    }

    private async Task<DBusConnection?> ConnectAsync()
    {
        if (DBusAddress.Session is not { Length: > 0 } address) return null;

        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "The desktop does not hear how far the exports are.");
            connection.Dispose();
            return null;
        }
    }

    // https://wiki.ubuntu.com/Unity/LauncherAPI
    private MessageBuffer CreateMessage(DBusConnection connection, double ratio, bool isVisible)
    {
        using MessageWriter writer = connection.GetMessageWriter();
        writer.WriteSignalHeader(
            path: "/com/canonical/unity/launcherentry/1", @interface: "com.canonical.Unity.LauncherEntry", member: "Update", signature: "sa{sv}");
        writer.WriteString(_application);
        writer.WriteDictionary(new Dictionary<string, VariantValue> { ["progress"] = ratio, ["progress-visible"] = isVisible });
        return writer.CreateMessage();
    }
}
