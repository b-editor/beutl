using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Services;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Views;

public partial class EditorHostFallback
{
    private bool IsShowingProjects => _projectsAttached && IsVisible;

    private async void DeleteHostedRepository_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is FAMenuFlyoutItem { DataContext: RecentProjectItem item }
            && _feed is { } feed
            && TopLevel.GetTopLevel(this) is { } owner)
        {
            await feed.DeleteHostedRepositoryAsync(owner, item, Notifications);
        }
    }

    internal static async Task ShowHostedRepositoryDeletionDialogAsync(
        TopLevel owner, string repositoryName, Func<Task> deleteAsync)
    {
        var ring = new FAProgressRing { Width = 20, Height = 20, IsActive = false };
        var progress = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            IsVisible = false,
            Children =
            {
                ring,
                new TextBlock { Text = Strings.HostedGit_DeletingRepository, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        var dialog = new FAContentDialog
        {
            Title = Strings.HostedGit_DeleteRepository,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new SelectableTextBlock
                    {
                        Text = repositoryName,
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new TextBlock { Text = MessageStrings.ConfirmDeleteHostedRepository, TextWrapping = TextWrapping.Wrap },
                    progress,
                },
            },
            PrimaryButtonText = Strings.Delete,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Close,
        };

        Task? deletion = null;
        dialog.PrimaryButtonClick += (_, args) => deletion = DeleteWithProgressAsync(args);
        await dialog.ShowAsync(owner);
        if (deletion is not null)
            await deletion;

        async Task DeleteWithProgressAsync(FAContentDialogButtonClickEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                dialog.IsEnabled = false;
                progress.IsVisible = true;
                ring.IsActive = true;
                await deleteAsync();
            }
            finally
            {
                deferral.Complete();
            }
        }
    }
}
