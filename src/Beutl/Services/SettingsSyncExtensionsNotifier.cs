using Beutl.Api.Services.SettingsSync;
using Beutl.Services.StartupTasks;

namespace Beutl.Services;

// Says that other environments of the account use extensions this one does not have (#5195), once per set settings sync
// finds, and leads to the Library page, where they can be installed. Nothing is installed from here. A cycle can find
// a set at any time, such as at startup, so this listens for as long as the app runs.
internal sealed class SettingsSyncExtensionsNotifier : IDisposable
{
    private readonly SettingsSyncService _sync;
    private readonly INotificationService _notifications;
    private readonly Action _openLibrary;

    public SettingsSyncExtensionsNotifier(SettingsSyncService sync, INotificationService notifications)
        : this(sync, notifications, () => CheckForPackageUpdatesTask.OpenLibrary(notifications, checkUpdates: false))
    {
    }

    internal SettingsSyncExtensionsNotifier(
        SettingsSyncService sync, INotificationService notifications, Action openLibrary)
    {
        _sync = sync;
        _notifications = notifications;
        _openLibrary = openLibrary;
        _sync.PackagesSuggested += OnPackagesSuggested;
    }

    public void Dispose() => _sync.PackagesSuggested -= OnPackagesSuggested;

    // Raised on the thread the cycle runs on. The notification service shows on the UI thread by itself.
    private void OnPackagesSuggested(object? sender, IReadOnlyList<string> packages)
    {
        _notifications.ShowInformation(
            SettingsStrings.SettingsSync,
            string.Format(SettingsStrings.SettingsSync_ExtensionsOnOtherEnvironments, packages.Count),
            actions: [new(Strings.Open, _openLibrary)]);
    }
}
