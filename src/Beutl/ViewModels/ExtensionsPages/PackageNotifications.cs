using Beutl.Services;

namespace Beutl.ViewModels.ExtensionsPages;

// The notifications the package views show when an operation finishes or is deferred to the next launch. They name
// the package as PackageDisplayNames does, not by its ID.
internal static class PackageNotifications
{
    public static void Installed(INotificationService notifications, string displayName)
    {
        notifications.ShowInformation(
            title: ExtensionsStrings.PackageInstaller,
            message: string.Format(ExtensionsStrings.PackageInstaller_Installed, displayName)
        );
    }

    public static void ScheduledInstallation(INotificationService notifications, string displayName)
    {
        notifications.ShowInformation(
            title: ExtensionsStrings.PackageInstaller,
            message: string.Format(ExtensionsStrings.PackageInstaller_ScheduledInstallation, displayName)
        );
    }

    public static void Updated(INotificationService notifications, string displayName)
    {
        notifications.ShowInformation(
            title: ExtensionsStrings.PackageInstaller,
            message: string.Format(ExtensionsStrings.PackageInstaller_Updated, displayName)
        );
    }

    public static void ScheduledUpdate(INotificationService notifications, string displayName)
    {
        notifications.ShowInformation(
            title: ExtensionsStrings.PackageInstaller,
            message: string.Format(ExtensionsStrings.PackageInstaller_ScheduledUpdate, displayName)
        );
    }

    public static void Uninstalled(INotificationService notifications, string displayName)
    {
        notifications.ShowInformation(
            title: ExtensionsStrings.PackageInstaller,
            message: string.Format(ExtensionsStrings.PackageInstaller_Uninstalled, displayName)
        );
    }

    public static void ScheduledUninstallation(INotificationService notifications, string displayName)
    {
        notifications.ShowInformation(
            title: ExtensionsStrings.PackageInstaller,
            message: string.Format(ExtensionsStrings.PackageInstaller_ScheduledUninstallation, displayName)
        );
    }
}
