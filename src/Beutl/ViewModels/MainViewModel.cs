using System.Collections.ObjectModel;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.Services.Captions;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.ProjectSync;
using Beutl.ViewModels.ExtensionsPages;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public sealed partial class MainViewModel : BasePageViewModel
{
    // What Beutl runs once per process, which its main windows share. This view model owns what belongs to one window.
    private readonly AppRuntime _app;
    internal readonly BeutlApiApplication _beutlClients;
    private readonly ObjectTemplateService _objectTemplateService;
    // Those of the application. What is made for this window gets Services.
    internal IServiceProvider AppServices => _app.AppServices;
    // The same, with the notifications of this window.
    internal IServiceProvider Services { get; }
    internal GlobalConfiguration Configuration => _app.Configuration;
    internal string SessionId => _app.SessionId;
    internal RunningOutputsExitPrompt ExitPrompt { get; }
    // What this window has on the ledger of the loaded projects: its services, and the registry of its projects unless
    // others share it.
    private readonly IDisposable _ledgerEntries;
    private readonly ProjectService _projectService;
    private readonly EditorService _editorService;
    private readonly VersionControlCoordinators _versionControl;
    // Unloads the projects in the background that have been idle for the time the settings give.
    private readonly ProjectIdleUnloader _idleUnloader;
    private ProjectSyncNotices? _projectSyncNotices;
    internal CaptionDocumentSerializer CaptionSerializer => _app.CaptionCatalog.Serializer;
    private readonly AgentHostEndpoint _agentHostEndpoint;
    private readonly BeutlAgentWorkspaceHost _agentWorkspaceHost;
    private readonly ILogger _logger = Log.CreateLogger<MainViewModel>();
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private Task<bool>? _closeForShutdownTask;

    public MainViewModel(IServiceProvider appServices, string sessionId)
        : this(appServices, sessionId, null)
    {
    }

    internal MainViewModel(
        IServiceProvider appServices,
        string sessionId,
        Action<BeutlApiApplication>? shutdownHandoff,
        Func<TimeSpan, Task>? waitForPackageInstallerIdle = null)
        : this(new AppRuntime(appServices, sessionId, shutdownHandoff, waitForPackageInstallerIdle))
    {
    }

    // app can be the runtime of other windows too, and this window has its own projects on the ledger of them all. The
    // constructors above make a runtime for this window alone.
    internal MainViewModel(AppRuntime app)
    {
        _app = app;
        _beutlClients = app.ApiApplication;
        _objectTemplateService = AppServices.GetRequiredService<ObjectTemplateService>();
        // Composition root: own the editor-session services here and thread the instances
        // down to child view models and services.
        var sessions = new ProjectSessionRegistry(app.LoadedProjects);
        var notifications = new WindowNotificationService(
            () => _editorService?.Window, AppServices.GetRequiredService<INotificationService>());
        Services = new MainWindowServices(AppServices, notifications);
        _editorService = new EditorService(ExtensionProvider, Services, sessions);
        _projectService = new ProjectService(Configuration.ViewConfig, AppServices.GetRequiredService<Beutl.Media.FontManager>(),
            notifications, _editorService)
        {
            SharedMediaFolders = AppServices.GetService<SharedMediaFolderService>(),
        };
        IDisposable services = sessions.AddServices(_projectService, _editorService);
        _ledgerEntries = new CompositeDisposable(services, sessions);
        _editorService.ProjectFonts = _projectService.GetFonts;
        _editorService.ActivateLoadedProject = async project => project.Uri is { IsFile: true } uri
            && await _projectService.EnsureSessionAsync(uri.LocalPath) is { } session
            && ReferenceEquals(session.Project, project);
        // A scene in a window of its own waits through a transition for its tab, which can come back, and is gone after one.
        _editorService.IsTransitionUnderWay = () => _projectService.CurrentTransition is not null;
        _projectService.TransitionEnded += () => _editorService.RefreshDetachedScenes(settled: true);
        DecoderRegistry decoders = AppServices.GetRequiredService<DecoderRegistry>();
        // Each loaded project has its own asset host and palettes, in its workspace.
        _editorService.ProjectAssetsFactory = workspace => new ProjectAssetCoordinator(_projectService, workspace, decoders);
        // One coordinator per loaded project, each tracking its own repository.
        _versionControl = new VersionControlCoordinators(_projectService, _editorService);
        ExitPrompt = new RunningOutputsExitPrompt(_editorService);
        _editorService.PlaybackStarted = app.PauseOtherWindows;
        _editorService.FrameCacheBudget = app.FrameCacheBudget;
        _ = new ProjectThumbnailService(_projectService, _editorService, _versionControl);
        _editorService.ApiApplication = _beutlClients;
        _agentHostEndpoint = new AgentHostEndpoint(_projectService, _editorService, _app.SessionId);
        _editorService.AgentHost = _agentHostEndpoint;
        _editorService.BrowserSettingsHost = new BrowserSettingsHost(CreateSettingsDialog);
        _editorService.CreateSettings = CreateSettingsDialog;
        _editorService.StorageProviders = new Beutl.Editor.Components.FileBrowserTab.FileBrowserStorageProviderRegistry(
            new BeutlStorageProvider(notifications, _beutlClients, CreateSettingsDialog));
        string beutlHome = Path.GetFullPath(BeutlEnvironment.GetHomeDirectoryPath());
        var agentWorkspaceHost = _agentWorkspaceHost = new BeutlAgentWorkspaceHost(
            app.AgentRuntimeManager, _agentHostEndpoint, Configuration.AiAgentConfig, beutlHome, CreateSettingsDialog,
            AppServices.GetService<IAgentNotificationSoundPlayer>(), notifications);
        _editorService.AgentWorkspaceHost = agentWorkspaceHost;
        // An agent thread works on the project file its tab was opened for, which keys that project's session.
        agentWorkspaceHost.ThreadSessions.BeginProjectActivity =
            projectFile => _editorService.ActivityOfFile(projectFile).Begin(SessionActivityKind.AgentThread);
        // Once that project is no longer loaded in this window, because it was closed, moved to another window or renamed,
        // its running turns stop, as they do when the window closes. A version-control restore reopens it in the same
        // transition, so its turns go on.
        _projectService.TransitionEnded += () => Dispatcher.UIThread.Post(() =>
            _editorService.AgentWorkspaceHost?.ThreadSessions.StopTurnsOfProjectsNotLoaded(
                file => _projectService.Sessions.Find(file) is not null, AgentStrings.TurnStoppedProjectLeft));

        OtherProjects = new OtherProjectSlot(_projectService, _editorService, Services);
        RepositoryClone = new RepositoryCloneWorkflow(_beutlClients, _projectService, _versionControl, Configuration);
        // What the user picks of a scene in a window of its own brings that window to the front.
        Commands = new WindowCommands(window: this, main: this, _editorService.SelectedTabItem, _editorService.ShowTabItem);
        ProjectDiskDeletion = new ProjectDiskDeletion(_projectService, _editorService);
        ProjectDiskRename = new ProjectDiskRename(_projectService, _editorService);
        BindProjectSync(app.RemoteControl.Synchronizer, app.RemoteControl.ProjectOverview);

        SceneDiskRename = new SceneDiskRename(_projectService, _editorService);

        IsProjectOpened = _projectService.IsOpened;
        NameOfOpenProject = _projectService.CurrentProject.Select(v =>
                v is { Uri.LocalPath: { } path } ? Path.GetFileName(path) : null)
            .ToReadOnlyReactivePropertySlim();
        IObservable<string?> otherProjectName = OtherProjects.Current.Select(static project
            => project?.FileName.Select(string? (name) => $"{name} ({project.ComputerName})") ?? Observable.Return<string?>(null)).Switch();
        WindowTitle = NameOfOpenProject.CombineLatest(otherProjectName, static (own, other) => own ?? other)
            .Select(v => string.IsNullOrWhiteSpace(v) ? "Beutl" : $"Beutl - {v}")
            .ToReadOnlyReactivePropertySlim("Beutl");
        TitleBreadcrumbBar = new TitleBreadcrumbBarViewModel(this, _editorService);
        TitleBarBranch = new TitleBarBranchViewModel(notifications,
            _editorService.ProjectVersionControlService,
            _versionControl.IsGitAvailable,
            _versionControl,
            _beutlClients);
        ExportPanel = _editorService.SelectedTabItem
            .Select(tab => tab?.Context ?? Observable.Return<IEditorContext?>(null))
            .Switch()
            .Select(context => (context as EditViewModel)?.ExportPanel)
            .CombineLatest(OtherProjects.ExportPanel, static (own, other) => other ?? own)
            .ToReadOnlyReactivePropertySlim();
        Status = new TitleBarStatusViewModel(
            IsRunningStartupTasks,
            _editorService,
            _agentHostEndpoint,
            _beutlClients.AuthenticatedUser,
            AppServices.GetRequiredService<AppUpdateController>().Status,
            AppServices.GetRequiredService<AppUpdateController>().ShowDialog,
            agentWorkspaceHost.ThreadSessions.RunningCount,
            AppServices.GetRequiredService<RuntimeComponentManager>(),
            CreateSettingsDialog,
            ExportPanel.Select(panel => panel is not null));

        EditorHost = new EditorHostViewModel(_projectService, _editorService);
        _idleUnloader = new ProjectIdleUnloader(
            _projectService,
            _editorService,
            Configuration.EditorConfig,
            sweepInterval: ProjectIdleUnloader.DefaultSweepInterval);
        ProjectList = new ProjectListViewModel(_projectService, Configuration.ViewConfig, MenuBar, this);
        _editorService.IsProjectListExpanded = ProjectList.IsExpanded;

        app.AddWindow(this);
    }

    public bool IsDebuggerAttached { get; } = Debugger.IsAttached;

    public ReactivePropertySlim<bool> IsRunningStartupTasks => _app.IsRunningStartupTasks;

    public ReadOnlyReactivePropertySlim<string?> NameOfOpenProject { get; }

    public ReadOnlyReactivePropertySlim<string> WindowTitle { get; }

    public TitleBreadcrumbBarViewModel TitleBreadcrumbBar { get; }

    internal TitleBarBranchViewModel TitleBarBranch { get; }

    public TitleBarStatusViewModel Status { get; }

    public EditorHostViewModel EditorHost { get; }

    // What the export button of the title bar opens, for the scene that shows, also when it is on another computer. Null while none does.
    internal ReadOnlyReactivePropertySlim<Export.ExportPanelViewModel?> ExportPanel { get; }

    public ProjectListViewModel ProjectList { get; }

    // Exposed so views bound to this composition root (MainView, MacWindow) can read the
    // injected singletons via their DataContext.
    internal ProjectService ProjectService => _projectService;

    // A hosted repository deleted through one project list of this window, so the others stop listing it: each
    // lists the repositories it fetched itself.
    internal event Action<RecentProjectsFeed, Guid>? HostedRepositoryDeleted;

    internal void PublishHostedRepositoryDeleted(RecentProjectsFeed sender, Guid repositoryId)
        => HostedRepositoryDeleted?.Invoke(sender, repositoryId);

    internal EditorService EditorService => _editorService;

    // The version control of the window's projects.
    internal VersionControlCoordinators VersionControl => _versionControl;

    // beutl-docs' screenshot tool reads this by reflection (tools/screenshots/Scenarios.cs).
    internal VersionControlCoordinator VersionControlCoordinator => _versionControl.Current;

    internal RepositoryCloneWorkflow RepositoryClone { get; }

    internal ExtensionProvider ExtensionProvider => _app.ExtensionProvider;

    internal AgentHostEndpoint AgentHostEndpoint => _agentHostEndpoint;

    internal ProjectDiskDeletion ProjectDiskDeletion { get; }

    internal ProjectDiskRename ProjectDiskRename { get; }

    // What the user does with projects on other computers. Null when this Beutl has nothing to do with others.
    internal ProjectSyncCommands? ProjectSync { get; private set; }

    internal OtherProjectSlot OtherProjects { get; }

    // The project of another computer that the window shows in place of an editor.
    internal IReadOnlyReactiveProperty<OtherProjectViewModel?> OtherProject => OtherProjects.Current;

    // What a click on a project of another computer does: it is used over there. While that computer is away, the copy here opens, if there
    // is one.
    internal async Task OpenElsewhereAsync(RecentProjectItem item)
    {
        if (item is not { Computer: { } computer, Project: { } project } || ProjectSync is not { } commands) return;

        if (!item.IsAway.Value) await OtherProjects.ShowAsync(computer, project, commands);
        else if (commands.Overview.FindCopy(computer, project.Id) is not null) await commands.OpenAsync(computer, project);
    }

    // Both are those of the app, unless a test gives others.
    internal void BindProjectSync(ProjectSynchronizer? synchronizer, ProjectSyncOverview? overview)
    {
        _projectSyncNotices?.Dispose();
        if (ProjectSync is { } before)
        {
            before.Overview.Changed -= ShowArrivingFiles;
            before.Dispose();
        }

        (ProjectSync, _projectSyncNotices) = (null, null);
        _projectService.Synchronizer = synchronizer;
        _editorService.ProjectFilesWritten = synchronizer is null ? null : synchronizer.OnSaved;
        _editorService.FindArrivingFiles = synchronizer is null ? null : synchronizer.GetArrivals;
        if (synchronizer is null || overview is null) return;

        ProjectSync = new ProjectSyncCommands(synchronizer, overview, _projectService, _editorService, _projectService.Notifications);
        _projectSyncNotices = new ProjectSyncNotices(synchronizer, overview, ProjectSync, _projectService, _projectService.Notifications);
        overview.Changed += ShowArrivingFiles;
    }

    private void ShowArrivingFiles()
    {
        // Most of the time there are none.
        if (ProjectSync?.Overview.Arrivals is { } files && files.Count + _editorService.ArrivingFiles.Value.Count > 0)
            _editorService.ArrivingFiles.Value = files;
    }

    internal SceneDiskRename SceneDiskRename { get; }

    internal Task RenameCurrentProjectAsync() => RenameCurrentProjectAsync(_editorService);

    // dialogHost is the window the rename was asked for in.
    internal async Task RenameCurrentProjectAsync(Beutl.Editor.Components.Helpers.IEditorWindowHost dialogHost)
    {
        if (_projectService.CurrentProject.Value is { Uri.IsFile: true } project)
            await ProjectDiskRename.RenameAsync(project.Uri.LocalPath, dialogHost);
    }

    internal async Task RenameSceneTabAsync(EditorTabItem? item)
    {
        if (item?.Context.Value?.Object is ProjectSystem.Scene scene)
            await SceneDiskRename.RenameAsync(_projectService.CurrentProject.Value, scene);
    }

    // shownTab is the scene of the window the export was asked for in, whose frame becomes the project's picture. It is the
    // scene of the main window when none is given.
    internal async Task<ExportResult> ExportProjectAsync(
        Project project,
        string outputPath,
        IProgress<(string Message, double Progress)>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyReactiveProperty<EditorTabItem?>? shownTab = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(
                () => ExportProjectAsync(project, outputPath, progress, cancellationToken, shownTab));
        }

        cancellationToken.ThrowIfCancellationRequested();
        // The transition is held only while the export sets up, so the user can switch to another loaded project
        // during the copy. The guards taken meanwhile keep this project's files, editors and model stable until the
        // copy ends: a close of the project waits for the package export, and a worktree mutation is refused.
        var guards = new Stack<IDisposable>();
        Media.FontManager? fonts = null;
        ExportResult result;
        try
        {
            await _projectService.RunExclusiveOfTransitionsAsync(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The native picker may have stayed open while another operation changed projects.
                if (!ReferenceEquals(_projectService.CurrentProject.Value, project))
                    return;

                // The export holds and suspends only this project's files and editors.
                EditorWorkspace workspace = _editorService.WorkspaceFor(project);
                guards.Push(workspace.BeginPackageExport());
                guards.Push(workspace.BeginObservedOutputOperation());
                EditViewModel[] editors = [.. workspace.TabItems.Select(tab => tab.Context.Value).OfType<EditViewModel>()];

                // The frame on screen, unless it is playing, goes into the package as the project's picture, for a
                // template made from it.
                EditViewModel? shown =
                    (shownTab ?? _editorService.SelectedTabItem).Value?.Context.Value
                        is EditViewModel { Player.IsPlaybackActive: false } selected
                    && editors.Contains(selected)
                        ? selected
                        : null;

                // Suspended before anything is awaited, so no edit lands between the request and the copy.
                guards.Push(workspace.SuspendEditors());
                if (shown is not null && project.Uri is { IsFile: true } projectUri)
                    await ProjectThumbnailService.CaptureAndSaveAsync(
                        shown, projectUri.LocalPath, _projectService.Sessions.Ledger, cancellationToken);

                guards.Push(await workspace.BeginProjectFileWriteAsync(cancellationToken));
                foreach (EditViewModel editor in editors)
                {
                    editor.HistoryManager.FlushPendingMutations();
                    editor.HistoryManager.Commit();
                    // And each scene's layout as it is now. The layout is extra in a package, so the export goes on
                    // without it.
                    try
                    {
                        editor.SaveViewState();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(ex, "Failed to save the dock layout of a scene for the package.");
                    }
                }

                if (!await _editorService.SaveProjectFilesAsync(project, cancellationToken))
                    throw new IOException(MessageStrings.FileSaveException);

                fonts = _projectService.GetFonts(project);
            }, cancellationToken);

            result = fonts is null
                ? new ExportResult(false, [])
                : await ProjectPackageService.Current.ExportAsync(project, fonts, AppServices.GetRequiredService<DecoderRegistry>(), outputPath, progress, cancellationToken);
        }
        catch (Exception failure)
        {
            ReleaseExportGuards(guards, failure, _logger);
            throw;
        }

        ReleaseExportGuards(guards, null, _logger);
        return result;
    }

    // Releases every guard, last taken first, even when one fails, so a failed release never keeps the package-export
    // guard held and a close of the project waiting for it. The failures are logged when the export already failed,
    // so its own exception reaches the caller, and thrown together otherwise.
    internal static void ReleaseExportGuards(Stack<IDisposable> guards, Exception? exportFailure, ILogger logger)
    {
        List<Exception>? failures = null;
        while (guards.TryPop(out IDisposable? guard))
        {
            try
            {
                guard.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is null)
            return;

        if (exportFailure is null)
            throw new AggregateException(failures);

        foreach (Exception failure in failures)
            logger.LogError(failure, "Failed to release a guard of a package export that had failed.");
    }

    public IReadOnlyReactiveProperty<bool> IsProjectOpened { get; }

    public ReadOnlyObservableCollection<ToolTabExtension> ToolTabExtensions => _app.ToolTabExtensions;

    public ReadOnlyObservableCollection<EditorExtension> EditorExtensions => _app.EditorExtensions;

    public ReadOnlyObservableCollection<ToolWindowExtension> ToolWindowExtensions => _app.ToolWindowExtensions;

    public ContextCommandManager ContextCommandManager => _app.ContextCommandManager;

    internal bool TryBeginStartupNotices() => _app.TryBeginStartupNotices();

    internal SettingsSyncService? SettingsSync => _app.SettingsSync;

    internal ToolWindowLauncher ToolWindows => _app.ToolWindows;

    public SettingsDialogViewModel CreateSettingsDialog()
    {
        return new SettingsDialogViewModel(Services,
            _beutlClients,
            ExtensionProvider,
            VersionControl.RequestIdentityAsync,
            _agentWorkspaceHost.RefreshProviders,
            _editorService);
    }
}
