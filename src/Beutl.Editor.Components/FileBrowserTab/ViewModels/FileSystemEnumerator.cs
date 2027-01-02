using System.Collections.ObjectModel;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

internal static class FileSystemEnumerator
{
    // Windows does not mark a name that starts with a dot as hidden, unlike macOS and Linux.
    internal static bool IsVisible(FileSystemInfo entry)
        => !entry.Name.StartsWith('.')
           && (entry.Attributes & FileAttributes.Hidden) == 0
           && (entry is DirectoryInfo || !DirectoryWatcherService.IsEditorSaveTemporaryFile(entry.FullName));

    internal static bool HasEntriesChanged(IEnumerable<FileSystemItemViewModel> items, string path)
    {
        var displayed = items.Select(item => (Path.GetFileName(item.FullPath), item.IsDirectory)).ToHashSet();
        return !displayed.SetEquals(EnumerateInfos(new DirectoryInfo(path))
            .Where(IsVisible).Select(entry => (entry.Name, entry is DirectoryInfo)));
    }

    // What is listed in a folder, which for the templates is more than the disk has in it.
    internal static IEnumerable<FileSystemInfo> EnumerateInfos(DirectoryInfo directory)
        => NodeTemplateFolder.FindIn(directory.FullName) is { } nodes
            ? directory.EnumerateFileSystemInfos().Append(nodes)
            : directory.EnumerateFileSystemInfos();

    public static IEnumerable<FileSystemItemViewModel> EnumerateDirectory(FileThumbnailService thumbnails, string path)
    {
        foreach (FileEntry entry in EnumerateEntries(path))
        {
            yield return new FileSystemItemViewModel(thumbnails, entry);
        }
    }

    // Ordered by the name each row shows, which for a directory a package installed is the package's name in the store (FolderNames).
    private static IEnumerable<FileEntry> EnumerateEntries(string path)
        => EnumerateInfos(new DirectoryInfo(path)).Where(IsVisible)
            .OrderByDescending(entry => entry is DirectoryInfo)
            .ThenBy(
                entry => entry is DirectoryInfo
                    ? FolderNames.Find(entry.FullName) ?? entry.Name
                    : entry.Name,
                StringComparer.OrdinalIgnoreCase)
            // The tree does not watch a folder that is elsewhere on the disk, so it is opened on its own.
            .Select(entry => FileEntry.From(entry) with { IsPlace = entry is DirectoryInfo && NodeTemplateFolder.Is(entry.FullName) });

    internal static void RefreshCollection(FileThumbnailService thumbnails, ObservableCollection<FileSystemItemViewModel> collection, string path,
        bool includeChildren = true)
        => RefreshCollection(thumbnails, collection, EnumerateEntries(path), includeChildren);

    // Reuse existing rows in order, including a favorite that shares a path with a fixed folder.
    internal static void RefreshCollection(FileThumbnailService thumbnails, ObservableCollection<FileSystemItemViewModel> collection,
        IEnumerable<FileEntry> entries, bool includeChildren = true)
    {
        var existing = collection.ToLookup(item => (item.FullPath, item.IsDirectory));
        var retained = new HashSet<FileSystemItemViewModel>();
        var desired = entries.Select(entry =>
        {
            var item = existing[(entry.Path, entry.IsDirectory)].FirstOrDefault(candidate => !retained.Contains(candidate));
            if (item is not null)
            {
                retained.Add(item);
                item.Entry = entry;
            }
            return (Entry: entry, Item: item);
        }).ToArray();
        for (int i = collection.Count - 1; i >= 0; i--)
        {
            var item = collection[i];
            if (!retained.Contains(item))
            {
                collection.RemoveAt(i);
                item.Dispose();
            }
        }
        for (int i = 0; i < desired.Length; i++)
        {
            if (desired[i].Item is { } item)
            {
                if (!ReferenceEquals(collection[i], item))
                    collection.Move(collection.IndexOf(item), i);
                item.RefreshLoadedEntries(includeChildren);
            }
            else
                collection.Insert(i, new FileSystemItemViewModel(thumbnails, desired[i].Entry));
        }
    }

    // Items own their thumbnail and metadata loads, so they are disposed before they are dropped.
    internal static void DisposeAndClear(ObservableCollection<FileSystemItemViewModel> collection)
    {
        foreach (var item in collection)
        {
            item.Dispose();
        }
        collection.Clear();
    }

    public static void PopulateCollection(FileThumbnailService thumbnails, ObservableCollection<FileSystemItemViewModel> collection, string path)
    {
        DisposeAndClear(collection);

        foreach (var item in EnumerateDirectory(thumbnails, path))
        {
            collection.Add(item);
        }
    }
}
