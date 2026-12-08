using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using FluentAvalonia.UI.Controls;

namespace Beutl.Views.Dialogs;

// Asks the user, in the window of an editor, whether an agent may publish a release to the Beutl Store with their account,
// and sends it while the question stays open (b-editor/beutl#5388).
internal static class ExtensionPublishDialog
{
    // True once the release was sent, and false when the user declined or no window could ask. Throws what sending threw.
    public static async Task<bool> ShowAsync(IEditorWindowHost host, PackageToPublish package, string account,
        Func<Task> publishAsync, CancellationToken cancellationToken)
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
                new TextBlock { Text = ExtensionsStrings.Publish_Publishing, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        var dialog = new FAContentDialog
        {
            Title = ExtensionsStrings.Publish_Title,
            Content = new StackPanel
            {
                Spacing = 16,
                MaxWidth = 480,
                Children =
                {
                    new TextBlock
                    {
                        Text = string.Format(ExtensionsStrings.Publish_Message, account),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    CreateDetails(package),
                    progress,
                },
            },
            PrimaryButtonText = ExtensionsStrings.Publish_Publish,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Close,
        };

        Task? publishing = null;
        dialog.PrimaryButtonClick += (_, args) => publishing = PublishWithProgressAsync(args);
        using (dialog.HideWhenCanceled(cancellationToken))
        {
            await dialog.ShowForAsync(host);
        }

        if (publishing is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        await publishing;
        return true;

        async Task PublishWithProgressAsync(FAContentDialogButtonClickEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                dialog.IsEnabled = false;
                progress.IsVisible = true;
                ring.IsActive = true;
                await publishAsync();
            }
            finally
            {
                deferral.Complete();
            }
        }
    }

    private static Grid CreateDetails(PackageToPublish package)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 16, RowSpacing = 8 };
        Add(ExtensionsStrings.Package_Id, package.Id);
        Add(ExtensionsStrings.Publish_Version, package.Version);
        Add(ExtensionsStrings.Publish_ReleaseTitle, package.Title);
        Add(ExtensionsStrings.Release_TargetVersion, package.TargetVersion);
        Add(ExtensionsStrings.Publish_ReleaseNotes, package.ReleaseNotes);
        return grid;

        void Add(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var name = new TextBlock { Text = label, Opacity = 0.7 };
            // Release notes can be long, so they scroll instead of pushing the buttons out of the window.
            var shown = new ScrollViewer
            {
                Content = new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap },
                MaxHeight = 160,
            };
            Grid.SetRow(name, row);
            Grid.SetRow(shown, row);
            Grid.SetColumn(shown, 1);
            grid.Children.Add(name);
            grid.Children.Add(shown);
        }
    }
}
