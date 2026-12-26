using Beutl.Api.Services;

namespace Beutl.Editor.Services;

/// <summary>
/// Templates arranged by the directories that hold them, for a menu that offers one submenu per directory.
/// </summary>
internal sealed class ObjectTemplateFolder
{
    private readonly List<ObjectTemplateFolder> _folders = [];
    private readonly List<ObjectTemplateItem> _templates = [];

    private ObjectTemplateFolder(string name)
    {
        Name = name;
    }

    /// <summary>
    /// The directory's name, or the store's name of the package that installed it. Empty for the root.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The directories below this one that hold a template at any depth, ordered by name.
    /// </summary>
    public IReadOnlyList<ObjectTemplateFolder> Folders => _folders;

    /// <summary>
    /// The templates directly in this directory, in the order they were given.
    /// </summary>
    public IReadOnlyList<ObjectTemplateItem> Templates => _templates;

    public static ObjectTemplateFolder Create(
        ObjectTemplateService service,
        IEnumerable<ObjectTemplateItem> templates
    ) => Create(service.DirectoryPath, templates, PackageInstaller.FindDataPackageDisplayName);

    /// <param name="findDisplayName">
    /// Returns the name to show for a directory in place of its own, or null to keep the directory's name.
    /// </param>
    public static ObjectTemplateFolder Create(
        string rootDirectory,
        IEnumerable<ObjectTemplateItem> templates,
        Func<string, string?> findDisplayName
    )
    {
        var root = new ObjectTemplateFolder(string.Empty);
        var folders = new Dictionary<string, ObjectTemplateFolder>(StringComparer.Ordinal);
        foreach (ObjectTemplateItem template in templates)
        {
            ObjectTemplateFolder folder = root;
            string directory = rootDirectory;
            foreach (string segment in GetDirectorySegments(rootDirectory, template.FilePath))
            {
                directory = Path.Combine(directory, segment);
                if (!folders.TryGetValue(directory, out ObjectTemplateFolder? child))
                {
                    child = new ObjectTemplateFolder(findDisplayName(directory) ?? segment);
                    folders.Add(directory, child);
                    folder._folders.Add(child);
                }

                folder = child;
            }

            folder._templates.Add(template);
        }

        foreach (ObjectTemplateFolder folder in folders.Values.Append(root))
        {
            folder._folders.Sort((x, y) => StringComparer.OrdinalIgnoreCase.Compare(x.Name, y.Name));
        }

        return root;
    }

    /// <summary>
    /// The first directory that offers a choice: one holding a template, or more than one directory.
    /// </summary>
    /// <remarks>
    /// Templates that all share one directory have nothing to be told apart by, so a menu lists them at
    /// its top instead of behind a chain of single submenus.
    /// </remarks>
    public ObjectTemplateFolder SkipSingleFolders()
    {
        ObjectTemplateFolder folder = this;
        while (folder._templates.Count == 0 && folder._folders.Count == 1)
        {
            folder = folder._folders[0];
        }

        return folder;
    }

    /// <summary>
    /// Every template with the names of the directories that lead to it, joined by " / ", or null for
    /// a template of this directory.
    /// </summary>
    public IEnumerable<(ObjectTemplateItem Template, string? Path)> Flatten() => Flatten(null);

    private IEnumerable<(ObjectTemplateItem Template, string? Path)> Flatten(string? path)
    {
        foreach (ObjectTemplateFolder folder in _folders)
        {
            foreach (
                (ObjectTemplateItem, string?) item in folder.Flatten(
                    path is null ? folder.Name : $"{path} / {folder.Name}"
                )
            )
                yield return item;
        }

        foreach (ObjectTemplateItem template in _templates)
            yield return (template, path);
    }

    // A template that is not a file below the root, such as one not saved yet, belongs to the root.
    private static string[] GetDirectorySegments(string rootDirectory, string? filePath)
    {
        if (Path.GetDirectoryName(filePath) is not { Length: > 0 } directory)
            return [];

        string relative = Path.GetRelativePath(rootDirectory, directory);
        if (relative == "." || Path.IsPathRooted(relative))
            return [];

        string[] segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries
        );
        return segments.Contains("..") ? [] : segments;
    }
}
