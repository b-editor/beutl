using System.Collections.Concurrent;

namespace Beutl.Services;

/// <summary>
/// The copies of cloud files that were dragged to other applications. Such an application can go on using the copy in its place, so it
/// stays until the user deletes it.
/// </summary>
internal static class GivenCloudFiles
{
    // The folders of drags that are still going on, in any window.
    private static readonly ConcurrentDictionary<string, byte> s_dragged = new();

    private static readonly EnumerationOptions s_everything = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    public static string Folder => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "storage", "downloads");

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

        foreach (FileInfo file in Drags().SelectMany(static drag => drag.EnumerateFiles("*", s_everything)))
        {
            cancellation.ThrowIfCancellationRequested();
            count++;
            bytes += file.Length;
        }

        return (count, bytes);
    }

    /// <summary>Deletes them, except what another application holds open.</summary>
    public static void Delete()
    {
        if (!Directory.Exists(Folder)) return;

        foreach (DirectoryInfo drag in Drags().ToArray())
        {
            foreach (FileInfo file in drag.EnumerateFiles("*", s_everything).ToArray())
                Try(file.Delete);
            // Only what is left in it keeps a folder.
            foreach (DirectoryInfo folder in drag.EnumerateDirectories("*", s_everything)
                         .OrderByDescending(static folder => folder.FullName.Length).Append(drag).ToArray())
                Try(folder.Delete);
        }

        static void Try(Action delete)
        {
            try { delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static IEnumerable<DirectoryInfo> Drags()
        => new DirectoryInfo(Folder).EnumerateDirectories("*", new EnumerationOptions { AttributesToSkip = 0 })
            .Where(static folder => !s_dragged.ContainsKey(folder.FullName));
}
