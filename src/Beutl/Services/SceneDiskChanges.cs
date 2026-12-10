using System.Runtime.CompilerServices;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Services;

// What each loaded copy of a scene last read of its files: the scene's own file and the element files of its folder, which
// a scene loads by the pattern **/*.belm. A file that is neither as the copy read it nor as this process last wrote it was
// changed by another writer, such as an agent's own tools, git or a sync tool. The editor checks for that before it shows
// the copy again and before it saves over the files.
internal static class SceneDiskChanges
{
    private static readonly ConditionalWeakTable<Scene, Record> s_records = [];

    // The files as this copy has just read them.
    internal static void Remember(Scene scene)
    {
        if (Record.Capture(scene) is { } record)
            s_records.AddOrUpdate(scene, record);
    }

    // Whether another writer changed, added or deleted a file of the scene since this copy read them. A copy without a record
    // gets one now and counts as unchanged.
    internal static bool HasChanged(Scene scene)
    {
        if (Record.Capture(scene) is not { } now)
            return false;

        if (s_records.TryGetValue(scene, out Record? record))
            return record.ChangedIn(now);

        s_records.AddOrUpdate(scene, now);
        return false;
    }

    // Whether another writer changed any of paths, which a save is about to replace, since this copy read them. Only the
    // scene's own file and element files count. A copy without a record gets one now and counts as unchanged.
    internal static bool HasChanged(Scene scene, IEnumerable<string> paths)
    {
        if (!s_records.TryGetValue(scene, out Record? record))
        {
            Remember(scene);
            return false;
        }

        return paths.Where(path => IsFileOf(scene, path)).Any(path => record.ChangedTo(path, FileStamp.Of(path)));
    }

    private static bool IsFileOf(Scene scene, string path)
        => scene.Uri is { IsFile: true } uri
           && (path == uri.LocalPath || path.EndsWith(".belm", StringComparison.OrdinalIgnoreCase));

    private sealed class Record(Dictionary<string, FileStamp> files)
    {
        private readonly Dictionary<string, FileStamp> _files = files;

        internal static Record? Capture(Scene scene)
        {
            if (scene.Uri is not { IsFile: true } uri)
                return null;

            string sceneFile = uri.LocalPath;
            var files = new Dictionary<string, FileStamp>(StringComparer.Ordinal) { [sceneFile] = FileStamp.Of(sceneFile) };
            if (Path.GetDirectoryName(sceneFile) is { } directory && Directory.Exists(directory))
            {
                foreach (string path in Directory.EnumerateFiles(directory, "*.belm", SearchOption.AllDirectories))
                    files[path] = FileStamp.Of(path);
            }

            return new Record(files);
        }

        // Whether the file at path, now as stamp says, is neither as this copy read it nor as this process last wrote it.
        internal bool ChangedTo(string path, FileStamp stamp)
            => _files.GetValueOrDefault(path) != stamp && !OwnFileWrites.Left(path, stamp);

        internal bool ChangedIn(Record now)
            => _files.Keys.Union(now._files.Keys).Any(path => ChangedTo(path, now._files.GetValueOrDefault(path)));
    }
}
