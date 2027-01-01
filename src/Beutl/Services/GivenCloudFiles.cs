using System.Collections.Concurrent;
using System.IO.Enumeration;

namespace Beutl.Services;

/// <summary>
/// The copies of cloud files that were dragged to other applications. Such an application can go on using the copy in its place, so it
/// stays until the user deletes it.
/// </summary>
internal static class GivenCloudFiles
{
    // The folders of drags that are still going on, in any window.
    private static readonly ConcurrentDictionary<string, byte> s_dragged = new();

    // BEUTL_HOME can be relative, and the folders are compared by their full paths.
    public static string Folder => Path.GetFullPath(Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "storage", "downloads"));

    /// <summary>The folder for the files of one drag, which <see cref="EndDrag"/> gives back.</summary>
    public static string BeginDrag()
    {
        string folder = Path.Combine(Folder, Guid.NewGuid().ToString("N"));
        s_dragged[folder] = 0;
        return folder;
    }

    public static void EndDrag(string folder) => s_dragged.TryRemove(folder, out _);

    public static bool Any() => Directory.Exists(Folder) && Drags().Any();

    public static (int Count, long Bytes) Measure(CancellationToken cancellation)
    {
        int count = 0;
        long bytes = 0;
        if (!Directory.Exists(Folder)) return default;

        foreach (long length in Drags().SelectMany(static drag => FileLengths(drag.FullName)))
        {
            cancellation.ThrowIfCancellationRequested();
            count++;
            bytes += length;
        }

        return (count, bytes);
    }

    /// <summary>Deletes them, except what another application holds open.</summary>
    public static void Delete()
    {
        if (!Directory.Exists(Folder)) return;

        foreach (DirectoryInfo drag in Drags().ToArray())
        {
            // It goes on past a file that it cannot delete, and deletes a link itself rather than what is behind it.
            try { drag.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Hidden files too, but nothing behind a link, which is not in the folder.
    private static IEnumerable<long> FileLengths(string folder)
        => new FileSystemEnumerable<long>(
            folder,
            static (ref FileSystemEntry entry) => entry.Length,
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = static (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0,
        };

    private static IEnumerable<DirectoryInfo> Drags()
        => new DirectoryInfo(Folder).EnumerateDirectories("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(static folder => !s_dragged.ContainsKey(folder.FullName));
}
