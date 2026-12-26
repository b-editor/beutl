using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

// The "…" menu's "Export to a file…" and "Import from a file…" (#5196): the platform's file pickers, and the
// confirmation of an import in the section.
public partial class SettingsSyncSection
{
    private static FilePickerFileType SettingsFileType =>
        new(SettingsStrings.SettingsSync_FileType)
        {
            Patterns = ["*.json"],
            MimeTypes = ["application/json"],
            AppleUniformTypeIdentifiers = ["public.json"],
        };

    // An import's confirmation opens the details, and keeps them open when sync turns off under it. With sync off it is
    // all they hold, so they fold again when it closes.
    private void FollowImportConfirmation(bool confirming)
    {
        if (confirming || ViewModel is not { IsOn.Value: true })
            Item.IsExpanded = confirming;

        // The section is the last on its page, so the confirmation may open below what the page shows. Its buttons
        // must not wait there unseen: once it is laid out, the page scrolls to it.
        if (confirming)
            Dispatcher.UIThread.Post(() => ImportConfirmation.BringIntoView(), DispatcherPriority.Loaded);
    }

    private async void OnExportToFileClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        using IStorageFile? file = await topLevel.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                SuggestedFileName = SettingsSyncSectionViewModel.ExportFileName(DateTimeOffset.Now),
                DefaultExtension = "json",
                FileTypeChoices = [SettingsFileType],
            }
        );
        if (file is not null)
            await viewModel.ExportAsync(file.OpenWriteAsync, file.Name);
    }

    private async void OnImportFromFileClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        IReadOnlyList<IStorageFile> files = await topLevel.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions { AllowMultiple = false, FileTypeFilter = [SettingsFileType] }
        );
        try
        {
            // The file is only read here. Its values are taken after the confirmation in the section.
            if (files.Count > 0)
                await viewModel.RequestImportAsync(files[0].OpenReadAsync, files[0].Name);
        }
        finally
        {
            foreach (IStorageFile file in files)
                file.Dispose();
        }
    }

    private async void OnConfirmImportClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
            await viewModel.ImportAsync();
    }

    private void OnCancelImportClick(object? sender, RoutedEventArgs e) => ViewModel?.CancelImport();
}
