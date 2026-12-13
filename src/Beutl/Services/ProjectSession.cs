using Beutl.Media;

namespace Beutl.Services;

// A project loaded into a main window, with the state that belongs to it rather than to the editor.
// ProjectSessionRegistry makes and unloads sessions; while one is loaded its project is a child of the application.
internal sealed class ProjectSession : IDisposable
{
    private readonly FontWatcher _fontWatcher;

    internal ProjectSession(Project project, FontManager projectFonts)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(projectFonts);
        Project = project;
        ProjectFonts = projectFonts;
        _fontWatcher = new FontWatcher(projectFonts);
    }

    public Project Project { get; }

    // The project file; null for a project not in a file.
    public string? FilePath => Project.Uri is { IsFile: true } uri ? uri.LocalPath : null;

    // A fork of the host's fonts with the project's bundled fonts, which follows their files while the session is loaded.
    // The editors of the project's scenes fork it in turn.
    public FontManager ProjectFonts { get; }

    // Whether the notices about what the project file held were shown. They show once, on the first activation,
    // which for a project loaded in the background comes after it was read.
    internal bool NoticesShown { get; set; }

    // Whether the user agreed that the exit under way closes the project without the changes that could not be saved. Its
    // close then goes on without asking once more. Never for a close that no user asked for.
    internal bool MayCloseWithoutSaving { get; set; }

    public bool IsAt(string file)
        => FilePath is { } path && FilePathComparison.AreSameCanonicalPath(path, file);

    internal CancellationTokenSource? FileChangeNotice { get; set; }

    public void Dispose()
    {
        Project.FileGuard = null;
        FileChangeNotice?.Cancel();
        _fontWatcher.Dispose();
    }
}
