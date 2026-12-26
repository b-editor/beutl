using System.Diagnostics.CodeAnalysis;
using Beutl.IO;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor;

// Moves the file references of a loaded project when the location of a shared media folder changes, so the project
// keeps showing its media without rewriting the files it was saved in.
internal static class SharedMediaFolderRelocation
{
    internal static IReadOnlyDictionary<string, string> Relocate(
        Project project,
        SharedMediaFolders previous,
        SharedMediaFolders current,
        HistoryManager? history = null
    )
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);

        var scenes = new List<Scene>();
        var sceneSet = new HashSet<Scene>(ReferenceEqualityComparer.Instance);
        var sources = new List<IFileSource>();
        var sourceSet = new HashSet<IFileSource>(ReferenceEqualityComparer.Instance);
        CoreSerializer.Visit(project, visit =>
        {
            if (visit.Value is Scene scene && sceneSet.Add(scene))
                scenes.Add(scene);
            if (visit.Value is IFileSource source && sourceSet.Add(source))
                sources.Add(source);
            return false;
        });

        string? projectFolder = project.Uri is { IsFile: true } projectUri
            ? Path.GetDirectoryName(projectUri.LocalPath)
            : null;
        var moved = new Dictionary<string, string>(StringComparer.Ordinal);
        IDisposable? suppression = history?.SuppressRecording();
        try
        {
            try
            {
                MoveSources(sources, projectFolder, previous, current, moved);
            }
            finally
            {
                MoveFingerprints(scenes, moved);
            }
        }
        finally
        {
            suppression?.Dispose();
        }

        return moved;
    }

    // Re-reads the sources under a folder that has just arrived, so open projects load their media from it without
    // rewriting their references, which already point into the folder.
    internal static void Reload(Project project, string location, HistoryManager? history = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(location);

        var sources = new List<IFileSource>();
        var sourceSet = new HashSet<IFileSource>(ReferenceEqualityComparer.Instance);
        CoreSerializer.Visit(project, visit =>
        {
            if (visit.Value is IFileSource source && sourceSet.Add(source))
                sources.Add(source);
            return false;
        });

        string? projectFolder = project.Uri is { IsFile: true } projectUri
            ? Path.GetDirectoryName(projectUri.LocalPath)
            : null;
        IDisposable? suppression = history?.SuppressRecording();
        try
        {
            foreach (IFileSource source in sources)
            {
                if (!TryGetFilePath(source, out Uri? uri))
                    continue;

                string path = uri.LocalPath;
                if (projectFolder is not null && SharedMediaFolders.IsBelow(projectFolder, path))
                    continue;
                if (!SharedMediaFolders.IsBelow(location, path))
                    continue;

                try
                {
                    ResourceRelocationService.RelinkFileSource(source, source.Uri);
                }
                catch (Exception)
                {
                    // A source this folder still lacks stays as it was; the rest of the folder reloads.
                }
            }
        }
        finally
        {
            suppression?.Dispose();
        }
    }

    private static void MoveSources(
        IEnumerable<IFileSource> sources,
        string? projectFolder,
        SharedMediaFolders previous,
        SharedMediaFolders current,
        Dictionary<string, string> moved
    )
    {
        foreach (IFileSource source in sources)
        {
            if (!TryGetFilePath(source, out Uri? oldUri))
                continue;

            string oldPath = oldUri.LocalPath;
            if (projectFolder is not null && SharedMediaFolders.IsBelow(projectFolder, oldPath))
                continue;
            if (!previous.TryGetFolder(oldPath, out string? name, out string? oldLocation))
                continue;

            string newLocation = current.GetLocation(name);
            if (
                string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldLocation)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(newLocation)),
                    PathBoundary.Comparison
                )
            )
            {
                continue;
            }

            string relative = Path.GetRelativePath(oldLocation, oldPath);
            Uri newUri = UriHelper.CreateFromPath(Path.Combine(newLocation, relative));
            try
            {
                ResourceRelocationService.RelinkFileSource(source, newUri);
            }
            catch (Exception)
            {
                // A model the new folder lacks takes the new path before its read fails. It is missing there, as
                // any file the folder lacks, and the rest of the folder still moves.
                if (!TryGetFilePath(source, out Uri? reached) || reached != newUri)
                    throw;
            }

            moved[oldUri.AbsoluteUri] = newUri.AbsoluteUri;
        }
    }

    private static void MoveFingerprints(IEnumerable<Scene> scenes, IReadOnlyDictionary<string, string> moved)
    {
        if (moved.Count == 0)
            return;
        foreach (Scene scene in scenes)
        {
            if (scene.MediaFingerprints.Count == 0)
                continue;
            Dictionary<string, MediaFileFingerprint>? updated = null;
            foreach ((string key, MediaFileFingerprint fingerprint) in scene.MediaFingerprints)
            {
                if (!moved.TryGetValue(key, out string? newKey))
                    continue;
                updated ??= new Dictionary<string, MediaFileFingerprint>(
                    scene.MediaFingerprints,
                    StringComparer.Ordinal
                );
                updated.Remove(key);
                updated[newKey] = fingerprint;
            }

            if (updated is not null)
                scene.SetMediaFingerprints(updated);
        }
    }

    // A source that was never given a file, such as one a recovery kept, throws for its Uri.
    private static bool TryGetFilePath(IFileSource source, [NotNullWhen(true)] out Uri? uri)
    {
        try
        {
            uri = source.Uri;
        }
        catch (InvalidOperationException)
        {
            uri = null;
            return false;
        }

        return uri is { IsFile: true };
    }
}
