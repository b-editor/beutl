using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Services;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// Files that are dropped on the tab: copied into the project or a folder, or moved when they come from a file browser.
public partial class FileBrowserTabView
{
    private void InitializeDragDrop()
    {
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropMark.IsVisible = false);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = FindDropEffect(e);
        // A storage marks the folder that takes the files itself.
        DropMark.IsVisible = e.DragEffects != DragDropEffects.None && ViewModel?.IsStorageView.Value != true;
    }

    private DragDropEffects FindDropEffect(DragEventArgs e)
    {
        if (ViewModel is not { } viewModel || IsStaleStorageDrag(e)) return DragDropEffects.None;

        bool isFile = e.DataTransfer.Contains(DataFormat.File);
        // 内部ドラッグでもソース側はCopyのみをアドバタイズしているため、ここではCopyを設定する。
        // 実際の移動判定はドロップ時に IsInternalDragInProgress を見て行う。
        if (isFile && IsOverFavorites(e)) return DragDropEffects.Link;
        if (FileItemDragBehavior.IsPlaceDragInProgress) return DragDropEffects.None;
        if (isFile && FindPlace(e) != null) return DragDropEffects.Copy;

        switch (viewModel.Page.Value)
        {
            case FileBrowserPage.Storage:
                return FindStorageBreadcrumb(e) is { } breadcrumb
                    && viewModel.StorageBrowser.Value is IFileBrowserStorageDropTarget target
                    && target.CanDrop(e.DataTransfer, breadcrumb.FolderId)
                        ? DragDropEffects.Copy
                        : DragDropEffects.None;
            // The files of the project are listed from all of its folders, so none of them is where they would go.
            case FileBrowserPage.Project:
                return isFile && !FileItemDragBehavior.IsInternalDragInProgress && viewModel.TargetDirectory != null
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
            case FileBrowserPage.Folder:
                return isFile ? DragDropEffects.Copy : DragDropEffects.None;
            default:
                return DragDropEffects.None;
        }
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        DropMark.IsVisible = false;
        e.DragEffects = FindDropEffect(e);
        if (e.DragEffects == DragDropEffects.None || ViewModel is not { } viewModel) return;

        // The drop reads everything it needs from the event before the transfer starts, and the
        // transfer runs off the UI thread, so the editor keeps responding while the files are written.
        List<(string LocalPath, bool IsDirectory)> files = GetLocalItems(e.DataTransfer.TryGetFiles() ?? []);
        bool isInternal = FileItemDragBehavior.IsInternalDragInProgress;
        _asksAtPointer = true;
        if (e.DragEffects == DragDropEffects.Link)
        {
            viewModel.AddPathsToFavorites(files.Select(file => file.LocalPath));
            return;
        }

        if (FindPlace(e) is { } place)
        {
            await viewModel.CopyFilesToPlaceAsync(files, place.FullPath);
            return;
        }

        switch (viewModel.Page.Value)
        {
            case FileBrowserPage.Storage when FindStorageBreadcrumb(e) is { } breadcrumb
                && viewModel.StorageBrowser.Value is IFileBrowserStorageDropTarget target:
                e.Handled = true;
                try { await target.DropAsync(e.DataTransfer, breadcrumb.FolderId); }
                catch (OperationCanceledException) { }
                catch (Exception) { Notifications.ShowError(Strings.CloudStorage, Strings.CloudStorageActionFailed); }
                break;
            case FileBrowserPage.Project:
                await viewModel.TransferFilesToResourcesAsync(files, isInternal);
                break;
            case FileBrowserPage.Folder:
                // A folder under the pointer takes the files; otherwise the directory being shown does, while it exists.
                string directory = FindFolder(e) is { } folder && Directory.Exists(folder.FullPath) ? folder.FullPath : viewModel.RootPath.Value;
                if (Directory.Exists(directory))
                    await viewModel.TransferFilesToDirectoryAsync(files, directory, isInternal);
                break;
        }
    }

    private static bool IsStaleStorageDrag(DragEventArgs e)
        => e.DataTransfer.TryGetValue(StorageDragData.Format) is { } source && !source.IsCurrent();

    private static FileBrowserStorageBreadcrumb? FindStorageBreadcrumb(DragEventArgs e)
        => (e.Source as Visual)?.FindAncestorOfType<Control>(includeSelf: true)?.DataContext as FileBrowserStorageBreadcrumb;

    // What is dropped anywhere on the favorites becomes one of them, and never goes into the favorite under the pointer.
    private static bool IsOverFavorites(DragEventArgs e)
        => e.Source is Visual source
            && source.FindAncestorOfType<FilePlacesView>(includeSelf: true) is { } places
            && (source == places.FavoritesSection || places.FavoritesSection.IsVisualAncestorOf(source));

    // A shared media folder or a location.
    private static FileSystemItemViewModel? FindPlace(DragEventArgs e)
        => FilePage.FindEntry(e.Source) is { Item: { IsDirectory: true } item } entry && IsPlace(entry) ? item : null;

    private static FileSystemItemViewModel? FindFolder(DragEventArgs e)
        => (FilePage.FindEntry(e.Source) ?? FindTreeEntry((e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true)))
            is { Item: { IsDirectory: true } item } ? item : null;

    private static List<(string LocalPath, bool IsDirectory)> GetLocalItems(IEnumerable<IStorageItem> items)
    {
        var result = new List<(string, bool)>();
        foreach (IStorageItem item in items)
        {
            if (item.TryGetLocalPath() is { } path)
                result.Add((path, item is IStorageFolder));
        }

        return result;
    }
}
