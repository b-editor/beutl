namespace Beutl.Editor;

// The files with what is said in the media of a project, one for each media file, named by what is in the media. They lie beside the project
// and not with the state of this computer, so that they go along in the version history and to other computers: words may have been corrected
// by hand. Beutl.Speech reads and writes them.
internal static class ProjectTranscriptFiles
{
    public const string FolderName = "transcripts";

    // By which they are known wherever only a path is there.
    public const string Suffix = ".transcript.json";

    public static bool IsTranscript(string path) => path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    // Null where a link would have files read and written outside of the project.
    public static string? GetPath(string projectFolder, string key)
    {
        string folder = Path.Combine(projectFolder, FolderName);
        return new DirectoryInfo(folder).LinkTarget == null ? Path.Combine(folder, key + Suffix) : null;
    }

    // In the same order on every computer.
    public static IReadOnlyList<(string Key, string File)> Find(string projectFolder)
    {
        var folder = new DirectoryInfo(Path.Combine(projectFolder, FolderName));
        if (!folder.Exists || folder.LinkTarget != null)
            return [];
        return
        [
            .. folder.EnumerateFiles("*" + Suffix).Where(static file => file.LinkTarget == null)
                .Select(static file => (Key: file.Name[..^Suffix.Length], file.FullName))
                .Where(static file => file.Key.Length > 0 && file.Key.All(char.IsAsciiHexDigitLower))
                .OrderBy(static file => file.Key, StringComparer.Ordinal),
        ];
    }
}
