using Avalonia.Controls;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Helpers;
using Beutl.Pages;
using Beutl.ViewModels;

namespace Beutl.Services;

internal sealed class BrowserSettingsHost(Func<SettingsDialogViewModel> createDialog) : IBrowserSettingsHost
{
    public async Task OpenBrowserSettingsAsync(Window owner)
    {
        if (SettingsDialog.TryShowCurrent(static settings => settings.GoToBrowserSettingsPage()))
            return;

        using var vm = createDialog();
        var dialog = new SettingsDialog { DataContext = vm };
        HostServices.CopyFrom(dialog, owner);
        vm.GoToBrowserSettingsPage();
        await dialog.ShowDialog(owner);
    }
}
