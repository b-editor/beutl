using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.ViewModels.ExtensionsPages;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ComputerExports;

// Installs the extensions that linked computers send, as their exports need them here. The user of this computer sees it as if
// they had installed them themselves.
internal static class ReceivedExtensions
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(ReceivedExtensions));

    // package is the file of the package, whatever its name is.
    public static async Task<RemoteComputerExportInstallResult> InstallAsync(
        BeutlApiApplication app, Task<bool> restrictedMode, INotificationService notifications, string package)
    {
        try
        {
            using CancellationTokenSource lifetime = app.CreateLifetimeLinkedTokenSource(default);
            using ExtensionInstallation installation = await ExtensionInstallation.BeginAsync(app, restrictedMode, lifetime.Token).ConfigureAwait(false);
            InstalledExtension extension = await installation.InstallAsync(release: null, package, url: null, lifetime.Token).ConfigureAwait(false);
            string name = PackageDisplayNames.Default.GetName(extension.Package.Id);
            if (!extension.IsLoaded) PackageNotifications.ScheduledInstallation(notifications, name);
            else if (!extension.WasThere) PackageNotifications.Installed(notifications, name);
            return new RemoteComputerExportInstallResult(
                extension.IsLoaded ? RemoteComputerExportInstallState.Installed : RemoteComputerExportInstallState.Restart);
        }
        catch (PackageVersionConflictException ex)
        {
            return new RemoteComputerExportInstallResult(RemoteComputerExportInstallState.OtherVersion, ex.Installed.Version.ToString());
        }
        catch (ExtensionObstacleException ex) when (ex.Obstacle is ExtensionObstacle.Sideload or ExtensionObstacle.PendingInstallation)
        {
            return new RemoteComputerExportInstallResult(ex.Obstacle == ExtensionObstacle.Sideload
                ? RemoteComputerExportInstallState.OtherVersion
                : RemoteComputerExportInstallState.Restart);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not install the extension that another computer has sent.");
            return new RemoteComputerExportInstallResult(ex is PackageTargetMismatchException or PackageApiMismatchException
                ? RemoteComputerExportInstallState.Outdated
                : RemoteComputerExportInstallState.Failed);
        }
    }
}
