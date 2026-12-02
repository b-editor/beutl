using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

// What a settings row shows for settings sync (#5089): the "Per environment" badge, and the mark of a setting whose value
// differs between the environments, which opens the list of who uses which value.
internal sealed partial class SettingsSyncRowIndicator : UserControl
{
    private OptionsDisplayItem? _row;
    private IDisposable? _rowVisibility;

    public SettingsSyncRowIndicator()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _row = this.FindAncestorOfType<OptionsDisplayItem>();
        // The first value comes at once, which attaches a row that is shown.
        _rowVisibility = _row?.GetObservable(IsVisibleProperty).Subscribe(_ => UpdateAttachment());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _rowVisibility?.Dispose();
        _rowVisibility = null;
        _row = null;
        UpdateAttachment();
    }

    // A row takes part while its page shows it. A row its page hides, such as one for a feature this platform lacks, is
    // not a setting the page's scope selector acts on.
    private void UpdateAttachment()
    {
        if (DataContext is not SettingsSyncRowViewModel row)
            return;

        // The row's own visibility is what changes; what contains it is read as it is.
        if (_row is { IsVisible: true } && _row.GetVisualParent() is not { IsEffectivelyVisible: false })
            row.Attach();
        else
            row.Detach();
    }

    private async void OnUseDefaultClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsSyncRowViewModel row
            && sender is StyledElement { DataContext: SettingsSyncValueSection section })
        {
            // The mark can go away with the difference, and its flyout would stay open without it.
            Mark.Flyout?.Hide();
            await row.UseDefaultAsync(section);
        }
    }

    private async void OnSetEveryEnvironmentClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsSyncRowViewModel row
            && sender is StyledElement { DataContext: SettingsSyncValueGroup group })
        {
            Mark.Flyout?.Hide();
            await row.SetEveryEnvironmentAsync(group);
        }
    }
}
