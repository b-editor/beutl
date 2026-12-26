using Beutl.Editor;
using Beutl.IO;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.Helpers;

internal static class UnsavedSceneStorage
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(UnsavedSceneStorage));

    public static string GetDirectory(Guid sceneId) =>
        Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "tmp", "unsaved", sceneId.ToString("N"));

    public static string GetElementDirectory(Guid sceneId) => Path.Combine(GetDirectory(sceneId), "elements");

    // Where saving an unsaved scene moves the files it owns, beside the scene file. Files from cloud storage go
    // there directly once the scene is saved.
    public static string GetResourceDirectoryIn(string sceneDirectory) =>
        Path.Combine(sceneDirectory, "resources", "storage");

    public static void Cleanup(Guid sceneId)
    {
        string directory = GetDirectory(sceneId);
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(
                ex,
                "Failed to remove temporary resources owned by scene {SceneId} from {Path}.",
                sceneId,
                directory
            );
        }
    }

    internal sealed class SaveRelocation
    {
        private static readonly ILogger s_logger = Log.CreateLogger<SaveRelocation>();
        private readonly Scene _scene;
        private readonly List<ElementRehome> _elements;
        private readonly List<ResourceRehome> _resources;

        // Whether this save moves anything, which changes what the elements save.
        public bool MovesFiles => _elements.Count > 0 || _resources.Count > 0;

        public SaveRelocation(Scene scene, Uri sceneUri)
        {
            _scene = scene;
            string directory = GetDirectory(scene.Id.Value);
            // A scene saved before owns nothing here, and resolving every path of a large one takes seconds. An element
            // of an unsaved scene takes only its URI until this save writes its file, so the folder need not exist yet.
            string prefix = directory + Path.DirectorySeparatorChar;
            if (
                !Directory.Exists(directory)
                && !scene.Children.Any(element =>
                    element.Uri is { IsFile: true } uri
                    && uri.LocalPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                _elements = [];
                _resources = [];
                return;
            }

            // Share directory indexes only while preparing this save; the next save needs
            // a fresh snapshot to observe filesystem changes.
            var paths = FilePathComparison.CreateResolutionContext();
            // Resolve the owned root strictly, so ownership lookups can skip listing the
            // ancestors of referenced files that the user can traverse but not list.
            string ownedRoot = paths.ResolveCanonicalPath(directory);
            _elements = CreateElementRehomes(scene, sceneUri, paths, ownedRoot);
            _resources = CreateResourceRehomes(scene, sceneUri, paths, ownedRoot);
        }

        // The save's storage write transaction owns every copy and sidecar written here, and
        // removes them if the save fails.
        public void Apply()
        {
            if (StorageWriteTransaction.Current is null)
            {
                throw new InvalidOperationException(
                    "Relocating unsaved scene storage requires an active storage write transaction."
                );
            }

            foreach (ResourceRehome rehome in _resources)
            {
                CopyFileAtomically(rehome.Original.LocalPath, rehome.Destination.LocalPath);
            }
            foreach (ResourceRehome rehome in _resources)
            {
                foreach ((IFileSource source, _) in rehome.Sources)
                    source.ReadFrom(rehome.Destination);
            }
            foreach (ElementRehome rehome in _elements)
            {
                CoreSerializer.StoreToUri(rehome.Element, rehome.Destination);
            }
        }

        // Points sources and elements back at their original files. Call it before rolling the
        // transaction back, so nothing still references a copy that is about to be removed.
        public void Rollback()
        {
            foreach (ResourceRehome rehome in _resources)
            {
                foreach ((IFileSource source, Uri original) in rehome.Sources)
                {
                    try
                    {
                        source.ReadFrom(original);
                    }
                    catch (Exception ex)
                    {
                        s_logger.LogWarning(ex, "Failed to restore a resource URI after save failed.");
                    }
                }
            }
            foreach (ElementRehome rehome in _elements)
            {
                rehome.Element.Uri = rehome.Original;
            }
        }

        public void Commit()
        {
            foreach (ElementRehome rehome in _elements)
                TryDelete(rehome.Original.LocalPath);
            // Distinct source instances in undo/redo may still reference the original resource.
            // The editor's terminal cleanup removes these copies when history is retired.
            TryPruneDirectories(GetDirectory(_scene.Id.Value));
        }

        private static List<ElementRehome> CreateElementRehomes(
            Scene scene,
            Uri sceneUri,
            FilePathComparison.ResolutionContext paths,
            string ownedRoot
        )
        {
            var result = new List<ElementRehome>();
            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Element element in scene.Children)
            {
                if (
                    element.Uri is not { IsFile: true } original
                    || !paths.IsSameOrDescendantOfCanonicalRoot(ownedRoot, original.LocalPath, out _)
                )
                {
                    continue;
                }

                Uri destination;
                do
                {
                    destination = RandomFileNameGenerator.GenerateUri(sceneUri, EditorConstants.ElementFileExtension);
                } while (!destinations.Add(destination.LocalPath));

                result.Add(new ElementRehome(element, original, destination));
            }
            return result;
        }

        private static List<ResourceRehome> CreateResourceRehomes(
            Scene scene,
            Uri sceneUri,
            FilePathComparison.ResolutionContext paths,
            string ownedRoot
        )
        {
            string destinationDirectory = GetResourceDirectoryIn(Path.GetDirectoryName(sceneUri.LocalPath)!);
            var groups = new Dictionary<string, List<(IFileSource Source, Uri Original)>>(StringComparer.Ordinal);
            var seen = new HashSet<IFileSource>(ReferenceEqualityComparer.Instance);
            foreach (
                IFileSource source in scene.Children.SelectMany(element =>
                    ProxySourceEnumerator.EnumerateFileSources(element)
                )
            )
            {
                if (!seen.Add(source))
                    continue;

                Uri original;
                try
                {
                    original = source.Uri;
                }
                catch (InvalidOperationException)
                {
                    continue;
                }

                if (
                    !original.IsFile
                    || !paths.IsSameOrDescendantOfCanonicalRoot(ownedRoot, original.LocalPath, out string identity)
                )
                    continue;

                if (!groups.TryGetValue(identity, out List<(IFileSource Source, Uri Original)>? sources))
                {
                    sources = [];
                    groups.Add(identity, sources);
                }
                sources.Add((source, original));
            }

            // Reserve new names conservatively; unlike existing sources, these files have no
            // filesystem identity yet. An extra suffix is safe on case-sensitive volumes too.
            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<ResourceRehome>(groups.Count);
            foreach ((string sourcePath, List<(IFileSource Source, Uri Original)> sources) in groups)
            {
                if (!File.Exists(sourcePath))
                    throw new FileNotFoundException("An unsaved scene resource is missing.", sourcePath);

                Directory.CreateDirectory(destinationDirectory);
                string destination = GetUniqueDestination(
                    destinationDirectory,
                    Path.GetFileName(sourcePath),
                    destinations
                );
                result.Add(
                    new ResourceRehome(
                        UriHelper.CreateFromPath(sourcePath),
                        UriHelper.CreateFromPath(destination),
                        sources
                    )
                );
            }
            return result;
        }

        private static string GetUniqueDestination(string directory, string fileName, ISet<string> reserved)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);
            for (int suffix = 0; ; suffix++)
            {
                string candidateName = suffix == 0 ? fileName : $"{stem}-{suffix}{extension}";
                string candidate = Path.Combine(directory, candidateName);
                if (!File.Exists(candidate) && reserved.Add(candidate))
                    return candidate;
            }
        }

        private static void CopyFileAtomically(string source, string destination)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            string temporary = $"{destination}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(source, temporary, overwrite: false);
                StorageWriteTransaction.MoveIntoPlace(temporary, destination, overwrite: false);
            }
            catch
            {
                TryDelete(temporary);
                throw;
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                s_logger.LogWarning(ex, "Failed to remove obsolete unsaved-scene file {Path}.", path);
            }
        }

        private static void TryPruneDirectories(string root)
        {
            try
            {
                if (!Directory.Exists(root))
                    return;

                foreach (
                    string directory in Directory
                        .EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                        .OrderByDescending(path => path.Length)
                )
                {
                    if (!Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
                if (!Directory.EnumerateFileSystemEntries(root).Any())
                    Directory.Delete(root);
            }
            catch (Exception ex)
            {
                s_logger.LogWarning(ex, "Failed to prune unsaved-scene storage {Path}.", root);
            }
        }

        private sealed record ElementRehome(Element Element, Uri Original, Uri Destination);

        private sealed record ResourceRehome(
            Uri Original,
            Uri Destination,
            IReadOnlyList<(IFileSource Source, Uri Original)> Sources
        );
    }
}
