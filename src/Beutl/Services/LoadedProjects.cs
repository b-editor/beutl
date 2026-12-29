using System.Runtime.CompilerServices;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// The ledger of the projects loaded into an application, over all of its main windows. Each window has a
// ProjectSessionRegistry, which holds the projects of that window and no others, and every registry of an application
// is on the one ledger here. It knows which window has a project file, and it is the only writer of the application's
// Projects and ActiveProject. A check that must not miss the projects of another window asks it.
//
// The windows, their sessions and the files they have (LoadedProjects.Files.cs) are used on the UI thread, which owns
// the projects. What the reservations of the workspaces look at (LoadedProjects.Workspaces.cs) is guarded by
// WorkspaceSync, as any thread takes those.
internal sealed partial class LoadedProjects
{
    private static readonly ConditionalWeakTable<BeutlApplication, LoadedProjects> s_ledgers = new();

    private readonly ILogger _logger = Log.CreateLogger<LoadedProjects>();
    private readonly BeutlApplication _app;
    // The windows in the order they were current, the current one last. One that was never current is at the front.
    private readonly List<ProjectSessionRegistry> _registries = [];
    // The window the user is in, once whoever owns the windows has said so.
    private ProjectSessionRegistry? _userWindow;

    private LoadedProjects(BeutlApplication app)
    {
        _app = app;
    }

    // The one ledger of app, however many runtimes and registries ask for it.
    public static LoadedProjects Of(BeutlApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return s_ledgers.GetValue(app, static key => new LoadedProjects(key));
    }

    // Raised when a window is asked for a project that another one has, loaded or still opening. The window that was
    // asked opens nothing and reports no error. Whoever owns the windows brings the one that has the project to the
    // front: it gets the registry of that window, and the file, as the project can be in the background there.
    public event Action<ProjectSessionRegistry, string>? RequestedElsewhere;

    // A project's picture on the start page was renewed, raised on the thread that saved it.
    public event Action<string>? ThumbnailSaved;

    internal void PublishThumbnailSaved(string projectFile) => ThumbnailSaved?.Invoke(projectFile);

    // The window whose project is the application's ActiveProject; null before there is a window.
    //
    // ActiveProject is what that window shows. It is null while that window shows no project, even when another one
    // does: a switch leaves none active for a moment, and the project of another window must not pass for the active
    // one then. When the current window goes, the one that was current before it takes over with what it shows.
    public ProjectSessionRegistry? Current => _registries is [.., ProjectSessionRegistry current] ? current : null;

    // The loaded projects of every window, those of the current one last.
    public IEnumerable<ProjectSession> Sessions => _registries.SelectMany(static registry => registry.Sessions);

    // The window that has loaded the project of the file, or null.
    internal ProjectSessionRegistry? FindWindow(string file) => _registries.Find(registry => registry.Find(file) is not null);

    // The files of the projects that the windows show, one for each window that shows one, in the order the windows were
    // current, the current one last.
    internal IEnumerable<string> ShownProjectFiles
        => _registries.Select(static registry => registry.ActiveSession.Value?.FilePath).OfType<string>();

    // The projects that a recovery after a crash has yet to open, on the UI thread. They stay among the projects written down
    // for the next crash until each has had its try, so that a crash while one of them opens loses none of the others.
    internal IReadOnlyList<string> RecoveringProjectFiles { get; set; } = [];

    // The services of the windows other than asking.
    internal IEnumerable<(ProjectService Projects, EditorService Editors)> GetServicesOfOthers(
        ProjectSessionRegistry asking)
        => _registries.Where(registry => !ReferenceEquals(registry, asking))
            .SelectMany(static registry => registry.Services);

    // Makes registry the current window, as the one the user is in. Whoever owns the windows calls it when the user
    // moves to another one. Until then, and once that window has gone, a window becomes the current one by activating a
    // project.
    public void MakeCurrent(ProjectSessionRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (!_registries.Contains(registry))
            throw new InvalidOperationException("The window is not open.");

        _userWindow = registry;
        // The current window publishes what it shows itself, and can be about to show another project.
        if (ReferenceEquals(Current, registry))
            return;

        MoveToCurrent(registry);
        PublishActiveProject(registry.ActiveSession.Value);
    }

    internal bool Contains(ProjectSessionRegistry registry) => _registries.Contains(registry);

    internal void Join(ProjectSessionRegistry registry) => _registries.Insert(0, registry);

    // The window of registry has gone, with everything it held.
    internal void Leave(ProjectSessionRegistry registry)
    {
        bool wasCurrent = ReferenceEquals(Current, registry);
        if (!_registries.Remove(registry))
            return;

        if (ReferenceEquals(_userWindow, registry))
            _userWindow = null;
        ReleaseFilesOf(registry);
        if (wasCurrent)
            PublishActiveProject(Current?.ActiveSession.Value);
    }

    internal void Load(Project project) => _app.Projects.Add(project);

    internal void Unload(Project project) => _app.Projects.Remove(project);

    // Called before registry publishes session as its active one, or null for none.
    internal void OnActivating(ProjectSessionRegistry registry, ProjectSession? session)
    {
        if (session is not null && _userWindow is null)
            MoveToCurrent(registry);

        if (ReferenceEquals(Current, registry))
            PublishActiveProject(session);
    }

    private void MoveToCurrent(ProjectSessionRegistry registry)
    {
        if (ReferenceEquals(Current, registry) || !_registries.Remove(registry))
            return;

        _registries.Add(registry);
    }

    private void PublishActiveProject(ProjectSession? session) => _app.ActiveProject.Value = session?.Project;
}
