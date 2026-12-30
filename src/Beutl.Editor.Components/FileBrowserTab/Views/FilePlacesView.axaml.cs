using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// The favorites, the shared media folders and the locations of this device: a page of the narrow tab, and a part of the
// column beside the files of the wide one.
internal sealed partial class FilePlacesView : UserControl
{
    public static FuncValueConverter<bool, string> GetFolderTip { get; } = new(
        canDownload => canDownload ? SettingsStrings.SharedMediaFolder_Download : SettingsStrings.SharedMediaFolder_ChooseFolder);

    public FilePlacesView() => InitializeComponent();

    // Whether it is in the column, where it has the names alone.
    [GeneratedStyledProperty]
    public partial bool IsCompact { get; set; }

    // For tests.
    internal FAMenuFlyout? OpenedMenu { get; private set; }

    private FileBrowserTabViewModel? Browser => DataContext as FileBrowserTabViewModel;

    private async void OnChooseFolderClick(object? sender, RoutedEventArgs e)
    {
        if (Browser is { } browser)
            await ChooseFolderAsync(this, browser);
    }

    internal static async Task ChooseFolderAsync(Control owner, FileBrowserTabViewModel browser)
    {
        if (TopLevel.GetTopLevel(owner)?.StorageProvider is { } storage
            && await FolderPicker.PickAsync(storage, Strings.OpenFolder) is { } path)
        {
            browser.RootPath.Value = path;
        }
    }

    // Asks where to put a folder that can be downloaded, and where the folder is otherwise.
    private async void OnGetFolderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MissingSharedFolderViewModel folder } button || Browser is not { } browser) return;

        try
        {
            if (folder.CanDownload)
            {
                var menu = new FAMenuFlyout();
                SharedMediaDownloadMenu.Fill(
                    menu,
                    browser.SharedFolderHost?.GetDownloadDestinations(folder.Name) ?? [],
                    destination => _ = browser.DownloadSharedFolderAsync(folder, destination),
                    () => _ = DownloadElsewhereAsync(browser, folder));
                menu.Items.Insert(0, new FAMenuFlyoutItem { Text = folder.RemoteText, IsEnabled = false });
                OpenedMenu = menu;
                menu.ShowAt(button);
            }
            else if (TopLevel.GetTopLevel(this)?.StorageProvider is { } storage
                && await FolderPicker.PickAsync(storage, SettingsStrings.SharedMediaFolder_ChooseFolder) is { } path)
            {
                browser.SetSharedFolderLocation(folder, path);
            }
        }
        catch (Exception ex)
        {
            await ex.Handle(browser.EditorContext.GetRequiredService<INotificationService>());
        }
    }

    private async Task DownloadElsewhereAsync(FileBrowserTabViewModel browser, MissingSharedFolderViewModel folder)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || browser.SharedFolderHost is not { } host
                || folder.Remote is not { } remote)
            {
                return;
            }

            IStorageFolder? start = Directory.Exists(host.Current.DefaultRoot)
                ? await storage.TryGetFolderFromPathAsync(host.Current.DefaultRoot)
                : null;
            if (await FolderPicker.PickAsync(
                    storage, string.Format(Strings.SharedMediaFolder_ChooseDownloadParent, folder.Name), start) is { } picked)
            {
                await browser.DownloadSharedFolderAsync(
                    folder, await host.ResolvePickedDestinationAsync(folder.Name, remote, picked, CancellationToken.None));
            }
        }
        catch (Exception ex)
        {
            await ex.Handle(browser.EditorContext.GetRequiredService<INotificationService>());
        }
    }

    private void OnCancelDownloadClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MissingSharedFolderViewModel folder })
            folder.Download.Value?.Cancel();
    }
}
