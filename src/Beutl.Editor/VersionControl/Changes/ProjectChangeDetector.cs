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
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(oldSide);
        ArgumentNullException.ThrowIfNull(newSide);
        ArgumentNullException.ThrowIfNull(context);

        var otherFiles = new List<OtherFileChange>();
        var oldElements = new List<ElementFile>();
        var newElements = new List<ElementFile>();
        foreach (string path in GetPaths(oldSide, newSide))
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[]? oldBytes = oldSide.Files.GetValueOrDefault(path);
            byte[]? newBytes = newSide.Files.GetValueOrDefault(path);
            if (oldBytes is not null && newBytes is not null && oldBytes.AsSpan().SequenceEqual(newBytes))
            {
                continue;
            }

            FileChangeStatus status = oldBytes is null ? FileChangeStatus.Added
                : newBytes is null ? FileChangeStatus.Deleted
                : FileChangeStatus.Modified;
            if (HasExtension(path, EditorConstants.SceneFileExtension))
            {
                // Scene items are not classified yet.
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

            if (oldFile is not null) oldElements.Add(oldFile);
            if (newFile is not null) newElements.Add(newFile);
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

        return new ProjectChangeSet(GroupByScene(elements, context.Scenes), otherFiles);
    }

    // The paths that exist on either side, in ordinal order.
    private static SortedSet<string> GetPaths(ProjectFileSnapshot oldSide, ProjectFileSnapshot newSide)
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach ((string path, byte[]? bytes) in oldSide.Files)
        {
            if (bytes is not null) paths.Add(path);
        }

        foreach ((string path, byte[]? bytes) in newSide.Files)
        {
            if (bytes is not null) paths.Add(path);
        }

        return paths;
    }

    private static bool HasExtension(string path, string extension)
        => path.Length > extension.Length
           && path[^(extension.Length + 1)] == '.'
           && path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    // The files GitCliVersionControlService marks as text in .gitattributes.
    private static bool IsText(string path)
    {
        string name = path[(path.LastIndexOf('/') + 1)..];
        return ProjectPathRules.DocumentExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
               || name.EndsWith(ProjectColorPaletteFile.Suffix, StringComparison.Ordinal)
               || name is MediaFingerprintFile.FileName or ".gitignore" or ".gitattributes";
    }

    // Pairs the element files of the two sides by the element's Id, so a renamed file pairs with its former name.
    // Files that share an Id on one side, as copies made outside Beutl do, pair by path first.
    private static IEnumerable<(ElementFile? Old, ElementFile? New)> PairById(
        List<ElementFile> oldFiles, List<ElementFile> newFiles)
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
    private static List<SceneChanges> GroupByScene(List<ElementChanges> elements, IReadOnlyList<SceneDescriptor> scenes)
    {
        string[] sceneFolders = scenes.Select(scene => GetFolder(scene.ScenePath.Replace('\\', '/'))).ToArray();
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
            if (sceneElements[i] is { } list)
            {
                groups.Add(new SceneChanges(scenes[i].ScenePath, scenes[i].Name, [], Sort(list)));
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
            bool holds = folder.Length == 0
                         || (path.Length > folder.Length
                             && path[folder.Length] == '/'
                             && path.StartsWith(folder, StringComparison.Ordinal));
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

    private static List<ElementChanges> Sort(List<ElementChanges> elements)
        => elements
            .OrderBy(element => element.Start)
            .ThenBy(element => element.Layer)
            .ThenBy(element => element.Name, StringComparer.Ordinal)
            .ThenBy(element => element.ElementId)
            .ToList();
}
