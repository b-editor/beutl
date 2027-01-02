using Beutl.Editor.Services;
using Beutl.NodeGraph.Nodes.Group;

namespace Beutl.Editor.Components.FileBrowserTab.Services;

// The templates of group nodes. Their folder is beside the one of the other templates on the disk, where settings sync and
// other versions look for it, and is listed inside that one.
internal static class NodeTemplateFolder
{
    private static string FullPath => Normalize(GroupNodeTemplates.Default.Directory);

    private static string Parent => Normalize(BeutlEnvironment.GetTemplatesDirectoryPath());

    public static bool Is(string path) => IsSame(Normalize(path), FullPath);

    public static bool IsTemplate(string filePath)
        => string.Equals(Path.GetExtension(filePath), ".json", StringComparison.OrdinalIgnoreCase)
           && Path.GetDirectoryName(Path.GetFullPath(filePath)) is { } directory && Is(directory);

    // Null for a folder that it is not listed in, and while there are no such templates.
    public static DirectoryInfo? FindIn(string directory)
        => IsSame(Normalize(directory), Parent) && new DirectoryInfo(FullPath) is { Exists: true } folder && folder.EnumerateFiles("*.json").Any()
            ? folder
            : null;

    // The folder that a folder is listed in.
    public static string? GetParent(string directory)
        => Is(directory) ? Parent : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory));

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsSame(string path, string other) => string.Equals(path, other, PathBoundary.Comparison);
}
