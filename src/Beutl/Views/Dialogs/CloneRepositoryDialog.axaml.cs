using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.Components.VersionControl;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.ViewModels.Dialogs;

namespace Beutl.Views.Dialogs;

internal sealed partial class CloneRepositoryDialog : OperationDialog
{
    public CloneRepositoryDialog()
    {
        InitializeComponent();
    }

    private async void PickFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CloneRepositoryDialogViewModel vm && await LocationPicker.PickFolderAsync(this) is { } path)
            vm.ParentFolder.Value = path;
    }

    private async void DownloadGit_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is { } owner)
            await owner.Launcher.LaunchUriAsync(GitAvailabilityText.DownloadsUri);
    }
}
