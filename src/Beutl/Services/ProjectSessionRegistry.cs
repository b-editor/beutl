using System.Collections.ObjectModel;
using System.Reactive.Linq;
using Beutl.Media;
using Reactive.Bindings;

namespace Beutl.Services;

// The projects loaded into one main window, one session each, and the one its editor shows. The ProjectService and the
// EditorService of a window work on the same registry. The projects of other windows are never in it: the ledger has
// the registries of every window, and writes the application's Projects and ActiveProject for them. Use a registry on
// the thread that owns the projects.
internal sealed class ProjectSessionRegistry : IDisposable
{
    private static readonly Lazy<ProjectSessionRegistry> s_current =
        new(static () => new ProjectSessionRegistry(BeutlApplication.Current));

    private readonly ObservableCollection<ProjectSession> _sessions = [];
    private readonly ReactivePropertySlim<ProjectSession?> _activeSession = new();
    // Held weakly, as the registry holds the editor service that follows it.
    private readonly List<(WeakReference<ProjectService> Projects, WeakReference<EditorService> Editors)> _services = [];

    public ProjectSessionRegistry(BeutlApplication app)
        : this(LoadedProjects.Of(app))
    {
    }

    public ProjectSessionRegistry(LoadedProjects ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        Ledger = ledger;
        Sessions = new ReadOnlyObservableCollection<ProjectSession>(_sessions);
        ActiveSession = _activeSession.ToReadOnlyReactivePropertySlim();
        ActiveProject = _activeSession.Select(session => session?.Project).ToReadOnlyReactivePropertySlim();
        ledger.Join(this);
    }

    // The registry of services made without one, such as those of a test, which all share it. A window of Beutl has its
    // own.
    public static ProjectSessionRegistry Current => s_current.Value;

    // The projects of every window, which this one's are a part of.
    public LoadedProjects Ledger { get; }

    public ReadOnlyObservableCollection<ProjectSession> Sessions { get; }

    public IReadOnlyReactiveProperty<ProjectSession?> ActiveSession { get; }

    public IReadOnlyReactiveProperty<Project?> ActiveProject { get; }

    // Loads project into the application without activating it. The project must not belong to a hierarchy yet,
    // and no loaded session may hold it or its file. Nor may another window have the file.
    public ProjectSession Add(Project project, FontManager projectFonts)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(projectFonts);
        ObjectDisposedException.ThrowIf(!Ledger.Contains(this), this);
        if (Find(project) is not null)
            throw new InvalidOperationException("The project is already loaded.");
        if (project.HierarchicalParent is not null)
            throw new InvalidOperationException("The project already has a parent.");

        if (project.Uri is not { IsFile: true } uri)
            throw new InvalidOperationException("The project is not in a file.");
        if (Find(uri.LocalPath) is not null)
            throw new InvalidOperationException($"A project at '{uri.LocalPath}' is already loaded.");
        if (FindElsewhere(uri.LocalPath) is not null)
            throw new InvalidOperationException($"Another window has the project at '{uri.LocalPath}'.");

        var session = new ProjectSession(project, projectFonts);
        Ledger.Load(project);
        _sessions.Add(session);
        return session;
    }

    // Makes session the one the editor shows, or shows none for null.
    public void Activate(ProjectSession? session)
    {
        if (session is not null && !_sessions.Contains(session))
            throw new InvalidOperationException("The session is not loaded.");

        // The application's project changes first, so a subscriber to ActiveSession finds both in agreement.
        Ledger.OnActivating(this, session);
        _activeSession.Value = session;
    }

    // Unloads session; the active session is deactivated first. Returns false when it was not loaded.
    public bool Remove(ProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!_sessions.Contains(session))
            return false;

        if (ReferenceEquals(_activeSession.Value, session))
            Activate(null);

        _sessions.Remove(session);
        Ledger.Unload(session.Project);
        session.Dispose();
        return true;
    }

    public ProjectSession? Find(Project project)
    {
        foreach (ProjectSession session in _sessions)
        {
            if (ReferenceEquals(session.Project, project))
                return session;
        }

        return null;
    }

    public ProjectSession? Find(string file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        foreach (ProjectSession session in _sessions)
        {
            if (string.Equals(session.FilePath, file, StringComparison.Ordinal))
                return session;
        }

        if (_sessions.Count == 0)
            return null;

        string canonical = ProjectSession.Canonicalize(file);
        return _sessions.FirstOrDefault(session => string.Equals(session.CanonicalFile, canonical, StringComparison.Ordinal));
    }

    // The other window that has the project at file, or null: it is loaded there, being opened, or closed by a
    // transition that opens it again.
    public ProjectSessionRegistry? FindElsewhere(string file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        return Ledger.FindHolder(file, asking: this);
    }

    // Gives the file to this window until the returned reservation ends. Null when another window has it.
    public ProjectFileReservation? TryReserve(string file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        return Ledger.TryReserve(file, this);
    }

    // The services of the window, for what concerns the projects of every window: its editors hold edits that are not
    // saved and undo history, and only its project service closes its projects.
    internal IEnumerable<(ProjectService Projects, EditorService Editors)> Services
    {
        get
        {
            foreach ((WeakReference<ProjectService> projects, WeakReference<EditorService> editors) in _services.ToArray())
            {
                if (projects.TryGetTarget(out ProjectService? project) && editors.TryGetTarget(out EditorService? editor))
                    yield return (project, editor);
            }
        }
    }

    // A window adds the services it made; disposing the returned handle takes them away again.
    internal IDisposable AddServices(ProjectService projects, EditorService editors)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(editors);
        if (!ReferenceEquals(projects.Sessions, this) || !ReferenceEquals(editors.Sessions, this))
            throw new ArgumentException("The services of a window work on its own registry.");

        var services = (new WeakReference<ProjectService>(projects), new WeakReference<EditorService>(editors));
        _services.Add(services);
        return Disposable.Create(() => _services.Remove(services));
    }

    // The window has gone, so it leaves the ledger. A project that is still loaded is unloaded, which frees its file.
    public void Dispose()
    {
        foreach (ProjectSession session in _sessions.ToArray())
            Remove(session);

        Ledger.Leave(this);
    }
}
