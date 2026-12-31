namespace Beutl.Editor;

/// <summary>
/// File-extension and folder-name constants shared across the editor projects.
/// Single source of truth so no layer duplicates the literals.
/// </summary>
public static class EditorConstants
{
    public const string ElementFileExtension = "belm";

    public const string SceneFileExtension = "scene";

    public const string ProjectFileExtension = "bep";

    public const string BeutlFolder = ".beutl";

    public const string ViewStateFolder = "view-state";

    // The folder under .beutl that holds the picture the start page shows for a project.
    public const string ThumbnailFolder = "thumbnails";

    // The folder under .beutl beside the project that holds what is said in its media, with what was corrected by hand. Beutl.Speech writes it.
    internal const string TranscriptFolder = "transcripts";

    public const string ProjectPackageExtension = "beutl";

    // The keys of a scene's view state that hold its dock layout: the layout itself, or the built-in layout a new
    // scene opens in. An exported package keeps these and leaves the rest of the view state out.
    internal static readonly string[] DockLayoutViewStateKeys = ["_dockVersion", "DockLayout", "builtin-dock-layout"];

    // A file kept for a project in folder under .beutl beside it, named after the project file with its extension, as a
    // folder can hold several projects, and the scenes there keep view states of their own.
    internal static string GetProjectSidecarPath(string projectFile, string folder, string extension)
        => Path.Combine(
            Path.GetDirectoryName(projectFile) ?? string.Empty,
            BeutlFolder,
            folder,
            Path.GetFileName(projectFile) + extension);

    // Returns the view-state folder path next to the file at uri without touching the filesystem.
    internal static string GetViewStateDirectoryPath(Uri uri)
    {
        return Path.Combine(Path.GetDirectoryName(uri.LocalPath)!, BeutlFolder, ViewStateFolder);
    }

    // Creates, when missing, the view-state folder next to the file at uri and returns its path.
    internal static string GetViewStateDirectory(Uri uri)
    {
        string directory = GetViewStateDirectoryPath(uri);
        Directory.CreateDirectory(directory);
        return directory;
    }
}
