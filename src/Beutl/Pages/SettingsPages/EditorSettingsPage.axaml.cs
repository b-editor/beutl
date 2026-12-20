using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Api.Clients;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Language;
using Beutl.Logging;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Pages.SettingsPages;

public sealed partial class EditorSettingsPage : UserControl
{
    private static readonly ILogger s_logger = Log.CreateLogger<EditorSettingsPage>();
    private int _cloneMenuVersion;

    public EditorSettingsPage()
    {
        InitializeComponent();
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

    private async void CloneSharedMediaFolderFlyout_Opening(object? sender, EventArgs e)
    {
        if (sender is not FAMenuFlyout menu || DataContext is not EditorSettingsPageViewModel vm)
            return;

        int version = ++_cloneMenuVersion;
        menu.Items.Clear();
        menu.Items.Add(DisabledItem(SettingsStrings.SharedMediaFolder_Loading));

        HostedMediaFolderListResult result = await vm.LoadHostedMediaFoldersAsync(CancellationToken.None);
        if (version != _cloneMenuVersion || DataContext != vm)
            return;

        menu.Items.Clear();
        switch (result)
        {
            case HostedMediaFolderListResult.SignedOut:
                menu.Items.Add(DisabledItem(SettingsStrings.SharedMediaFolder_CloneSignIn));
                break;
            case HostedMediaFolderListResult.Failed failed:
                menu.Items.Add(DisabledItem(failed.Message));
                break;
            case HostedMediaFolderListResult.Loaded { Candidates.Count: 0 }:
                menu.Items.Add(DisabledItem(SettingsStrings.SharedMediaFolder_NoHostedFolders));
                break;
            case HostedMediaFolderListResult.Loaded loaded:
                foreach (GitRepositorySummary repository in loaded.Candidates)
                {
                    var item = new FAMenuFlyoutItem
                    {
                        Text = repository.Name,
                        Tag = repository,
                    };
                    item.Click += CloneSharedMediaFolder_Click;
                    menu.Items.Add(item);
                }
                break;
        }
    }

    private async void CloneSharedMediaFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: GitRepositorySummary repository }
            && DataContext is EditorSettingsPageViewModel vm)
        {
            await vm.CloneHostedMediaFolderAsync(repository);
        }
    }

    private static FAMenuFlyoutItem DisabledItem(string text)
        => new() { Text = text, IsEnabled = false };

    private async Task<string?> PickFolderAsync(string title)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return null;

        IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
            });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
