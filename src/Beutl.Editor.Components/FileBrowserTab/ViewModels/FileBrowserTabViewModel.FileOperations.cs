using System.Diagnostics.CodeAnalysis;
using System.Text;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

public sealed partial class FileBrowserTabViewModel
{
    // Opens a file in its app. A test looks at what is asked for in its place.
    internal Action<ProcessStartInfo> StartProcess { get; set; } = static info => Process.Start(info)?.Dispose();

    public void OpenFile(string path)
    {
        try
        {
            StartProcess(new ProcessStartInfo(path)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open file {Path}", path);
            _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.Open, MessageStrings.OperationFailed);
        }
    }

    public async Task OpenInFileManagerAsync(FileSystemItemViewModel item)
    {
        string path = item.FullPath;
        if (item.IsDirectory ? !Directory.Exists(path) : !File.Exists(path))
        {
            _editorContext.GetRequiredService<INotificationService>().ShowError(FileManagerLauncher.MenuHeader, MessageStrings.FileDoesNotExist);
            return;
        }

        await FileManagerLauncher.RevealAsync(_editorContext.GetRequiredService<INotificationService>(), path, item.IsDirectory, LaunchFileManagerAsync, _logger);
    }

    public bool IsSharedMediaFolderAvailable
        => _editorContext.GetService<ISharedMediaFolderHost>() is not null;

    public string? GetSharedMediaFolderName(FileSystemItemViewModel item)
    {
        if (!item.IsDirectory || _editorContext.GetService<ISharedMediaFolderHost>() is not { } host)
            return null;

        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.FullPath));
        foreach ((string name, string location) in host.Current.Locations)
        {
            if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(location)), path, PathBoundary.Comparison))
                return name;
        }

        return null;
    }

    public bool UseAsSharedMediaFolder(FileSystemItemViewModel item)
    {
        if (!item.IsDirectory || _editorContext.GetService<ISharedMediaFolderHost>() is not { } host)
            return false;
        if (GetSharedMediaFolderName(item) is not null)
            return false;

        string name = host.Add(item.FullPath);
        _editorContext.GetRequiredService<INotificationService>().Show(
            Strings.SharedMediaFolder,
            string.Format(Strings.SharedMediaFolderAdded, name),
            NotificationType.Information);
        return true;
    }

    private bool CanMutateItem(FileSystemItemViewModel item) => CanMutateAll([(item.FullPath, item.IsDirectory)]);

    private bool IsAnyInUse(IReadOnlyCollection<(string Path, bool IsDirectory)> entries)
        => _editorContext.GetService<IEditorFileUsage>() is { } usage
            ? usage.IsAnyFileInUse(entries)
            : _editorContext.Object.Uri is { IsFile: true } own && entries.Any(entry => entry.IsDirectory
                ? FilePathComparison.IsSameOrDescendant(entry.Path, own.LocalPath)
                : FilePathComparison.AreSameCanonicalPath(entry.Path, own.LocalPath));

    private bool CanMutateAll(IReadOnlyList<FileSystemItemViewModel> items)
    {
        return CanMutateAll([.. items.Select(item => (item.FullPath, item.IsDirectory))]);
    }

    private bool CanMutateAll(IReadOnlyCollection<(string Path, bool IsDirectory)> entries)
    {
        if (_disposed) return false;
        try
        {
            if (!IsAnyInUse(entries)) return true;
            _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.File, MessageStrings.FileInUse);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not verify whether {Paths} are in use.", entries.Select(entry => entry.Path));
            _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.File, MessageStrings.OperationFailed);
        }
        return false;
    }

    public Task DeleteItemAsync(FileSystemItemViewModel item) => DeleteItemsAsync([item]);

    // Moves the items to the trash. What the system has no trash for is deleted once the user agrees to that.
    public async Task DeleteItemsAsync(IReadOnlyList<FileSystemItemViewModel> items)
    {
        // What is in a folder that goes too goes with it.
        string[] folders = [.. items.Where(item => item.IsDirectory).Select(folder => Path.TrimEndingDirectorySeparator(folder.FullPath) + Path.DirectorySeparatorChar)];
        items = [.. items.Where(item => !folders.Any(folder => item.FullPath.StartsWith(folder, PathBoundary.Comparison)))];
        if (items.Count == 0) return;
        using IDisposable closed = await CloseFilesAsync([.. items.Select(item => item.FullPath)]);
        // After the wait, during which the document can begin to use one of them.
        if (!CanMutateAll(items)) return;
        if (!TryBeginProjectFileWrite(Strings.Delete, out IProjectFileWriteLease? trashWrite))
            return;

        var left = new List<FileSystemItemViewModel>();
        var moved = new List<FileSystemItemViewModel>();
        using (trashWrite)
        {
            foreach (FileSystemItemViewModel item in items)
            {
                try
                {
                    FileTrashResult result = await MoveToTrashAsync(item.FullPath);
                    if (result == FileTrashResult.Moved)
                        moved.Add(item);
                    else if (result == FileTrashResult.Unavailable)
                        left.Add(item);
                    else if (result == FileTrashResult.Failed)
                        throw new IOException("The item could not be moved to the trash.");
                }
                catch (Exception ex)
                {
                    ReportDeleteFailure(ex, item);
                }
            }
        }

        if (_disposed) return;
        SearchFolderAgain();
        if (moved.Count > 0)
        {
            _editorContext.GetRequiredService<INotificationService>().ShowInformation(
                Strings.FileBrowser_MoveToTrash,
                moved.Count == 1
                    ? string.Format(Strings.FileBrowser_MovedToTrash, moved[0].Name.Value)
                    : string.Format(Strings.FileBrowser_MovedItemsToTrash, moved.Count));
        }

        if (left.Count > 0)
            await DeletePermanentlyAsync(left);
    }

    internal async Task DeletePermanentlyAsync(IReadOnlyList<FileSystemItemViewModel> items)
    {
        FAContentDialogResult answer = await ConfirmAsync(CreateDeleteConfirmation(items.Count == 1
            ? string.Format(Strings.FileBrowser_NoTrash, items[0].Name.Value)
            : string.Format(Strings.FileBrowser_NoTrashForItems, items.Count)));
        if (answer != FAContentDialogResult.Primary || !CanMutateAll(items)) return;
        if (!TryBeginProjectFileWrite(Strings.Delete, out IProjectFileWriteLease? fileWrite))
            return;

        using (fileWrite)
        {
            foreach (FileSystemItemViewModel item in items)
            {
                try
                {
                    DeleteEntry(item);
                }
                catch (Exception ex)
                {
                    ReportDeleteFailure(ex, item);
                }
            }
        }

        SearchFolderAgain();
    }

    private static FAContentDialog CreateDeleteConfirmation(string content)
    {
        return new FAContentDialog
        {
            Title = Strings.Delete,
            Content = content,
            PrimaryButtonText = Strings.Yes,
            CloseButtonText = Strings.No,
            DefaultButton = FAContentDialogButton.Close
        };
    }

    private static void DeleteEntry(FileSystemItemViewModel item)
    {
        if (item.IsDirectory)
        {
            Directory.Delete(item.FullPath, true);
        }
        else
        {
            File.Delete(item.FullPath);
        }
    }

    private void ReportDeleteFailure(Exception ex, FileSystemItemViewModel item)
    {
        _logger.LogError(ex, "Failed to delete {Path}", item.FullPath);
        _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.Delete, MessageStrings.OperationFailed);
    }

    public void CreateNewFolder()
    {
        if (string.IsNullOrEmpty(RootPath.Value) || !Directory.Exists(RootPath.Value))
            return;

        string baseName = Strings.NewFolder;
        string newFolderPath = Path.Combine(RootPath.Value, baseName);
        int counter = 1;

        while (Directory.Exists(newFolderPath))
        {
            newFolderPath = Path.Combine(RootPath.Value, $"{baseName} ({counter})");
            counter++;
        }

        if (!TryBeginProjectFileWrite(Strings.NewFolder, out IProjectFileWriteLease? fileWrite))
            return;

        using (fileWrite)
            try
            {
                Directory.CreateDirectory(newFolderPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to create folder at {Path}", newFolderPath);
                _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.NewFolder, MessageStrings.OperationFailed);
            }
    }

    public async Task RenameItemAsync(FileSystemItemViewModel item, string newName)
    {
        if (!CanMutateItem(item)) return;
        if (string.IsNullOrWhiteSpace(newName))
            return;
        // Without it the file would be no template any more.
        if ((NodeTemplateFolder.IsTemplate(item.FullPath) || _thumbnails.IsObjectTemplateFile(item.FullPath))
            && !newName.EndsWith(item.Extension, StringComparison.OrdinalIgnoreCase))
        {
            newName += item.Extension;
        }

        if (newName == item.FileName)
            return;

        string folder = Path.GetDirectoryName(item.FullPath)!;
        string newPath = Path.Combine(folder, newName);

        if ((File.Exists(newPath) || Directory.Exists(newPath)) && !IsSameEntry(folder, item.FileName, newName))
        {
            var dialog = new FAContentDialog
            {
                Title = Strings.Error,
                Content = string.Format(MessageStrings.RenameConflict, item.Name.Value, newName),
                CloseButtonText = Strings.Close
            };
            await dialog.ShowForEditorAsync(_editorContext);
            return;
        }

        using IDisposable closed = await CloseFilesAsync([item.FullPath]);
        if (!CanMutateItem(item)) return;
        if (!TryBeginProjectFileWrite(Strings.Rename, out IProjectFileWriteLease? fileWrite))
            return;

        using (fileWrite)
            try
            {
                if (item.IsDirectory)
                {
                    Directory.Move(item.FullPath, newPath);
                }
                else
                {
                    File.Move(item.FullPath, newPath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to rename {OldPath} to {NewPath}", item.FullPath, newPath);
                _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.Rename, MessageStrings.OperationFailed);
            }

        SearchFolderAgain();
    }

    // Whether an existing new name is only another spelling of the old one, as on a file system that ignores case.
    // The listing decides, so that a link to the item still counts as another entry.
    private static bool IsSameEntry(string folder, string oldName, string newName)
    {
        try
        {
            if (!string.Equals(oldName.Normalize(NormalizationForm.FormC), newName.Normalize(NormalizationForm.FormC),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string[] names = [.. Directory.EnumerateFileSystemEntries(folder).Select(path => Path.GetFileName(path))];
            return names.Contains(oldName, StringComparer.Ordinal) && !names.Contains(newName, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Copies a file. A test replaces it to hold a copy until the test releases it.
    /// </summary>
    internal Action<string, string> CopyFile { get; set; } = static (source, destination) => File.Copy(source, destination);

    /// <summary>
    /// How long a copy or move runs before a notification offers to cancel it.
    /// </summary>
    internal TimeSpan TransferNotificationDelay { get; set; } = TimeSpan.FromSeconds(1);

    public Task TransferFilesToDirectoryAsync(
        IEnumerable<(string LocalPath, bool IsDirectory)> files, string targetDir, bool move)
    {
        string? allowedRoot = IsHomeView.Value ? _projectDirectory : RootPath.Value;
        return TransferFilesAsync(move, files, targetDir, allowedRoot, () => targetDir);
    }

    // A shared media folder or a location takes copies alone, so that a drag that ends on one by mistake takes no file away.
    internal Task CopyFilesToPlaceAsync(IEnumerable<(string LocalPath, bool IsDirectory)> files, string place)
        => TransferFilesAsync(false, files, place, place, () => place);

    // Runs on the thread pool. A failure is logged and counted, so the caller reports it on the UI thread.
    private int CopyFilesToDirectoryCore(
        IReadOnlyList<(string LocalPath, bool IsDirectory)> files,
        string targetDir,
        string? allowedRoot,
        IReadOnlySet<string> merging,
        IReadOnlyDictionary<string, FileDestination> destinations,
        CancellationToken cancellationToken)
    {
        int failures = 0;
        foreach (var (localPath, isDir) in files)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            string destPath = Path.Combine(targetDir, Path.GetFileName(localPath));

            try
            {
                if (!isDir)
                {
                    if (destinations.TryGetValue(localPath, out FileDestination destination))
                        PutFile(Path.Combine(targetDir, destination.Name), destination.Replaces, path => CopyHere(localPath, path), File.Delete);
                }
                else if (Directory.Exists(localPath))
                {
                    // A folder that is already there is copied into only when the user chose to merge.
                    if (!Directory.Exists(destPath) || merging.Contains(localPath))
                    {
                        if (string.IsNullOrEmpty(allowedRoot))
                            throw new IOException("The file browser has no root directory.");

                        int skippedLinks = FileCopyService.CopyDirectoryRecursive(localPath, destPath, allowedRoot, CopyFile, cancellationToken);
                        if (skippedLinks > 0)
                        {
                            _logger.LogWarning("Skipped {Count} folder links copying {Source} to {Dest}", skippedLinks, localPath, destPath);
                            failures += skippedLinks;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to copy {Source} to {Dest}", localPath, destPath);
                failures++;
            }
        }

        return failures;
    }

    public Task TransferFilesToResourcesAsync(IEnumerable<(string LocalPath, bool IsDirectory)> files, bool move)
    {
        if (string.IsNullOrEmpty(_projectDirectory))
            return Task.CompletedTask;

        string projectDirectory = _projectDirectory;
        return TransferFilesAsync(
            move, files, Path.Combine(projectDirectory, ResourcesDirectoryName), projectDirectory, () => EnsureResourcesDirectory(projectDirectory));
    }

    // Runs on the thread pool. A failure is logged and counted, so the caller reports it on the UI thread.
    private int MoveFilesToDirectoryCore(
        IReadOnlyList<(string LocalPath, bool IsDirectory)> files,
        string targetDir,
        List<string> notMoved,
        IReadOnlyDictionary<string, FileDestination> destinations,
        CancellationToken cancellationToken)
    {
        string normalizedTargetDir = Path.GetFullPath(targetDir);
        // バッチ全体で1つのコンテキストを使い、正規化で読むディレクトリ一覧を使い回す
        FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
        string? canonicalTargetDir = null;
        int failures = 0;

        foreach (var (localPath, isDir) in files)
        {
            // A move across volumes copies the whole entry first, so the batch stops between entries.
            if (cancellationToken.IsCancellationRequested)
                break;

            string normalizedSource = Path.GetFullPath(localPath);
            string destPath = Path.Combine(normalizedTargetDir, Path.GetFileName(normalizedSource));

            try
            {
                canonicalTargetDir ??= paths.ResolveCanonicalPath(normalizedTargetDir);

                // 同じ親ディレクトリ内での自己ドロップはスキップ（大文字小文字の区別はファイルシステムに従う）
                string? sourceParent = Path.GetDirectoryName(normalizedSource);
                if (sourceParent != null
                    && string.Equals(paths.ResolveCanonicalPath(sourceParent), canonicalTargetDir, StringComparison.Ordinal))
                {
                    continue;
                }

                // ディレクトリを自身または子孫に移動することはできない。
                // Directory.Move はリンクそのものを移動するので、リンクはリンク先の中にも移動できる
                if (isDir
                    && new DirectoryInfo(normalizedSource).LinkTarget == null
                    && FilePathComparison.IsSameOrDescendantCanonicalPath(
                        paths.ResolveCanonicalPath(normalizedSource), canonicalTargetDir))
                {
                    _logger.LogError("Cannot move {Source} into itself or a descendant directory.", normalizedSource);
                    failures++;
                    continue;
                }

                if (!isDir)
                {
                    if (destinations.TryGetValue(localPath, out FileDestination destination))
                    {
                        PutFile(
                            Path.Combine(normalizedTargetDir, destination.Name),
                            destination.Replaces,
                            path => File.Move(normalizedSource, path),
                            beside => MoveBack(beside, normalizedSource));
                    }
                }
                else if (Directory.Exists(normalizedSource))
                {
                    if (!Directory.Exists(destPath))
                    {
                        Directory.Move(normalizedSource, destPath);
                    }
                    else
                    {
                        notMoved.Add(Path.GetFileName(normalizedSource));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to move {Source} to {Dest}", normalizedSource, destPath);
                failures++;
            }
        }

        return failures;
    }

    /// <summary>
    /// Copies or moves dropped files without blocking the UI thread.
    /// </summary>
    /// <remarks>
    /// Footage copied from an external drive can take minutes, so the transfer runs on the thread pool.
    /// It keeps the project-file write reservation until it ends, so no worktree mutation lands on files
    /// it is still writing. A long transfer shows a notification that cancels it before its next entry.
    /// Failures are reported on the UI thread once the transfer is over.
    /// </remarks>
    private async Task TransferFilesAsync(
        bool move,
        IEnumerable<(string LocalPath, bool IsDirectory)> files,
        string plannedTargetDir,
        string? allowedRoot,
        Func<string> getTargetDirectory,
        bool duplicates = false)
    {
        string operation = move ? Strings.Move : Strings.Copy;
        string runningMessage = move ? Strings.FileBrowser_MovingFiles : Strings.FileBrowser_CopyingFiles;
        (string LocalPath, bool IsDirectory)[] entries = files.ToArray();
        // The document keeps reading a moved file at its old path, so a file it uses stays, as it does for a rename.
        if (move && !CanMutateAll(entries))
            return;

        HashSet<string> merging = [];
        if (!move)
        {
            // Asked before the write starts, as the dialog can stay open, so Cancel copies nothing.
            foreach ((string localPath, bool isDir) in entries)
            {
                string name = Path.GetFileName(localPath);
                if (!isDir || !Directory.Exists(localPath) || !Directory.Exists(Path.Combine(plannedTargetDir, name)))
                    continue;

                FAContentDialogResult answer = await ConfirmAsync(CreateFolderConflictDialog(name));
                if (answer == FAContentDialogResult.None)
                    return;
                if (answer == FAContentDialogResult.Primary)
                    merging.Add(localPath);
            }
        }

        if (await PlanFilesAsync(entries, plannedTargetDir, move, duplicates) is not { } destinations)
            return;

        // The document can have begun to use one of the files while the menu was open.
        (string Path, bool IsDirectory)[] atStake =
        [
            .. move ? entries : [],
            .. destinations.Values.Where(file => file.Replaces).Select(file => (Path.Combine(plannedTargetDir, file.Name), false)),
        ];
        using IDisposable? closed = atStake.Length > 0 ? await CloseFilesAsync([.. atStake.Select(file => file.Path)]) : null;
        if (atStake.Length > 0 && !CanMutateAll(atStake))
            return;

        var notMoved = new List<string>();
        Func<IReadOnlyList<(string LocalPath, bool IsDirectory)>, string, CancellationToken, int> transfer = move
            ? (items, target, token) => MoveFilesToDirectoryCore(items, target, notMoved, destinations, token)
            : (items, target, token) => CopyFilesToDirectoryCore(items, target, allowedRoot, merging, destinations, token);
        if (!TryBeginProjectFileWrite(operation, out IProjectFileWriteLease? fileWrite))
            return;

        int failures;
        string? targetDir = null;
        using (fileWrite)
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_transferCancellation.Token))
        {
            Task<int> work = Task.Run(
                () =>
                {
                    targetDir = getTargetDirectory();
                    return transfer(entries, targetDir, cancellation.Token);
                },
                CancellationToken.None);
            try
            {
                failures = await WaitShowingCancellationAsync(work, operation, runningMessage, cancellation);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to transfer files dropped on the File Browser.");
                failures = 1;
            }
        }

        if (targetDir is not null && !_disposed)
        {
            ReloadTransferredItems(entries, destinations, targetDir);
            SearchFolderAgain();
        }

        foreach (string name in notMoved)
            _editorContext.GetRequiredService<INotificationService>().ShowWarning(operation, string.Format(Strings.FileBrowser_FolderNotMoved, name));

        if (failures > 0)
            _editorContext.GetRequiredService<INotificationService>().ShowError(operation, MessageStrings.OperationFailed);
    }

    // Merge copies only the files the folder is missing; Skip leaves it; Cancel copies nothing.
    internal static FAContentDialog CreateFolderConflictDialog(string folderName)
    {
        return new FAContentDialog
        {
            Title = Strings.Copy,
            Content = string.Format(Strings.FileBrowser_FolderExists, folderName),
            PrimaryButtonText = Strings.FileBrowser_MergeFolder,
            SecondaryButtonText = Strings.FileBrowser_SkipFolder,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Primary
        };
    }

    private async Task<int> WaitShowingCancellationAsync(
        Task<int> work,
        string operation,
        string runningMessage,
        CancellationTokenSource cancellation)
    {
        using (var delayCancellation = new CancellationTokenSource())
        {
            Task delay = Task.Delay(TransferNotificationDelay, delayCancellation.Token);
            if (await Task.WhenAny(work, delay) == work)
            {
                delayCancellation.Cancel();
                return await work;
            }
        }

        using var dismissal = new CancellationTokenSource();
        _editorContext.GetRequiredService<INotificationService>().Show(new Notification(
            operation,
            runningMessage,
            Expiration: Timeout.InfiniteTimeSpan,
            // A file being copied finishes before Cancel takes effect, so the notification stays
            // until the transfer has stopped.
            Actions:
            [
                new NotificationAction(
                    Strings.Cancel,
                    () => CancelTransfer(cancellation),
                    DismissOnInvoke: false),
            ])
        {
            CancellationToken = dismissal.Token,
        });
        try
        {
            return await work;
        }
        finally
        {
            dismissal.Cancel();
        }
    }

    // The listing can show a file the transfer was still writing, with the size and details of the
    // part written so far. The watcher keeps that item when only a project, scene or element file
    // changed, so the transferred items read theirs again; the rest of the listing stays as it is.
    private void ReloadTransferredItems(
        IEnumerable<(string LocalPath, bool IsDirectory)> entries,
        IReadOnlyDictionary<string, FileDestination> destinations,
        string targetDir)
    {
        string[] paths = entries
            .Select(entry => destinations.TryGetValue(entry.LocalPath, out FileDestination destination)
                ? destination.Name
                : Path.GetFileName(entry.LocalPath))
            .Select(name => Path.GetFullPath(Path.Combine(targetDir, name)))
            .ToArray();
        IEnumerable<FileSystemItemViewModel> items = IsHomeView.Value
            ? MediaFileItems
            : ViewMode.Value == FileBrowserViewMode.Tree ? TreeRootItems : Items;
        foreach (FileSystemItemViewModel item in items)
            item.ReloadDetailsAtOrBelow(paths);
    }

    private static void CancelTransfer(CancellationTokenSource cancellation)
    {
        // The notification can be clicked after the transfer has finished and released it.
        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal const string ResourcesDirectoryName = "resources";

    private static string EnsureResourcesDirectory(string projectDirectory)
    {
        string resourcesDir = Path.Combine(projectDirectory, ResourcesDirectoryName);
        Directory.CreateDirectory(resourcesDir);
        return resourcesDir;
    }

    /// <summary>
    /// Reserves the project workspace for one write, or reports why the write cannot start.
    /// </summary>
    /// <remarks>
    /// Taken right before the write, after any confirmation dialog, so a confirmation that closes
    /// during a branch switch, pull, or restore cannot land its write on the tree Git is replacing.
    /// The admission comes from the host that owns the editor context, not from the context itself: an
    /// out-of-tree editor context cannot serve it, and a context no host owns is refused, not admitted.
    /// </remarks>
    private bool TryBeginProjectFileWrite(
        string operation,
        [NotNullWhen(true)] out IProjectFileWriteLease? fileWrite)
    {
        fileWrite = null;
        if (_disposed)
            return false;

        IProjectFileWriteAdmission? admission = HostProjectFileWriteAdmission.Resolve(_editorContext);
        if (admission is null)
        {
            _logger.LogError(
                "No host owns this editor context, so no write admission governs it; refusing {Operation}.",
                operation);
            _editorContext.GetRequiredService<INotificationService>().ShowError(operation, MessageStrings.OperationFailed);
            return false;
        }

        fileWrite = admission.TryBeginProjectFileWrite();
        if (fileWrite is not null)
            return true;

        _editorContext.GetRequiredService<INotificationService>().ShowWarning(operation, Strings.FileBrowser_WorkspaceBusy);
        return false;
    }
}
