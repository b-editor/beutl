using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Beutl.Language;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;

namespace Beutl.Pages.SettingsPages;

public sealed partial class PerformanceSettingsPage : UserControl
{
    public PerformanceSettingsPage()
    {
        InitializeComponent();
        // A single-line TextBox marks Enter handled, so observe it on the way down.
        ProxyStoreMaxTotalGiBBox.AddHandler(KeyDownEvent, OnProxyStoreMaxTotalGiBKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        // The dialog gives the page its view model after it navigated to it. A drag can have given more files since the last time.
        if (DataContext is PerformanceSettingsPageViewModel viewModel)
            _ = viewModel.GivenCloudFiles.RefreshAsync();
    }

    private async void OnDeleteGivenCloudFilesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PerformanceSettingsPageViewModel { GivenCloudFiles: var files })
            return;

        var dialog = new FAContentDialog
        {
            Title = SettingsStrings.GivenCloudFiles_DeleteTitle,
            Content = new TextBlock { Text = files.DeletionMessage, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Strings.Delete,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Close,
        };
        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) == FAContentDialogResult.Primary)
            await files.DeleteAsync();
    }

    private void OnThreadCountLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is ComboBox { Tag: CodecSettingsViewModel codec })
            codec.ShowThreadCount();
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
