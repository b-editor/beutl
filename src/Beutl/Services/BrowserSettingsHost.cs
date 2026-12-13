using Avalonia.Controls;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Pages;
using Beutl.ViewModels;

namespace Beutl.Services;

internal sealed class BrowserSettingsHost(Func<SettingsDialogViewModel> createDialog) : IBrowserSettingsHost
{
    public async Task OpenBrowserSettingsAsync(Window owner)
        => await SettingsDialog.ShowAsync(owner, createDialog, static settings => settings.GoToBrowserSettingsPage());
}
