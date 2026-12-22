using System.Diagnostics.CodeAnalysis;
using System.Reactive.Subjects;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services;

public sealed partial class EditorService
    : Beutl.Editor.Services.IEditorFileUsage,
        IProjectFileWriteAdmissionHost,
        IEditorWindowHost
{
    public bool IsFileInUse(string path, bool isDirectory) => IsAnyFileInUse([(path, isDirectory)]);

    // Looks at every loaded project and every editor, whether its project is active or in the background, in this
    // window or another one. The objects are walked once and each folder is listed once, however many files are asked
    // about.
    public bool IsAnyFileInUse(IReadOnlyCollection<(string Path, bool IsDirectory)> files)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (files.Count == 0) return false;

        FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
        var exactFiles = new HashSet<string>(StringComparer.Ordinal);
        var folders = new List<string>();
        foreach ((string path, bool isDirectory) in files)
        {
            string canonicalPath = paths.ResolveCanonicalPath(path);
            if (isDirectory)
                folders.Add(canonicalPath);
            else
                exactFiles.Add(canonicalPath);
        }

        IEnumerable<CoreObject> roots = EditorsOfEveryWindow.SelectMany(editors => editors.AllTabItems)
            .Select(item => item.Context.Value?.Object)
            .OfType<CoreObject>();
        foreach (Project project in _sessions.Sessions.Select(session => session.Project)
                     .Concat(_sessions.Ledger.GetProjectsOfOthers(_sessions)))
        {
            roots = roots.Concat(project.Items).Prepend(project);
        }

        var filesFree = new HashSet<string>(StringComparer.Ordinal);
        // An open scene is also a project item.
        return roots.Distinct<CoreObject>(ReferenceEqualityComparer.Instance)
            .Any(root => CoreSerializer.Visit(root, visit => FileSourceFiles.EnumerateReferencedPaths(visit.Value).Any(Matches)));

        bool Matches(string file)
        {
            if (!filesFree.Add(file)) return false;

            string canonicalFile = paths.ResolveCanonicalPath(file);
            return exactFiles.Contains(canonicalFile)
                   || folders.Exists(folder => FilePathComparison.IsSameOrDescendantCanonicalPath(folder, canonicalFile));
        }
    }

    internal Beutl.Editor.Components.WebBrowserTab.IBrowserSettingsHost? BrowserSettingsHost { get; set; }
    internal Beutl.Editor.Components.FileBrowserTab.FileBrowserStorageProviderRegistry? StorageProviders { get; set; }
    // Whether the project list of the window is open, which a dock layout keeps with it; the shell sets it.
    internal IReactiveProperty<bool>? IsProjectListExpanded { get; set; }
    // Told of every editor whose player has started, on the UI thread; the shell sets it.
    internal Action<EditViewModel>? PlaybackStarted { get; set; }

    // Makes the asset host of a project's workspace.
    internal Func<EditorWorkspace, ProjectAssetCoordinator>? ProjectAssetsFactory { get; set; }

    // The asset host of the active project.
    internal ProjectAssetCoordinator? ProjectAssets => ActiveWorkspace.Value.ProjectAssets;
    internal Beutl.Editor.Components.AiWorkspaceTab.IAiWorkspaceHost? AiWorkspaceHost { get; set; }
    internal Beutl.Editor.Components.AgentTab.IAgentWorkspaceHost? AgentWorkspaceHost { get; set; }
    // The live MCP endpoint of the window.
    internal Beutl.AgentHost.AgentHostEndpoint? AgentHost { get; set; }
    internal Beutl.Api.BeutlApiApplication? ApiApplication { get; set; }
    internal Task<bool> ExtensionStartupRestrictedMode { get; set; } = Task.FromResult(false);
    // The main window that shows the editors. Null before it is made, once it has closed or is about to while other windows
    // stay, and for a test without one.
    internal Avalonia.Controls.Window? Window
    {
        get;
        set
        {
            IsWindowClosed = value is null && (IsWindowClosed || field is not null);
            field = value;
        }
    }

    internal bool IsWindowClosed { get; private set; }

    Avalonia.Controls.Window? IEditorWindowHost.Window => Window;

    bool IEditorWindowHost.IsWindowClosed => IsWindowClosed;

    private readonly CoreList<EditorTabItem> _tabItems;
    private readonly ILogger _logger = Log.CreateLogger<EditorService>();
    private readonly ExtensionProvider _extensionProvider;
    private readonly Action<Project, Uri> _serializeProject;
    private readonly Subject<Unit> _openEditorsChanged = new();
    private int _projectItemActivationSuppressionCount;

    internal bool ActivateAddedProjectItems => Volatile.Read(ref _projectItemActivationSuppressionCount) == 0;

    internal IDisposable SuppressProjectItemActivation()
    {
        Dispatcher.UIThread.VerifyAccess();
        _projectItemActivationSuppressionCount++;
        return Disposable.Create(() =>
        {
            Dispatcher.UIThread.VerifyAccess();
            _projectItemActivationSuppressionCount--;
        });
    }

    // The services of the window that shows the editors, or of the application in a test.
    internal IServiceProvider AppServices { get; }

    public EditorService(ExtensionProvider extensionProvider, IServiceProvider appServices)
        : this(extensionProvider, appServices, ProjectSessionRegistry.Current)
    {
    }

    internal EditorService(
        ExtensionProvider extensionProvider, IServiceProvider appServices, ProjectSessionRegistry sessions)
        : this(
            extensionProvider,
            // The project file alone: the editors that hold edits save their scenes.
            static (project, uri) => CoreSerializer.StoreToUri(project, uri, CoreSerializationMode.Write),
            appServices,
            sessions)
    {
    }

    // sessions are the loaded projects whose editors this service holds: those of its window, or the ones that services
    // made without a registry share.
    internal EditorService(
        ExtensionProvider extensionProvider,
        Action<Project, Uri> serializeProject,
        IServiceProvider appServices,
        ProjectSessionRegistry? sessions = null)
    {
        ArgumentNullException.ThrowIfNull(extensionProvider);
        ArgumentNullException.ThrowIfNull(serializeProject);
        ArgumentNullException.ThrowIfNull(appServices);
        AppServices = appServices;

        _extensionProvider = extensionProvider;
        _serializeProject = serializeProject;
        _tabItems = new() { ResetBehavior = ResetBehavior.Remove };
        _sessions = sessions ?? ProjectSessionRegistry.Current;
        _shellWorkspace = new EditorWorkspace(this, projectFile: null);
        _activeWorkspace = new ReactivePropertySlim<EditorWorkspace>(_shellWorkspace);
        // Follows the active session from the moment it changes, so the open tabs and the workspace that owns them
        // never disagree. The registry can outlive this service, so it holds it only weakly.
        FollowSessions(_sessions, this);
        // The registry can already hold projects this service did not see being loaded, such as the ones loaded
        // before a window makes its services. Their workspaces belong in the ledger as much as a later load's.
        OnSessionsChanged();
        LifecycleActivity = _lifecycleActivity.ToReadOnlyReactivePropertySlim();
        ProjectVersionControlService = _projectVersionControlService.ToReadOnlyReactivePropertySlim();
        HostProjectFileWriteAdmission.RegisterHost(this);
        InitializeSceneWindows();
        _outputQueue = new OutputQueueCoordinator();
        _outputQueue.Attach(this);
    }

    // Raised on the UI thread whenever the open tabs, including those put aside, change the scene editors this
    // service holds.
    internal IObservable<Unit> OpenEditorsChanged => _openEditorsChanged;

    internal void NotifyOpenEditorsChanged() => _openEditorsChanged.OnNext(Unit.Default);

    // Answers only for contexts in this service's own tabs, open or put aside with an inactive session, read at
    // the moment of the write, so a second EditorService in the process never gates a tab that belongs to this
    // one, and a context whose tab has closed is no longer admitted. A tab is admitted by the workspace of its
    // project, so a write in one project never waits for another.
    IProjectFileWriteAdmission? IProjectFileWriteAdmissionHost.TryGetAdmission(IEditorContext context)
    {
        foreach (EditorTabItem item in _tabItems)
        {
            if (ReferenceEquals(item.Context.Value, context))
                return ActiveWorkspace.Value;
        }

        foreach (EditorWorkspace workspace in Workspaces)
        {
            if (workspace.InactiveTabs is { } tabs && tabs.Items.Any(item => ReferenceEquals(item.Context.Value, context)))
                return workspace;
        }

        return null;
    }

    public ICoreList<EditorTabItem> TabItems => _tabItems;

    internal ExtensionProvider ExtensionProvider => _extensionProvider;

    public IReactiveProperty<EditorTabItem?> SelectedTabItem { get; } = new ReactivePropertySlim<EditorTabItem?>();

    // Whether editor is on the screen: in the main window, as its selected tab, or in a window of its own. Follows the tabs and
    // their contexts, starting with the current answer on subscribe.
    internal IObservable<bool> IsSelectedEditor(IEditorContext editor)
        => SelectedTabItem
            .CombineLatest(_detachedOnScreen, static (selected, detached) => selected is null ? detached : detached.Add(selected))
            .Select(tabs => tabs.IsEmpty
                ? Observable.Return(false)
                : tabs.Select(tab => tab.Context.Select(context => ReferenceEquals(context, editor)))
                    .CombineLatest(static shown => shown.Any(static value => value)))
            .Switch()
            .DistinctUntilChanged();

    // What the version control tracking the active project shows of it.
    internal IReadOnlyReactiveProperty<IProjectVersionControlService?>
        ProjectVersionControlService
    { get; }

    // The version control tracking the active project.
    internal IProjectVersionControlCoordinator? ProjectVersionControlCoordinator => ActiveWorkspace.Value.VersionControl;

    // The fonts a scene editor forks: the fork of its project's session while the project is loaded, else the host's.
    internal Func<Project?, Beutl.Media.FontManager>? ProjectFonts { get; set; }

    internal IProjectVersionControlSession? ProjectVersionControlSession
        => ProjectVersionControlCoordinator as IProjectVersionControlSession;

    internal static ValueTask<bool> SaveEditorInReservedWorkspaceAsync(ISavableEditorContext editor)
        => editor is EditViewModel sceneEditor ? sceneEditor.SaveInReservedWorkspaceAsync() : editor.SaveAsync();

    // Lifecycle callers reserve the workspace before saving the project and its editors.
    internal async Task<bool> SaveProjectFilesAsync(
        Project project,
        CancellationToken cancellationToken)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(
                () => SaveProjectFilesCoreAsync(project, cancellationToken));
        }

        return await SaveProjectFilesCoreAsync(project, cancellationToken);
    }

    private async Task<bool> SaveProjectFilesCoreAsync(
        Project project,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        cancellationToken.ThrowIfCancellationRequested();
        Uri projectUri = project.Uri
                         ?? throw new InvalidOperationException(
                             "The project must have a file URI before it can be saved.");
        if (project.FileGuard?.Check() == false) return false;

        // The project need not be the active one: its editors are those of its own workspace.
        EditorWorkspace workspace = WorkspaceFor(project);
        EditorTabItem[] tabItems = workspace.TabItems;
        using IDisposable suspension = workspace.SuspendEditors();
        await Task.Run(
            () => _serializeProject(project, projectUri),
            cancellationToken);

        foreach (EditorTabItem item in tabItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Context.Value is EditViewModel sceneEditor)
            {
                // An unedited copy writes nothing: another loaded project can have saved a scene both contain since.
                if (!sceneEditor.IsDisposingOrDisposed && !sceneEditor.HasUnsavedSceneChanges)
                    continue;

                await sceneEditor.FlushMediaFingerprintsAsync();
            }

            if (item.Context.Value is ISavableEditorContext editor && !await SaveEditorInReservedWorkspaceAsync(editor))
            {
                return false;
            }
        }

        return true;
    }

    public bool TryGetTabItem(CoreObject obj, [NotNullWhen(true)] out EditorTabItem? result)
    {
        result = TabItems.FirstOrDefault(i => i.Context.Value?.Object == obj);

        return result != null;
    }

    internal async ValueTask<SceneRemovalResult> RemoveSceneFromProjectAsync(
        ProjectService projects, Project project, Scene scene, CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        using var write = await WorkspaceFor(project).BeginProjectFileWriteAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // The project need not be the active one, but it must still be loaded and not in a transition that affects it.
        if (projects.IsTransitionAffecting(project) || projects.Sessions.Find(project) is null)
            return SceneRemovalResult.SceneNotFound;

        bool dirty = WorkspaceFor(project).TabItems.FirstOrDefault(item => ReferenceEquals(item.Context.Value?.Object, scene)) is { } tab
                     && tab.Context.Value is EditViewModel editor
                     && (editor.IsDisposingOrDisposed || editor.HasUnsavedSceneChanges);
        return ProjectPersistence.RemoveScene(project, scene, dirty, persist: true);
    }

    public void ActivateTabItem(CoreObject obj) => ActivateTabItem(obj, inheritDockLayout: false);

    internal void ActivateNewScene(Scene scene) => ActivateTabItem(scene, inheritDockLayout: true);

    // Makes a loaded project the active one, false when it could not; the shell sets it.
    internal Func<Project, Task<bool>>? ActivateLoadedProject { get; set; }

    // Selects obj's tab in its own project, which becomes the active one first when it is in the background.
    internal async Task<bool> ShowTabItemAsync(CoreObject obj)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (FindBackgroundSession(obj) is { } session
            && (ActivateLoadedProject is not { } activate
                || !await activate(session.Project)
                || !ReferenceEquals(_sessions.ActiveSession.Value, session)
                || !ReferenceEquals((obj as IHierarchical)?.FindHierarchicalParent<Project>(), session.Project)))
        {
            return false;
        }

        ActivateTabItem(obj);
        return true;
    }

    // The loaded session that holds obj while the editor shows another one.
    private ProjectSession? FindBackgroundSession(CoreObject obj)
        => (obj as IHierarchical)?.FindHierarchicalParent<Project>() is { } project
           && _sessions.Find(project) is { } session
           && !ReferenceEquals(_sessions.ActiveSession.Value, session)
            ? session
            : null;

    private bool IsOfAnotherWindow(CoreObject obj)
        => (obj as IHierarchical)?.FindHierarchicalParent<Project>() is { } project
           && _sessions.Find(project) is null
           && _sessions.Ledger.GetProjectsOfOthers(_sessions).Contains(project);

    private void ActivateTabItem(CoreObject obj, bool inheritDockLayout)
    {
        // Its project keeps its tabs aside; a second editor among another project's tabs would edit it beside them.
        if (FindBackgroundSession(obj) is not null)
        {
            _logger.LogInformation("Did not open a tab for {File}, whose project is in the background.", obj.Uri?.LocalPath);
            return;
        }

        // So would one in another window.
        if (IsOfAnotherWindow(obj))
        {
            _logger.LogInformation("Did not open a tab for {File}, whose project another window has.", obj.Uri?.LocalPath);
            return;
        }

        ViewConfig viewConfig = AppServices.GetRequiredService<GlobalConfiguration>().ViewConfig;
        string path = obj.Uri!.LocalPath;
        viewConfig.UpdateRecentFile(path);

        // A scene in a window of its own stays there, and the main window goes on showing what it shows. Only what the user
        // picks brings that window to the front (ShowTabItem).
        if (TryGetTabItem(obj, out EditorTabItem? tabItem))
        {
            tabItem.IsSelected.Value = true;
            if (!IsDetached(tabItem))
                SelectedTabItem.Value = tabItem;
        }
        else
        {
            if (CreateTabItem(obj, isSelected: true, inheritDockLayout) is { } tabItem2 && !IsDetached(tabItem2))
            {
                SelectedTabItem.Value = tabItem2;
            }
        }
    }

    // Background editing shares the normal context, history, save admission and tab lifecycle,
    // without changing either the selected tab or the recent-file navigation state. An object of a loaded project the
    // editor does not show gets its editor among the tabs put aside for that project, which come back with the project.
    internal EditorTabItem? GetOrCreateBackgroundTabItem(CoreObject obj, bool inheritDockLayout = false)
    {
        Dispatcher.UIThread.VerifyAccess();
        if ((obj as IHierarchical)?.FindHierarchicalParent<Project>() is { } project
            && _sessions.Find(project) is { } session
            && !ReferenceEquals(session, _sessions.ActiveSession.Value))
        {
            return GetOrCreateTabItemAside(obj, project);
        }

        using IDisposable? open = TryBeginEditorFileOpen();
        if (open is null)
            return null;

        return TryGetTabItem(obj, out EditorTabItem? existing)
            ? existing
            : CreateTabItem(obj, isSelected: false, inheritDockLayout);
    }

    private IEditorContext? CreateContext(CoreObject obj)
    {
        EditorExtension? ext = _extensionProvider.MatchEditorExtension(obj.Uri!.LocalPath);
        return ext is null
            ? null
            : ExtensionGuard.Call(ext, AppServices.GetService<INotificationService>(),
                () => ext.TryCreateContext(obj, new EditorContextServices(this, _extensionProvider), out IEditorContext? created) ? created : null);
    }

    private EditorTabItem? CreateTabItem(CoreObject obj, bool isSelected, bool inheritDockLayout)
    {
        if (CreateContext(obj) is not { } context)
            return null;

        if (inheritDockLayout && context is EditViewModel editor
            && SelectedTabItem.Value?.Context.Value is EditViewModel { IsDisposingOrDisposed: false } currentEditor
            && BeutlDockFactory.IsPortraitScene(currentEditor.Scene) == BeutlDockFactory.IsPortraitScene(editor.Scene))
        {
            editor.DockHost.InheritLayout(currentEditor.DockHost);
        }

        var item = new EditorTabItem(context) { IsSelected = { Value = isSelected } };
        TabItems.Add(item);
        return item;
    }

    public async ValueTask CloseTabItem(CoreObject obj)
    {
        if (TryGetTabItem(obj, out EditorTabItem? item))
        {
            await CloseTabItem(item);
        }
    }

    public ValueTask CloseTabItem(EditorTabItem item) => CloseTabItem(item, saveChanges: true);

    // Test seam: the app always saves before closing; only tests pass saveChanges: false.
    internal async ValueTask CloseTabItem(EditorTabItem item, bool saveChanges)
    {
        if (saveChanges && !await SaveSceneEditorsBeforeCloseAsync([item]))
            return;

        if (TabItems.Remove(item))
            await item.DisposeAsync();
    }
}
