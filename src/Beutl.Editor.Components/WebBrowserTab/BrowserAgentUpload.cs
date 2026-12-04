namespace Beutl.Editor.Components.WebBrowserTab;

/// <summary>The files an agent wants to give to a page, as the user is asked about them.</summary>
/// <param name="Site">The site whose page gets them.</param>
/// <param name="Paths">Where the files that are not the project's own are, with links followed.</param>
internal sealed record BrowserAgentUpload(string Site, IReadOnlyList<string> Paths)
{
    private static readonly Environment.SpecialFolder[] s_sharedFolders =
    [
        Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments,
        Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyPictures
    ];

    /// <summary>
    /// Whether a file is the project's own: in its folder and not hidden there. A project saved right in a folder that
    /// holds everything else too, such as the user's documents, has no folder of its own.
    /// </summary>
    internal static bool IsProjectFile(string path, string? projectDirectory)
    {
        if (projectDirectory is null) return false;
        string root = FilePathComparison.ResolveCanonicalPath(projectDirectory);
        foreach (Environment.SpecialFolder folder in s_sharedFolders)
        {
            if (Environment.GetFolderPath(folder) is { Length: > 0 } shared
                && GetPartsWithin(root, FilePathComparison.ResolveCanonicalPath(shared)) is not null)
            {
                return false;
            }
        }

        return GetPartsWithin(root, path) is { Length: > 0 } parts && !parts.Any(part => part.StartsWith('.'));
    }

    // The folders and the name below root, none for root itself, or null for a path that is elsewhere.
    private static string[]? GetPartsWithin(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        if (relative == ".") return [];
        string[] parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.IsPathRooted(relative) || parts[0] == ".." ? null : parts;
    }
}
