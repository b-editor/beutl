using Avalonia;
using Avalonia.Controls;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

public sealed partial class ComponentsSettingsPage : UserControl
{
    private IDisposable? _notificationPause;
    private bool _isShown;

    public ComponentsSettingsPage()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isShown = true;
        UpdateNotificationPause();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isShown = false;
        UpdateNotificationPause();
        base.OnDetachedFromVisualTree(e);
    }

    // The settings window sets it once the page is in place.
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        UpdateNotificationPause();
    }

    // The window keeps the view model when the user goes on to another page, where no row says what happens.
    private void UpdateNotificationPause()
    {
        _notificationPause?.Dispose();
        _notificationPause = _isShown ? (DataContext as ComponentsSettingsPageViewModel)?.PauseNotifications() : null;
    }
}
