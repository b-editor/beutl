using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Logging;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Pages.SettingsPages;

public sealed partial class EditorSettingsPage : UserControl
{
    private static readonly ILogger s_logger = Log.CreateLogger<EditorSettingsPage>();
    private EditorSettingsPageViewModel? _hostedMediaFoldersFor;
    private WindowBase? _window;

    public EditorSettingsPage()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LoadHostedMediaFoldersIfNeeded();
        // The settings of the system, where the notifications are turned on, are another app.
        _window = TopLevel.GetTopLevel(this) as WindowBase;
        if (_window is not null) _window.Activated += OnWindowActivated;
        UpdateNotifications();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _hostedMediaFoldersFor = null;
        if (_window is not null) _window.Activated -= OnWindowActivated;
        _window = null;
    }

    private void OnWindowActivated(object? sender, EventArgs e) => UpdateNotifications();

    private void UpdateNotifications() => (DataContext as EditorSettingsPageViewModel)?.UpdateNotifications();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _hostedMediaFoldersFor = null;
        LoadHostedMediaFoldersIfNeeded();
        // A page that is opened for the first time is in the window before it has this.
        if (_window is not null) UpdateNotifications();
    }

    private void LoadHostedMediaFoldersIfNeeded()
    {
        if (TopLevel.GetTopLevel(this) is null)
            return;
        if (DataContext is not EditorSettingsPageViewModel vm)
            return;
        if (ReferenceEquals(_hostedMediaFoldersFor, vm))
            return;

        _hostedMediaFoldersFor = vm;
        vm.LoadHostedMediaFolders();
    }

    private async void BrowseDefaultProjectDirectory_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not EditorSettingsPageViewModel vm)
            return;

        if (await PickFolderAsync(SettingsStrings.DefaultProjectDirectory, vm.DefaultProjectDirectory.Value) is { } path
            && DataContext == vm)
        {
            vm.DefaultProjectDirectory.Value = path;
        }
    }

    private async void AddSharedMediaFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not EditorSettingsPageViewModel vm)
            return;

        if (await PickFolderAsync(SettingsStrings.SharedMediaFolder_ChooseFolder) is { } path)
            vm.AddSharedMediaFolder(path);
    }

    private async void ChangeSharedMediaFolderLocation_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: SharedMediaFolderRowViewModel row }
            || DataContext is not EditorSettingsPageViewModel vm)
            return;

        if (await PickFolderAsync(SettingsStrings.SharedMediaFolder_ChooseFolder) is { } path && DataContext == vm)
            vm.SetSharedMediaFolderLocation(row.Name, path);
    }

    private async void OpenSharedMediaFolderInFileManager_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: SharedMediaFolderRowViewModel row })
        {
            await FileManagerLauncher.RevealAsync(
                Beutl.Controls.ControlNotifications.GetOrDefault(this),
                row.Location,
                isDirectory: true,
                FileManagerLauncher.LaunchAsync,
                s_logger);
        }
    }

    private void RemoveSharedMediaFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: SharedMediaFolderRowViewModel row }
            && DataContext is EditorSettingsPageViewModel vm)
        {
            vm.RemoveSharedMediaFolder(row.Name);
        }
    }

    private async void PublishSharedMediaFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: SharedMediaFolderRowViewModel row }
            && DataContext is EditorSettingsPageViewModel vm)
        {
            await vm.PublishSharedMediaFolderAsync(row);
        }
    }

    private void SharedMediaDownloadFlyout_Opening(object? sender, EventArgs e)
    {
        if (sender is not FAMenuFlyout { Target.DataContext: SharedMediaRowViewModel row } menu
            || DataContext is not EditorSettingsPageViewModel vm)
        {
            return;
        }

        SharedMediaDownloadMenu.Fill(
            menu,
            vm.GetDownloadDestinations(row),
            destination => _ = vm.DownloadAsync(row, destination),
            () => _ = ChooseDownloadDestinationAsync(vm, row));
    }

    private async Task ChooseDownloadDestinationAsync(EditorSettingsPageViewModel vm, SharedMediaRowViewModel row)
    {
        string title = string.Format(Strings.SharedMediaFolder_ChooseDownloadParent, row.Name);
        string? picked;
        try
        {
            picked = await PickFolderAsync(title, vm.DownloadDefaultRoot);
        }
        catch (Exception ex)
        {
            // Started from a menu item without waiting, so nothing else would see the failure.
            s_logger.LogWarning(ex, "Could not open the folder picker for shared media folder {Name}.", row.Name);
            return;
        }

        if (picked is null || DataContext != vm)
            return;

        string destination;
        try
        {
            destination = await vm.ResolvePickedDestinationAsync(row, picked, CancellationToken.None);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not resolve the download destination for shared media folder {Name}.", row.Name);
            return;
        }

        if (DataContext != vm)
            return;
        await vm.DownloadAsync(row, destination);
    }

    private void CancelSharedMediaDownload_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SharedMediaRowViewModel row }
            && DataContext is EditorSettingsPageViewModel vm)
        {
            vm.CancelDownload(row);
        }
    }

    private void RetryHostedMediaFolders_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EditorSettingsPageViewModel vm)
            vm.LoadHostedMediaFolders();
    }

    private async Task<string?> PickFolderAsync(string title, string? suggestedStartLocation = null)
    {
        // Looked for off the UI thread: a network drive that does not answer would freeze the window for seconds.
        bool startExists = !string.IsNullOrEmpty(suggestedStartLocation)
                           && await Task.Run(() => Directory.Exists(suggestedStartLocation));
        // Asked for after the wait, in which the window can have been closed.
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return null;

        IStorageFolder? start = startExists
            ? await storage.TryGetFolderFromPathAsync(suggestedStartLocation!)
            : null;

        return await FolderPicker.PickAsync(storage, title, start);
    }
}
