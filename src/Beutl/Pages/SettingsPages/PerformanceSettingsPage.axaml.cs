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
        // An open context menu takes the focus and gives it back when it closes, so the box is not left yet. All text
        // boxes share that menu, and setting the text would close it, also when another box opened it.
        if (ProxyStoreMaxTotalGiBBox.ContextFlyout is { IsOpen: true })
            return;

        SyncProxyStoreMaxTotalGiBText();
    }

    private void SyncProxyStoreMaxTotalGiBText()
    {
        if (DataContext is not PerformanceSettingsPageViewModel viewModel)
            return;

        // The setting holds whole bytes, so a typed 12.3 reads back as 12.299999999813735. A text that still says the
        // bytes held stays as typed. It is parsed as the binding parses it.
        const double BytesPerGiB = 1024d * 1024d * 1024d;
        double held = viewModel.ProxyStoreMaxTotalGiB.Value;
        if (double.TryParse(ProxyStoreMaxTotalGiBBox.Text?.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture,
                out double typed)
            && Math.Round(typed * BytesPerGiB) == held * BytesPerGiB)
        {
            return;
        }

        ProxyStoreMaxTotalGiBBox.SetCurrentValue(TextBox.TextProperty, held.ToString(CultureInfo.CurrentCulture));
    }
}
