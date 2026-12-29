using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

public sealed partial class PerformanceSettingsPage : UserControl
{
    public PerformanceSettingsPage()
    {
        InitializeComponent();
        // A single-line TextBox marks Enter handled, so observe it on the way down.
        ProxyStoreMaxTotalGiBBox.AddHandler(KeyDownEvent, OnProxyStoreMaxTotalGiBKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnProxyStoreMaxTotalGiBKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            SyncProxyStoreMaxTotalGiBText();
    }

    private void OnProxyStoreMaxTotalGiBLostFocus(object? sender, RoutedEventArgs e)
    {
        SyncProxyStoreMaxTotalGiBText();
    }

    private void SyncProxyStoreMaxTotalGiBText()
    {
        if (DataContext is not PerformanceSettingsPageViewModel viewModel)
            return;

        string formatted = viewModel.ProxyStoreMaxTotalGiB.Value.ToString(CultureInfo.CurrentCulture);
        ProxyStoreMaxTotalGiBBox.SetCurrentValue(TextBox.TextProperty, formatted);
    }
}
