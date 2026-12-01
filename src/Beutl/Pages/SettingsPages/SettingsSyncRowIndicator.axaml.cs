using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

// What a settings row shows for settings sync (#5089): the "Per environment" badge, and the mark of a setting whose value
// differs between the environments, which opens the list of who uses which value.
internal sealed partial class SettingsSyncRowIndicator : UserControl
{
    public SettingsSyncRowIndicator()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        (DataContext as SettingsSyncRowViewModel)?.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        (DataContext as SettingsSyncRowViewModel)?.Detach();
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
