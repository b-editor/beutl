using Beutl.Api.Services.SettingsSync;

namespace Beutl.Services;

// Says that a language settings sync brought from another environment applies after a restart. A cycle can change it at
// any time, such as at startup, so this listens for as long as the app runs rather than while the Account page is open.
internal sealed class SettingsSyncLanguageNotifier : IDisposable
{
    private readonly SettingsSyncService _sync;
    private readonly INotificationService _notifications;

    public SettingsSyncLanguageNotifier(SettingsSyncService sync, INotificationService notifications)
    {
        _sync = sync;
        _notifications = notifications;
        _sync.UICultureChangedBySync += OnUICultureChanged;
    }

    public void Dispose() => _sync.UICultureChangedBySync -= OnUICultureChanged;

    private void OnUICultureChanged(object? sender, CultureInfo culture)
    {
        // Back to the language the app is running in: nothing to restart for.
        if (culture.Equals(CultureInfo.CurrentUICulture))
            return;

        _notifications.ShowInformation(SettingsStrings.SettingsSync, SettingsStrings.SettingsSync_LanguageChanged);
    }
}
