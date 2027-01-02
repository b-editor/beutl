using Beutl.Editor.VersionControl;

namespace Beutl.Editor;

internal sealed class ProjectAssetPaths
{
    private readonly Project _project;
    // The folder as the project was opened, when that is another way to it, such as through a link.
    private readonly string? _openedRoot;

    internal ProjectAssetPaths(Project project)
    {
        _project = project;
        ProjectFile = FilePathComparison.ResolveCanonicalPath(project.Uri!.LocalPath);
        string opened = Path.GetDirectoryName(Path.GetFullPath(project.Uri.LocalPath))!;
        if (!string.Equals(opened, Root, StringComparison.Ordinal)
            && string.Equals(FilePathComparison.ResolveCanonicalPath(opened), Root, StringComparison.Ordinal))
            _openedRoot = opened;
    }

    internal string ProjectFile { get; }
    internal string Root => Path.GetDirectoryName(ProjectFile)!;
    internal string Resources => Path.Combine(Root, "resources");
    internal string Trash => Path.Combine(Root, EditorConstants.BeutlFolder, "asset-trash", _project.Id.Value.ToString("N"));

    internal bool IsInside(string path) => IsBelow(Root, FromOpenedRoot(path));

    // The same place below the folder as the project was opened, so that documents refer to it relatively.
    internal string ToOpenedRoot(string path)
        => _openedRoot != null && IsBelow(Root, path) ? Path.Combine(_openedRoot, Path.GetRelativePath(Root, path)) : path;

    // Only the way to the folder is replaced: links below it stay in the path and are found there.
    private string FromOpenedRoot(string path)
        => _openedRoot != null && !IsBelow(Root, path) && IsBelow(_openedRoot, path)
            ? Path.Combine(Root, Path.GetRelativePath(_openedRoot, path)) : path;

    internal bool IsSharedMedia(string path)
        => _project.SharedMediaFolders.TryGetFolder(path, out _, out _);

    internal bool IsWritable(string path)
    {
        string given = path;
        path = FromOpenedRoot(path);
        if (!IsBelow(Root, path) || !FilePathComparison.IsSameOrDescendantCanonicalPath(Root, FilePathComparison.ResolveCanonicalPath(given)))
            return false;
        string relative = Path.GetRelativePath(Root, path);
        string current = Root;
        string[] components = relative.Split(Path.DirectorySeparatorChar);
        for (int index = 0; index < components.Length; index++)
        {
            current = Path.Combine(current, components[index]);
            FileAttributes? attributes = GetAttributes(current);
            if (attributes == null) break;
            if ((attributes.Value & FileAttributes.ReparsePoint) != 0) return false;
            if (index < components.Length - 1 && (attributes.Value & FileAttributes.Directory) == 0) return false;
        }

        return true;
    }

    internal void RequireWritable(string path)
    {
        if (!IsWritable(path)) throw new IOException($"The path is outside the project or passes through a link: {path}");
    }

    internal static bool IsBelow(string directory, string path)
    {
        string relative = Path.GetRelativePath(directory, path);
        return relative != "." && relative != ".." && !Path.IsPathRooted(relative)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static FileAttributes? GetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static IEnumerable<string> EnumerateFiles(string directory, CancellationToken token)
    {
        var pending = new Stack<string>();
        if (Directory.Exists(directory)) pending.Push(directory);
        while (pending.TryPop(out string? current))
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(current))
            {
                token.ThrowIfCancellationRequested();
                if (GetAttributes(path) is not { } attributes || attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (!attributes.HasFlag(FileAttributes.Directory))
                {
                    if (!ProjectPathRules.IsTemporaryFile(path)) yield return path;
                    continue;
                }

                string name = Path.GetFileName(path);
                if (!ProjectPathRules.IsStateFolderName(name) && !name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    pending.Push(path);
            }
        }
    }
}
