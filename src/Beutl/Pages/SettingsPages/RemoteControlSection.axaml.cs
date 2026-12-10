using Avalonia.Controls;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

public partial class RemoteControlSection : UserControl
{
    private IDisposable? _pendingSubscription;

    public RemoteControlSection()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _pendingSubscription?.Dispose();
        // A phone waiting for approval unfolds the row, so its Allow and Deny buttons are in view.
        _pendingSubscription = (DataContext as RemoteControlSectionViewModel)?.HasPending
            .Subscribe(pending =>
            {
                if (pending) Item.IsExpanded = true;
            });
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _pendingSubscription?.Dispose();
        _pendingSubscription = null;
    }
}
