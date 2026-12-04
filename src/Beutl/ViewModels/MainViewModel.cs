using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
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
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.StartupTasks;
using Beutl.ViewModels.ExtensionsPages;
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
    internal IServiceProvider AppServices => _app.AppServices;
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
    internal CaptionDocumentSerializer CaptionSerializer => _app.CaptionCatalog.Serializer;
    private readonly AgentHostEndpoint _agentHostEndpoint;
    private readonly BeutlAgentWorkspaceHost _agentWorkspaceHost;
    private readonly ILogger _logger = Log.CreateLogger<MainViewModel>();
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private Task<bool>? _closeForShutdownTask;
    // The palettes of the active project, given to the color pickers.
    private readonly SerialDisposable _projectColorPalettesAttachment = new();
    private readonly IDisposable _projectColorPalettesSubscription;

    public MainViewModel(IServiceProvider appServices, string sessionId)
        : this(appServices, sessionId, null)
    {
    }

    internal MainViewModel(
        IServiceProvider appServices,
        string sessionId,
        Action<BeutlApiApplication>? shutdownHandoff,
        Func<TimeSpan, Task>? waitForPackageInstallerIdle = null)
        : this(new AppRuntime(appServices, sessionId, shutdownHandoff, waitForPackageInstallerIdle), ownSessions: null)
    {
    }

    // app can be the runtime of other windows too, and this window has its own projects on the ledger of them all. The
    // constructors above make a runtime for this window alone, which shares its projects with the services made beside
    // it without a registry.
    internal MainViewModel(AppRuntime app)
        : this(app, new ProjectSessionRegistry(app.LoadedProjects))
    {
    }

    private MainViewModel(AppRuntime app, ProjectSessionRegistry? ownSessions)
    {
        _app = app;
        _beutlClients = app.ApiApplication;
        _objectTemplateService = AppServices.GetRequiredService<ObjectTemplateService>();
        // Composition root: own the editor-session services here and thread the instances
        // down to child view models and services.
        ProjectSessionRegistry sessions = ownSessions ?? ProjectSessionRegistry.Current;
        _editorService = new EditorService(ExtensionProvider, AppServices, sessions);
        _projectService = new ProjectService(Configuration.ViewConfig, AppServices.GetRequiredService<Beutl.Media.FontManager>(),
            AppServices.GetRequiredService<INotificationService>(), _editorService);
        IDisposable services = sessions.AddServices(_projectService, _editorService);
        _ledgerEntries = ownSessions is null ? services : new CompositeDisposable(services, ownSessions);
        _editorService.ProjectFonts = _projectService.GetFonts;
        _editorService.ActivateLoadedProject = async project => project.Uri is { IsFile: true } uri
            && await _projectService.EnsureSessionAsync(uri.LocalPath) is { } session
            && ReferenceEquals(session.Project, project);
        DecoderRegistry decoders = AppServices.GetRequiredService<DecoderRegistry>();
        // Each loaded project has its own asset host and palettes, in its workspace.
        _editorService.ProjectAssetsFactory = workspace => new ProjectAssetCoordinator(_projectService, workspace, decoders);
        // One coordinator per loaded project, each tracking its own repository.
        _versionControl = new VersionControlCoordinators(_projectService, _editorService);
        ExitPrompt = new RunningOutputsExitPrompt(_editorService);
        _ = new ProjectThumbnailService(_projectService, _editorService, _versionControl);
        var colorPalettes = AppServices.GetRequiredService<Beutl.Controls.PropertyEditors.ColorPaletteService>();
        _projectColorPalettesSubscription = _editorService.ActiveWorkspace.Subscribe(workspace =>
            _projectColorPalettesAttachment.Disposable = workspace.ColorPalettes is { } palettes
                ? colorPalettes.AttachProjectHost(palettes)
                : null);
        _editorService.ApiApplication = _beutlClients;
        // Agents generate with the signed-in account and the AI nodes' executor.
        _agentHostEndpoint = new AgentHostEndpoint(_projectService, _editorService, new AgentHostAiBackend(
            app.AiRequestRecoveryContext,
            _beutlClients.GetResource<IAiEntitlementService>(),
            _beutlClients.GetResource<IAiOperationAvailabilityService>(),
            _beutlClients.GetResource<IAiTranscriptionService>(),
            CreateGenerativeModelCatalog,
            CreateGenerativeNodeExecutor,
            _beutlClients.GetResource<IAiModelCatalogService>(), AppServices.GetRequiredService<DecoderRegistry>(),
            _beutlClients.GetResource<IAiJobClient>()));
        _editorService.BrowserSettingsHost = new BrowserSettingsHost(CreateSettingsDialog);
        _editorService.StorageProviders = new Beutl.Editor.Components.FileBrowserTab.FileBrowserStorageProviderRegistry(
            new BeutlStorageProvider(AppServices.GetRequiredService<INotificationService>(), _beutlClients, CreateSettingsDialog));
        _editorService.AiWorkspaceHost = this;
        string beutlHome = Path.GetFullPath(BeutlEnvironment.GetHomeDirectoryPath());
        var agentWorkspaceHost = _agentWorkspaceHost = new BeutlAgentWorkspaceHost(
            app.AgentRuntimeManager, _agentHostEndpoint, Configuration.AiAgentConfig, beutlHome, CreateSettingsDialog,
            AppServices.GetService<IAgentNotificationSoundPlayer>());
        _editorService.AgentWorkspaceHost = agentWorkspaceHost;
        // An agent thread works on the project file its tab was opened for, which keys that project's session.
        agentWorkspaceHost.ThreadSessions.BeginProjectActivity =
            projectFile => _editorService.ActivityOfFile(projectFile).Begin(SessionActivityKind.AgentThread);

        RepositoryClone = new RepositoryCloneWorkflow(_beutlClients, _projectService, _versionControl, Configuration);
        MenuBar = new MenuBarViewModel(_projectService, _editorService, _versionControl);
        ProjectDiskDeletion = new ProjectDiskDeletion(_projectService, _editorService);
        ProjectDiskRename = new ProjectDiskRename(_projectService, _editorService);
        SceneDiskRename = new SceneDiskRename(_projectService, _editorService);

        IsProjectOpened = _projectService.IsOpened;
        NameOfOpenProject = _projectService.CurrentProject.Select(v =>
                v is { Uri.LocalPath: { } path } ? Path.GetFileName(path) : null)
            .ToReadOnlyReactivePropertySlim();
        WindowTitle = NameOfOpenProject.Select(v => string.IsNullOrWhiteSpace(v) ? "Beutl" : $"Beutl - {v}")
            .ToReadOnlyReactivePropertySlim("Beutl");
        TitleBreadcrumbBar = new TitleBreadcrumbBarViewModel(this, _editorService);
        TitleBarBranch = new TitleBarBranchViewModel(AppServices.GetRequiredService<INotificationService>(),
            _editorService.ProjectVersionControlService,
            _versionControl.IsGitAvailable,
            _versionControl,
            _beutlClients);
        Status = new TitleBarStatusViewModel(
            IsRunningStartupTasks,
            _editorService,
            _agentHostEndpoint,
            _beutlClients.AuthenticatedUser,
            _beutlClients.GetResource<IAiJobMonitor>().Snapshot,
            _beutlClients.GetResource<IAiJobKindRegistry>(),
            OpenAiJobCenter,
            AppServices.GetRequiredService<AppUpdateController>().Status,
            AppServices.GetRequiredService<AppUpdateController>().ShowDialog,
            agentWorkspaceHost.ThreadSessions.RunningCount);

        EditorHost = new EditorHostViewModel(_projectService, _editorService);
        _idleUnloader = new ProjectIdleUnloader(
            _projectService,
            _editorService,
            Configuration.EditorConfig,
            sweepInterval: ProjectIdleUnloader.DefaultSweepInterval);
        ProjectList = new ProjectListViewModel(_projectService, Configuration.ViewConfig, MenuBar, this);

        var paletteService = new CommandPaletteService(
            ContextCommandManager,
            new CommandPaletteHandlerProvider(() => this, _editorService),
            () => MenuBar,
            _editorService,
            ExtensionProvider);
        CommandPalette = new CommandPaletteViewModel(paletteService, _editorService);
        TabSwitcher = new TabSwitcherViewModel(_editorService);

        MenuBar.OpenToolTab.Subscribe(OpenToolTab);
        MenuBar.SwitchEditor.Subscribe(SwitchEditor);
        MenuBar.RenameProject.Subscribe(RenameCurrentProjectAsync);
        MenuBar.RenameScene.Subscribe(RenameSceneTabAsync);
        MenuItems = CreateMenuItems();
        app.AddWindow(this);
    }

    public bool IsDebuggerAttached { get; } = Debugger.IsAttached;

    public ReactivePropertySlim<bool> IsRunningStartupTasks => _app.IsRunningStartupTasks;

    public ReadOnlyReactivePropertySlim<string?> NameOfOpenProject { get; }

    public ReadOnlyReactivePropertySlim<string> WindowTitle { get; }

    public MenuBarViewModel MenuBar { get; }

    public TitleBreadcrumbBarViewModel TitleBreadcrumbBar { get; }

    internal TitleBarBranchViewModel TitleBarBranch { get; }

    public TitleBarStatusViewModel Status { get; }

    public EditorHostViewModel EditorHost { get; }

    public ProjectListViewModel ProjectList { get; }

    // Exposed so views bound to this composition root (MainView, MacWindow) can read the
    // injected singletons via their DataContext.
    internal ProjectService ProjectService => _projectService;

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

    internal SceneDiskRename SceneDiskRename { get; }

    internal async Task RenameCurrentProjectAsync()
    {
        if (_projectService.CurrentProject.Value is { Uri.IsFile: true } project)
            await ProjectDiskRename.RenameAsync(project.Uri.LocalPath);
    }

    internal async Task RenameSceneTabAsync(EditorTabItem? item)
    {
        EditorTabItem? target = item ?? _editorService.SelectedTabItem.Value;
        if (target?.Context.Value?.Object is ProjectSystem.Scene scene)
            await SceneDiskRename.RenameAsync(_projectService.CurrentProject.Value, scene);
    }

    internal async Task<ExportResult> ExportProjectAsync(
        Project project,
        string outputPath,
        IProgress<(string Message, double Progress)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => ExportProjectAsync(project, outputPath, progress, cancellationToken));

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
                    _editorService.SelectedTabItem.Value?.Context.Value is EditViewModel { Player.IsPlaybackActive: false } selected
                    && editors.Contains(selected)
                        ? selected
                        : null;

                // Suspended before anything is awaited, so no edit lands between the request and the copy.
                guards.Push(workspace.SuspendEditors());
                if (shown is not null && project.Uri is { IsFile: true } projectUri)
                    await ProjectThumbnailService.CaptureAndSaveAsync(shown, projectUri.LocalPath, cancellationToken);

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

    internal SettingsSyncService? SettingsSync => _app.SettingsSync;

    public CommandPaletteViewModel CommandPalette { get; }
    public TabSwitcherViewModel TabSwitcher { get; }

    public SettingsDialogViewModel CreateSettingsDialog()
    {
        return new SettingsDialogViewModel(AppServices,
            _beutlClients,
            ExtensionProvider,
            _app.AiPlanCoordinator,
            _agentWorkspaceHost.RefreshProviders);
    }

    public Startup RunStartupTask()
    {
        IsRunningStartupTasks.Value = true;
        var startup = new Startup(_beutlClients, _projectService, _editorService);
        _editorService.ExtensionStartupRestrictedMode = GetExtensionStartupModeAsync(startup);
        _agentHostEndpoint.StartInBackground();
        startup.WaitAll().ContinueWith(_ => IsRunningStartupTasks.Value = false);

        return startup;
    }

    private static async Task<bool> GetExtensionStartupModeAsync(Startup startup)
    {
        await startup.WaitLoadingExtensions().ConfigureAwait(false);
        return startup.GetTask<CrashRecoveryPromptTask>().IsRestrictedMode;
    }

    internal static bool TryGetCurrent([NotNullWhen(true)] out MainViewModel? main)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime
            && lifetime.MainWindow?.DataContext is MainViewModel found)
        {
            main = found;
            return true;
        }

        main = null;
        return false;
    }
}
