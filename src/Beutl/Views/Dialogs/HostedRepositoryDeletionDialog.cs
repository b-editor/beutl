using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;

namespace Beutl.Views.Dialogs;

// Asks before a hosted repository is deleted, from the start screen or the project list, and shows the deletion's progress.
internal static class HostedRepositoryDeletionDialog
{
    public static async Task ShowAsync(TopLevel owner, string repositoryName, Func<Task> deleteAsync)
    {
        var ring = new FAProgressRing
        {
            Width = 20,
            Height = 20,
            IsActive = false,
        };
        var progress = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            IsVisible = false,
            Children =
            {
                ring,
                new TextBlock
                {
                    Text = Strings.HostedGit_DeletingRepository,
                    VerticalAlignment = VerticalAlignment.Center,
                },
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
                    new TextBlock
                    {
                        Text = MessageStrings.ConfirmDeleteHostedRepository,
                        TextWrapping = TextWrapping.Wrap,
                    },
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
