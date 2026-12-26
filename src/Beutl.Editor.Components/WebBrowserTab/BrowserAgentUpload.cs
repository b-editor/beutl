namespace Beutl.Editor.Components.WebBrowserTab;

/// <summary>The files an agent wants to give to a page, as the user is asked about them.</summary>
/// <param name="Site">The site whose page gets them.</param>
/// <param name="Paths">Where the files the user is asked about are, with links followed.</param>
internal sealed record BrowserAgentUpload(string Site, IReadOnlyList<string> Paths)
{
    private static readonly string[] s_mediaExtensions =
    [
        ".mp4",
        ".m4v",
        ".mov",
        ".webm",
        ".mkv",
        ".avi",
        ".mp3",
        ".m4a",
        ".wav",
        ".flac",
        ".ogg",
        ".opus",
        ".aac",
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".webp",
        ".avif",
        ".bmp",
    ];

    /// <summary>
    /// Whether a file is media of the project, which may go without a question: an image, video or sound in the folder
    /// Beutl keeps those in. An agent can make a project anywhere, so what else lies near a project says nothing.
    /// </summary>
    internal static bool IsProjectMedia(string path, string? projectDirectory)
    {
        if (
            projectDirectory is null
            || !s_mediaExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
        )
            return false;
        string project = FilePathComparison.ResolveCanonicalPath(projectDirectory);
        string relative = Path.GetRelativePath(project, path);
        string[] parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return !Path.IsPathRooted(relative)
            && parts is ["resources", _, ..]
            && !parts.Any(part => part.StartsWith('.'));
    }
}
