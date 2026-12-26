using System.Runtime.CompilerServices;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What each loaded copy of a scene last read of its files: the scene's own file, the element files a load of it reads and
// those of its elements.
// A file that differs from the later of what the copy read and what this process wrote was changed by another writer, such
// as an agent's own tools, git or a sync tool. The editor checks for that before it shows the copy again and before it saves
// over the files, and Save All leaves such a scene's files as they are.
internal static class SceneDiskChanges
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(SceneDiskChanges));
    private static readonly ConditionalWeakTable<Scene, Record> s_records = [];

    // The files as this copy has just read them. A file written since readSince, and not by this process, may hold something
    // else than what the read got, and counts as changed at the next check.
    internal static void Remember(Scene scene, DateTime? readSince = null)
    {
        if (Record.Capture(scene, readSince) is { } record)
            s_records.AddOrUpdate(scene, record);
    }

    // Whether another writer changed, added or deleted a file of the scene since this copy read it or this process wrote it,
    // the files of the copy's own elements included. A copy without a record gets one now and counts as unchanged; files that
    // cannot be listed count as changed, as nothing can tell they are not.
    internal static bool HasChanged(Scene scene)
    {
        if (Record.Capture(scene) is not { } now)
            return s_records.TryGetValue(scene, out _);

        if (!s_records.TryGetValue(scene, out Record? record))
        {
            s_records.AddOrUpdate(scene, now);
            return false;
        }

        return record.Paths.Union(now.Paths).Any(path => record.ChangedTo(path, now.StampOf(path)));
    }

    // Whether another writer changed any of paths, which a save is about to replace, since this copy read it or this process
    // wrote it. Only the scene's own file and element files count. A copy without a record gets one now and counts as
    // unchanged.
    internal static bool HasChanged(Scene scene, IEnumerable<string> paths)
    {
        if (!s_records.TryGetValue(scene, out Record? record))
        {
            Remember(scene);
            return false;
        }

        return paths
            .Select(path => Path.GetFullPath(path))
            .Where(path => IsFileOf(scene, record, path))
            .Any(path => record.ChangedTo(path, FileStamp.Of(path)));
    }

    // The scene's own file and its element files: those the copy read, whatever their extension, and new .belm files.
    private static bool IsFileOf(Scene scene, Record record, string fullPath) =>
        scene.Uri is { IsFile: true } uri
        && (
            fullPath == Path.GetFullPath(uri.LocalPath)
            || record.Holds(fullPath)
            || fullPath.EndsWith(".belm", StringComparison.OrdinalIgnoreCase)
        );

    private sealed class Record(long sequence, Dictionary<string, FileStamp> files)
    {
        // No file is ever like this, so the next check finds such a file changed.
        private static readonly FileStamp s_unconfirmed = new(-1, DateTime.MinValue);

        private readonly long _sequence = sequence;
        private readonly Dictionary<string, FileStamp> _files = files;

        internal IEnumerable<string> Paths => _files.Keys;

        internal bool Holds(string path) => _files.ContainsKey(path);

        internal static Record? Capture(Scene scene, DateTime? readSince = null)
        {
            if (scene.Uri is not { IsFile: true } uri)
                return null;

            // Numbered before the files are listed: a write numbered later may have reached the disk after the listing.
            long sequence = OwnFileWrites.NextSequence();
            try
            {
                string sceneFile = Path.GetFullPath(uri.LocalPath);
                var files = new Dictionary<string, FileStamp>(StringComparer.Ordinal)
                {
                    [sceneFile] = FileStamp.Of(sceneFile),
                };
                foreach (string path in scene.FindElementFiles())
                    files[path] = FileStamp.Of(path);

                // The files of the copy's own elements, which a read can bring in through patterns the copy's own miss.
                foreach (Element element in scene.Children.ToArray())
                {
                    if (
                        element.Uri is { IsFile: true } elementUri
                        && Path.GetFullPath(elementUri.LocalPath) is var path
                        && !files.ContainsKey(path)
                    )
                    {
                        files[path] = FileStamp.Of(path);
                    }
                }

                if (readSince is { } since)
                {
                    // A last write after the listing comes from another clock, as a copy from another machine keeps, and
                    // says nothing about the read.
                    DateTime listed = DateTime.UtcNow;
                    foreach ((string path, FileStamp stamp) in files.ToArray())
                    {
                        if (
                            stamp.LastWriteUtc >= since
                            && stamp.LastWriteUtc <= listed
                            && OwnFileWrites.Last(path)?.Stamp != stamp
                        )
                            files[path] = s_unconfirmed;
                    }
                }

                return new Record(sequence, files);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A copy whose files cannot be listed goes unchecked rather than kept from loading or saving.
                s_logger.LogWarning(ex, "Could not list the files of scene {SceneFile}.", uri.LocalPath);
                return null;
            }
        }

        // The file at path as the listing found it, or as it is now where the listing did not reach.
        internal FileStamp StampOf(string path) =>
            _files.TryGetValue(path, out FileStamp stamp) ? stamp : FileStamp.Of(path);

        // Whether the file at path, now as stamp says, differs from the later of what this copy read and what this process
        // last wrote of it.
        internal bool ChangedTo(string path, FileStamp stamp)
        {
            FileStamp expected =
                OwnFileWrites.Last(path) is { } written && written.Sequence > _sequence
                    ? written.Stamp
                    : _files.GetValueOrDefault(path);
            return stamp != expected;
        }
    }
}
