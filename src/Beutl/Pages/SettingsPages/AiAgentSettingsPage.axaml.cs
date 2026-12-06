using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Beutl.Editor.Components;
using Beutl.Language;
using Beutl.ViewModels.SettingsPages;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Pages.SettingsPages;

public sealed partial class AiAgentSettingsPage : UserControl
{
    public AiAgentSettingsPage()
    {
        InitializeComponent();
    }

    private static readonly TimeSpan s_copiedFeedback = TimeSpan.FromSeconds(1.5);

    private async void ChooseProviderExecutable_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AgentProviderRow { ExecutablePath: { } executablePath } }
            && DataContext is AiAgentSettingsPageViewModel vm
            && await PickExecutableAsync() is { } path
            && DataContext == vm)
        {
            executablePath.Value = path;
        }
    }

    private void ResetProviderExecutable_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AgentProviderRow { ExecutablePath: { } executablePath } })
            executablePath.Value = "";
    }

    private async Task<string?> PickExecutableAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage)
            return null;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = SettingsStrings.AiAgents_RuntimeSelectExecutable,
            AllowMultiple = false,
        });
        using var ownership = SharedFilePickerOptions.OwnStorageFiles(files);
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    private void RemoveRuntimeProvider_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AgentProviderRow row } && DataContext is AiAgentSettingsPageViewModel vm)
            vm.RuntimeSettings.RemoveProvider(row.Id);
    }

    private void AddProviderPreset_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentProviderRow row } && DataContext is AiAgentSettingsPageViewModel vm)
            vm.RuntimeSettings.AddProviderPreset(row.Id);
    }

    private async void CopyProviderInstallCommand_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentProviderRow { InstallCommand: { Length: > 0 } command } } button
            && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(command);
            // The button answers in place, so a copy that worked needs no other message.
            if (button.Content is FluentIcon icon)
            {
                icon.Icon = Icon.Checkmark;
                DispatcherTimer.RunOnce(() => icon.Icon = Icon.Copy, s_copiedFeedback);
            }
        }
    }

    private async void BrowseProjectRoot_Click(object? sender, RoutedEventArgs e)
    {
        await PickFolderAsync(SettingsStrings.AiAgents_SelectProjectFolder, path =>
        {
            if (DataContext is AiAgentSettingsPageViewModel vm)
            {
                vm.ProjectRoot.Value = path;
            }
        });
    }

    private async Task PickFolderAsync(string title, Action<string> setPath)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return;
        }

        IReadOnlyList<IStorageFolder> folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
            });

        if (folders.Count > 0
            && folders[0].Path.LocalPath is { Length: > 0 } path)
        {
            setPath(path);
        }
    }
}
