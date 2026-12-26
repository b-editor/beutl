using System.Text.Json.Nodes;
using Beutl.Language;
using Beutl.ProjectSystem;

namespace Beutl.Editor.VersionControl.Changes;

// Turns the files that differ between two versions of a project into edits, grouped by scene and element. Element
// files are compared as JSON; nothing is loaded into live objects.
internal sealed class ProjectChangeDetector
{
    public ProjectChangeSet Detect(
        ProjectFileSnapshot oldSide,
        ProjectFileSnapshot newSide,
        ProjectChangeContext context,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(oldSide);
        ArgumentNullException.ThrowIfNull(newSide);
        ArgumentNullException.ThrowIfNull(context);

        var otherFiles = new List<OtherFileChange>();
        var oldElements = new List<ElementFile>();
        var newElements = new List<ElementFile>();
        var sceneFiles = new List<(string Path, JsonObject? Old, JsonObject? New)>();
        foreach (string path in GetPaths(oldSide, newSide))
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[]? oldBytes = oldSide.Files.GetValueOrDefault(path);
            byte[]? newBytes = newSide.Files.GetValueOrDefault(path);
            if (oldBytes is not null && newBytes is not null && oldBytes.AsSpan().SequenceEqual(newBytes))
            {
                continue;
            }

            FileChangeStatus status =
                oldBytes is null ? FileChangeStatus.Added
                : newBytes is null ? FileChangeStatus.Deleted
                : FileChangeStatus.Modified;
            if (HasExtension(path, EditorConstants.SceneFileExtension))
            {
                JsonObject? oldScene = oldBytes is null ? null : PersistedJson.TryParseProjectFile(oldBytes);
                JsonObject? newScene = newBytes is null ? null : PersistedJson.TryParseProjectFile(newBytes);
                if ((oldBytes is not null && oldScene is null) || (newBytes is not null && newScene is null))
                {
                    otherFiles.Add(new OtherFileChange(path, status, IsText: true));
                }
                else
                {
                    sceneFiles.Add((path, oldScene, newScene));
                }

                continue;
            }

            if (!HasExtension(path, EditorConstants.ElementFileExtension))
            {
                otherFiles.Add(new OtherFileChange(path, status, IsText(path)));
                continue;
            }

            ElementFile? oldFile = oldBytes is null ? null : ElementFile.TryRead(path, oldBytes);
            ElementFile? newFile = newBytes is null ? null : ElementFile.TryRead(path, newBytes);
            if ((oldBytes is not null && oldFile is null) || (newBytes is not null && newFile is null))
            {
                // A side that is not an element file, such as one with a merge conflict in it, is shown as a file.
                otherFiles.Add(new OtherFileChange(path, status, IsText: true));
                continue;
            }

            if (oldFile is not null)
                oldElements.Add(oldFile);
            if (newFile is not null)
                newElements.Add(newFile);
        }

        var elements = new List<ElementChanges>();
        foreach ((ElementFile? oldFile, ElementFile? newFile) in PairById(oldElements, newElements))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ElementChangeClassifier.Classify(oldFile, newFile) is { } changes)
            {
                elements.Add(changes);
            }
        }

        var lookup = new ElementFileLookup(oldSide, newSide, ByPath(oldElements), ByPath(newElements));
        var sceneItems = new Dictionary<string, IReadOnlyList<ProjectChange>>(StringComparer.Ordinal);
        List<SceneDescriptor> scenes = [.. context.Scenes];
        var knownScenes = context
            .Scenes.Select(scene => NormalizePath(scene.ScenePath))
            .ToHashSet(StringComparer.Ordinal);
        foreach ((string path, JsonObject? oldScene, JsonObject? newScene) in sceneFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A scene the project does not list, such as one a later version removed, groups its own elements.
            if (knownScenes.Add(path))
            {
                scenes.Add(new SceneDescriptor(path, GetSceneName(path, newScene ?? oldScene)));
            }

            if (
                oldScene is not null
                && newScene is not null
                && SceneChangeClassifier.Classify(oldScene, newScene, path, lookup) is { Count: > 0 } items
            )
            {
                sceneItems[path] = items;
            }
        }

        var wholeSceneStatuses = new Dictionary<string, FileChangeStatus>(StringComparer.Ordinal);
        foreach ((string path, JsonObject? oldScene, JsonObject? newScene) in sceneFiles)
        {
            if (oldScene is null && newScene is not null)
            {
                wholeSceneStatuses[path] = FileChangeStatus.Added;
            }
            else if (oldScene is not null && newScene is null)
            {
                wholeSceneStatuses[path] = FileChangeStatus.Deleted;
            }
        }

        return new ProjectChangeSet(GroupByScene(elements, scenes, sceneItems, wholeSceneStatuses), otherFiles);
    }

    private static Dictionary<string, ElementFile> ByPath(List<ElementFile> files)
    {
        var byPath = new Dictionary<string, ElementFile>(StringComparer.Ordinal);
        foreach (ElementFile file in files)
        {
            byPath.TryAdd(file.Path, file);
        }

        return byPath;
    }

    private static string GetSceneName(string path, JsonObject? scene) =>
        scene is not null && PersistedJson.GetString(scene, nameof(Scene.Name)) is { Length: > 0 } name
            ? name
            : Path.GetFileNameWithoutExtension(path);

    private static string NormalizePath(string path) => path.Replace('\\', '/');

    // The paths that exist on either side, in ordinal order.
    private static SortedSet<string> GetPaths(ProjectFileSnapshot oldSide, ProjectFileSnapshot newSide)
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach ((string path, byte[]? bytes) in oldSide.Files)
        {
            if (bytes is not null)
                paths.Add(path);
        }

        foreach ((string path, byte[]? bytes) in newSide.Files)
        {
            if (bytes is not null)
                paths.Add(path);
        }

        return paths;
    }

    // Scene and element files, which are compared as documents.
    internal static bool IsDocument(string path) =>
        HasExtension(path, EditorConstants.SceneFileExtension)
        || HasExtension(path, EditorConstants.ElementFileExtension);

    private static bool HasExtension(string path, string extension) =>
        path.Length > extension.Length
        && path[^(extension.Length + 1)] == '.'
        && path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    // Fallback when the caller has no classification from Git.
    internal static bool IsText(string path)
    {
        string name = path[(path.LastIndexOf('/') + 1)..];
        return ProjectPathRules.DocumentExtensions.Any(extension =>
                name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            )
            || name.EndsWith(ProjectColorPaletteFile.Suffix, StringComparison.Ordinal)
            || name is MediaFingerprintFile.FileName or ".gitignore" or ".gitattributes";
    }

    // Pairs the element files of the two sides by the element's Id, so a renamed file pairs with its former name.
    // Files that share an Id on one side, as copies made outside Beutl do, pair by path first.
    private static IEnumerable<(ElementFile? Old, ElementFile? New)> PairById(
        List<ElementFile> oldFiles,
        List<ElementFile> newFiles
    )
    {
        ILookup<Guid, ElementFile> oldById = oldFiles.ToLookup(file => file.Id);
        ILookup<Guid, ElementFile> newById = newFiles.ToLookup(file => file.Id);
        foreach (Guid id in oldFiles.Concat(newFiles).Select(file => file.Id).Distinct())
        {
            List<ElementFile> olds = [.. oldById[id]];
            List<ElementFile> news = [.. newById[id]];
            foreach (ElementFile oldFile in olds.ToArray())
            {
                if (news.Find(newFile => newFile.Path == oldFile.Path) is { } samePath)
                {
                    olds.Remove(oldFile);
                    news.Remove(samePath);
                    yield return (oldFile, samePath);
                }
            }

            for (int i = 0; i < Math.Max(olds.Count, news.Count); i++)
            {
                yield return (i < olds.Count ? olds[i] : null, i < news.Count ? news[i] : null);
            }
        }
    }

    // An element belongs to the scene whose folder is the deepest folder holding its file. Elements under no scene of
    // the context are grouped by their folder, after the scenes.
    private static List<SceneChanges> GroupByScene(
        List<ElementChanges> elements,
        IReadOnlyList<SceneDescriptor> scenes,
        Dictionary<string, IReadOnlyList<ProjectChange>> sceneItems,
        Dictionary<string, FileChangeStatus> wholeSceneStatuses
    )
    {
        string[] sceneFolders = scenes.Select(scene => GetFolder(NormalizePath(scene.ScenePath))).ToArray();
        var sceneElements = new List<ElementChanges>?[scenes.Count];
        var folderElements = new SortedDictionary<string, List<ElementChanges>>(StringComparer.Ordinal);
        foreach (ElementChanges element in elements)
        {
            int scene = FindScene(element.ElementPath, sceneFolders);
            if (scene >= 0)
            {
                (sceneElements[scene] ??= []).Add(element);
            }
            else
            {
                string folder = GetFolder(element.ElementPath);
                if (!folderElements.TryGetValue(folder, out List<ElementChanges>? list))
                {
                    folderElements[folder] = list = [];
                }

                list.Add(element);
            }
        }

        var groups = new List<SceneChanges>();
        for (int i = 0; i < scenes.Count; i++)
        {
            string normalizedPath = NormalizePath(scenes[i].ScenePath);
            IReadOnlyList<ProjectChange> items = sceneItems.GetValueOrDefault(normalizedPath) ?? [];
            if (
                sceneElements[i] is null
                && items.Count == 0
                && wholeSceneStatuses.TryGetValue(normalizedPath, out FileChangeStatus wholeStatus)
            )
            {
                bool added = wholeStatus == FileChangeStatus.Added;
                items =
                [
                    new ProjectChange(
                        added ? ProjectChangeKind.SceneAdded : ProjectChangeKind.SceneRemoved,
                        added ? Strings.VersionChange_SceneAdded : Strings.VersionChange_SceneRemoved,
                        scenes[i].Name,
                        null,
                        null,
                        null,
                        [],
                        null
                    ),
                ];
            }
            if (sceneElements[i] is not null || items.Count > 0)
            {
                groups.Add(new SceneChanges(scenes[i].ScenePath, scenes[i].Name, items, Sort(sceneElements[i] ?? [])));
            }
        }

        foreach ((string folder, List<ElementChanges> list) in folderElements)
        {
            groups.Add(new SceneChanges(folder, folder[(folder.LastIndexOf('/') + 1)..], [], Sort(list)));
        }

        return groups;
    }

    private static int FindScene(string path, string[] sceneFolders)
    {
        int found = -1;
        for (int i = 0; i < sceneFolders.Length; i++)
        {
            string folder = sceneFolders[i];
            bool holds =
                folder.Length == 0
                || (
                    path.Length > folder.Length
                    && path[folder.Length] == '/'
                    && path.StartsWith(folder, StringComparison.Ordinal)
                );
            if (holds && (found < 0 || folder.Length > sceneFolders[found].Length))
            {
                found = i;
            }
        }

        return found;
    }

    private static string GetFolder(string path)
    {
        int separator = path.LastIndexOf('/');
        return separator < 0 ? string.Empty : path[..separator];
    }

    private static List<ElementChanges> Sort(List<ElementChanges> elements) =>
        elements
            .OrderBy(element => element.Start)
            .ThenBy(element => element.Layer)
            .ThenBy(element => element.Name, StringComparer.Ordinal)
            .ThenBy(element => element.ElementId)
            .ToList();
}
