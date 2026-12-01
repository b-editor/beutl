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

    public const string ProjectPackageExtension = "beutl";

    // A file kept for a project in folder under .beutl beside it, named after the project file with its extension, as a
    // folder can hold several projects, and the scenes there keep view states of their own.
    internal static string GetProjectSidecarPath(string projectFile, string folder, string extension)
        => Path.Combine(
            Path.GetDirectoryName(projectFile) ?? string.Empty,
            BeutlFolder,
            folder,
            Path.GetFileName(projectFile) + extension);

    // Creates, when missing, the view-state folder next to the file at uri and returns its path.
    internal static string GetViewStateDirectory(Uri uri)
    {
        string directory = Path.Combine(Path.GetDirectoryName(uri.LocalPath)!, BeutlFolder, ViewStateFolder);
        Directory.CreateDirectory(directory);
        return directory;
    }
}
