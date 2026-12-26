using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Beutl.AgentToolkit.Installation;
using Beutl.Editor.Components;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Logging;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;

namespace Beutl.Pages.SettingsPages;

public sealed partial class AiAgentSettingsPage : UserControl
{
    private static readonly ILogger s_logger = Log.CreateLogger<AiAgentSettingsPage>();

    public AiAgentSettingsPage()
    {
        InitializeComponent();
    }

    private static readonly TimeSpan s_copiedFeedback = TimeSpan.FromSeconds(1.5);

    private async void ChooseProviderExecutable_Click(object? sender, RoutedEventArgs e)
    {
        if (
            sender is Control { DataContext: AgentProviderRow { ExecutablePath: { } executablePath } }
            && DataContext is AiAgentSettingsPageViewModel vm
            && await PickExecutableAsync() is { } path
            && DataContext == vm
        )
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

        var files = await storage.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = SettingsStrings.AiAgents_RuntimeSelectExecutable,
                AllowMultiple = false,
            }
        );
        using var ownership = SharedFilePickerOptions.OwnStorageFiles(files);
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    private void RemoveRuntimeProvider_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AgentProviderRow row } && DataContext is AiAgentSettingsPageViewModel vm)
            vm.RuntimeSettings.RemoveProvider(row.Id);
    }

    private void EditRuntimeProvider_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AgentProviderRow row } && DataContext is AiAgentSettingsPageViewModel vm)
            vm.RuntimeSettings.EditProvider(row);
    }

    private void SaveRuntimeProvider_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AgentProviderRow row } && DataContext is AiAgentSettingsPageViewModel vm)
            vm.RuntimeSettings.SaveProvider(row);
    }

    private void CancelRuntimeProviderEdit_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AgentProviderRow row })
            row.EndEdit();
    }

    private void AddProviderPreset_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentProviderRow row } && DataContext is AiAgentSettingsPageViewModel vm)
            vm.RuntimeSettings.AddProviderPreset(row.Id);
    }

    // Copies the button's Tag, the text it stands in.
    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        if (
            sender is Button { Tag: string { Length: > 0 } text } button
            && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard
        )
        {
            await clipboard.SetTextAsync(text);
            // The button answers in place, so a copy that worked needs no other message.
            if (button.Content is FluentIcon icon)
            {
                icon.Icon = Icon.Checkmark;
                DispatcherTimer.RunOnce(() => icon.Icon = Icon.Copy, s_copiedFeedback);
            }
        }
    }

    private void OnDefaultModelPickerOpening(object? sender, EventArgs e) => DefaultModelPicker.Resize(500, 380);

    private async void OnDefaultModelPickerOpened(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (DefaultModel.Flyout?.IsOpen == true)
                    DefaultModelPicker.FocusSearch();
            },
            DispatcherPriority.Input
        );
        if (DataContext is AiAgentSettingsPageViewModel vm)
            await vm.RuntimeSettings.DefaultModel.OpenAsync();
    }

    private async void UpdateExternalAgent_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ExternalAgentRow row } && DataContext is AiAgentSettingsPageViewModel vm)
            await vm.UpdateAsync(row);
    }

    private async void UpdateAllExternalAgents_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AiAgentSettingsPageViewModel vm)
            await vm.UpdateAllAsync();
    }

    private async void UninstallExternalAgent_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ExternalAgentRow row } && DataContext is AiAgentSettingsPageViewModel vm)
            await vm.UninstallAsync(row, destinations => ConfirmUninstallAsync(row.Name, destinations));
    }

    private async void RelocateExternalAgent_Click(object? sender, RoutedEventArgs e)
    {
        if (
            sender is Control { DataContext: ExternalAgentRow row }
            && await PickFolderAsync(SettingsStrings.AiAgents_SelectProjectFolder) is { } folder
            && DataContext is AiAgentSettingsPageViewModel vm
        )
        {
            await vm.RelocateAsync(row, folder);
        }
    }

    private async void ForgetExternalAgent_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ExternalAgentRow row } && DataContext is AiAgentSettingsPageViewModel vm)
            await vm.ForgetAsync(row);
    }

    private async void OpenExternalAgentFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ExternalAgentRow row } && row.FindPlace() is { } place)
        {
            await FileManagerLauncher.RevealAsync(
                Beutl.Controls.ControlNotifications.GetOrDefault(this),
                place.Path,
                place.IsDirectory,
                FileManagerLauncher.LaunchAsync,
                s_logger
            );
        }
    }

    private async Task<AgentToolkitDestinations?> ConfirmUninstallAsync(
        string agent,
        AgentToolkitDestinations destinations
    )
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(
            new TextBlock { Text = SettingsStrings.AiAgents_ConfirmUninstall, TextWrapping = TextWrapping.Wrap }
        );
        var dialog = new FAContentDialog
        {
            Title = $"{ExtensionsStrings.Uninstall}: {agent}",
            Content = panel,
            PrimaryButtonText = ExtensionsStrings.Uninstall,
            CloseButtonText = Strings.Cancel,
        };
        var choices = new List<CheckBox>();
        CheckBox? AddChoice(string title, string? path)
        {
            if (path is null)
                return null;

            var check = new CheckBox
            {
                IsChecked = true,
                Content = new TextBlock
                {
                    Text = title + Environment.NewLine + HomePathDisplay.Shorten(path),
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            check.IsCheckedChanged += (_, _) => dialog.IsPrimaryButtonEnabled = choices.Any(c => c.IsChecked == true);
            choices.Add(check);
            panel.Children.Add(check);
            return check;
        }

        CheckBox? skills = AddChoice(SettingsStrings.AiAgents_Skills, destinations.Skills);
        CheckBox? agents = AddChoice(SettingsStrings.AiAgents_Subagents, destinations.Subagents);
        CheckBox? mcp = AddChoice(SettingsStrings.AiAgents_Mcp, destinations.Mcp);
        if (destinations.Shared.Count > 0)
        {
            panel.Children.Add(
                new TextBlock
                {
                    Text = string.Format(
                        SettingsStrings.AiAgents_ExternalUninstallShared,
                        string.Join(Environment.NewLine, destinations.Shared.Select(HomePathDisplay.Shorten))
                    ),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        }

        if (await dialog.ShowForViewAsync(this) != FAContentDialogResult.Primary)
            return null;

        return destinations with
        {
            Skills = skills?.IsChecked == true ? destinations.Skills : null,
            Subagents = agents?.IsChecked == true ? destinations.Subagents : null,
            Mcp = mcp?.IsChecked == true ? destinations.Mcp : null,
        };
    }

    private async void BrowseProjectRoot_Click(object? sender, RoutedEventArgs e)
    {
        if (
            await PickFolderAsync(SettingsStrings.AiAgents_SelectProjectFolder) is { } folder
            && DataContext is AiAgentSettingsPageViewModel vm
        )
        {
            vm.ProjectRoot.Value = folder;
        }
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return null;
        }

        IReadOnlyList<IStorageFolder> folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = title, AllowMultiple = false }
        );

        return folders.Count > 0 && folders[0].Path.LocalPath is { Length: > 0 } path ? path : null;
    }
}
