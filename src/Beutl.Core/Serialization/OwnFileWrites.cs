using System.Collections.Concurrent;

namespace Beutl.Serialization;

// A file's length and last write, or the default when the file is not there. Two writes rarely leave both the same.
internal readonly record struct FileStamp(long Length, DateTime LastWriteUtc)
{
    internal static FileStamp Of(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : default;
    }
}

// What this process left in each file it last wrote or deleted. An editor that finds a file of its scene different from what
// it read tells this process's own saves from another writer's, such as an agent's own tools, git or a sync tool (#5491).
internal static class OwnFileWrites
{
    private static readonly ConcurrentDictionary<string, FileStamp> s_files = new(StringComparer.Ordinal);

    internal static void Record(string path)
    {
        string fullPath = Path.GetFullPath(path);
        s_files[fullPath] = FileStamp.Of(fullPath);
    }

    // Whether this process's last write or delete of path left it as stamp.
    internal static bool Left(string path, FileStamp stamp)
        => s_files.TryGetValue(Path.GetFullPath(path), out FileStamp left) && left == stamp;
}
