using System.Collections.ObjectModel;
using Avalonia.Threading;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.FileBrowserTab.Services;

// Lists the files and folders below a folder that match, off the UI thread, up to maxCount of them.
internal sealed class FileSearcher(FileThumbnailService thumbnails, int maxCount) : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<FileSearcher>();
    private CancellationTokenSource? _searchCts;
    private bool _disposed;

    public ObservableCollection<FileSystemItemViewModel> Items { get; } = [];

    public ReactivePropertySlim<bool> IsSearching { get; } = new(false);

    // Whether there may be more than Items has.
    public ReactivePropertySlim<bool> IsLimited { get; } = new(false);

    public int MaxCount => maxCount;

    // Stops the search before this one. preserveExisting keeps the items while it runs, as for a refresh.
    public void Search(string? directory, Func<FileSystemInfo, bool> matches, bool preserveExisting = false)
    {
        // A DirectoryWatcher event can post a refresh after the owning tab (and this searcher) has
        // been disposed; ignore it rather than touching the already-disposed CancellationTokenSource.
        if (_disposed)
            return;

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        CancellationToken token = _searchCts.Token;

        if (!preserveExisting)
            FileSystemEnumerator.DisposeAndClear(Items);

        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            FileSystemEnumerator.DisposeAndClear(Items);
            IsLimited.Value = false;
            IsSearching.Value = false;
            return;
        }

        IsSearching.Value = true;
        Task.Run(() =>
        {
            var results = new List<FileEntry>();
            try
            {
                var followed = new HashSet<string>(StringComparer.Ordinal) { ResolvePath(directory) };
                SearchRecursive(new DirectoryInfo(directory), matches, results, followed, token);
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested)
                        return;

                    // A watcher rescan keeps displayed results and selection while it runs.
                    FileSystemEnumerator.RefreshCollection(thumbnails, Items, results, includeChildren: false);
                    IsLimited.Value = results.Count >= maxCount;
                    IsSearching.Value = false;
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error searching files in {Path}", directory);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        IsSearching.Value = false;
                });
            }
        }, token);
    }

    public void Clear()
    {
        _searchCts?.Cancel();
        FileSystemEnumerator.DisposeAndClear(Items);
        IsLimited.Value = false;
        IsSearching.Value = false;
    }

    private void SearchRecursive(
        DirectoryInfo directory, Func<FileSystemInfo, bool> matches, List<FileEntry> results, HashSet<string> followed, CancellationToken token)
    {
        try
        {
            var folders = new List<DirectoryInfo>();
            foreach (FileSystemInfo entry in FileSystemEnumerator.EnumerateInfos(directory))
            {
                token.ThrowIfCancellationRequested();
                if (results.Count >= maxCount) return;

                // Hidden export files must not reach thumbnail or metadata decoders.
                if (!FileSystemEnumerator.IsVisible(entry)) continue;

                // A found folder is a row without what is in it.
                if (matches(entry))
                    results.Add(FileEntry.From(entry) with { IsPlace = entry is DirectoryInfo });
                if (entry is DirectoryInfo folder && !LeadsBack(folder, followed))
                    folders.Add(folder);
            }

            foreach (DirectoryInfo folder in folders)
            {
                token.ThrowIfCancellationRequested();
                if (results.Count >= maxCount) return;

                SearchRecursive(folder, matches, results, followed, token);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException)
        {
            // A folder may be inaccessible, or disappear partway through the scan.
        }
    }

    // A link to a folder that it is in would be followed without end, and so would two folders with links to each other, so
    // the target of a link is searched only once.
    private static bool LeadsBack(DirectoryInfo folder, HashSet<string> followed)
    {
        if ((folder.Attributes & FileAttributes.ReparsePoint) == 0) return false;

        try
        {
            if (folder.ResolveLinkTarget(returnFinalTarget: true) is not { } link) return false;

            string target = ResolvePath(link.FullName);
            return FilePathComparison.IsSameOrDescendantCanonicalPath(target, ResolvePath(folder.Parent!.FullName))
                || !followed.Add(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    // A folder can be read although the one that it is in does not tell what is in it, and then the path stays as it is.
    private static string ResolvePath(string path)
    {
        try
        {
            return FilePathComparison.ResolveCanonicalPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        FileSystemEnumerator.DisposeAndClear(Items);
    }
}
