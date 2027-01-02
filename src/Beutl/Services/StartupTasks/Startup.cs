using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.RuntimeComponents;
using Beutl.Services.Tutorials;
using Beutl.ViewModels.ExtensionsPages;
using Microsoft.Extensions.DependencyInjection;
using NuGet.Versioning;

namespace Beutl.Services.StartupTasks;

public sealed class Startup
{
    private readonly Dictionary<Type, Lazy<StartupTask>> _tasks = [];
    private readonly BeutlApiApplication _apiApp;
    // Not those of the first main window, as the startup belongs to the application and some of its tasks stay.
    private readonly IServiceProvider _appServices;
    // Those of the first main window. Null once the startup is over, as some of its tasks stay for as long as the process
    // does, and the window can close before.
    private ProjectService? _projectService;
    private EditorService? _editorService;
    private Func<bool>? _isWindowOpen;
    // Opens another main window beside the first one and returns its project service, or null when none opens.
    private Func<ProjectService?>? _openWindow;

    public Startup(BeutlApiApplication apiApp, ProjectService projectService, EditorService editorService)
        : this(apiApp, editorService.AppServices, projectService, editorService, static () => true, static () => null)
    {
    }

    // isWindowOpen says whether the window of the services is still open, and openWindow opens another one beside it for the
    // projects that come back after a crash, both on the UI thread.
    internal Startup(
        BeutlApiApplication apiApp, IServiceProvider appServices, ProjectService projectService, EditorService editorService,
        Func<bool> isWindowOpen, Func<ProjectService?> openWindow)
        : this(apiApp, projectService, editorService,
            appServices.GetRequiredService<GlobalConfiguration>().LastStartedVersion, isWindowOpen, appServices, openWindow)
    {
    }

    internal Startup(
        BeutlApiApplication apiApp, ProjectService projectService, EditorService editorService, string lastStartedVersion,
        Func<bool>? isWindowOpen = null, IServiceProvider? appServices = null, Func<ProjectService?>? openWindow = null, TimeSpan? extensionUpdateWait = null)
    {
        _apiApp = apiApp;
        _appServices = appServices ?? editorService.AppServices;
        _projectService = projectService;
        _editorService = editorService;
        _isWindowOpen = isWindowOpen ?? (static () => true);
        _openWindow = openWindow ?? (static () => null);
        IsAppUpgrade = NuGetVersion.TryParse(lastStartedVersion, out var previous) && NuGetVersion.Parse(BeutlApplication.Version) > previous;
        ExtensionUpdateWait = extensionUpdateWait;
        Initialize();
    }

    internal INotificationService Notifications => _appServices.GetRequiredService<INotificationService>();

    internal GlobalConfiguration Configuration => _appServices.GetRequiredService<GlobalConfiguration>();

    internal bool IsAppUpgrade { get; }

    // Test seam: how long loading the extensions waits for updates.
    internal TimeSpan? ExtensionUpdateWait { get; }

    private async void Initialize()
    {
        using (Activity? activity = Telemetry.StartActivity("Startup"))
        {
            RegisterAll();
            await WaitAll().ConfigureAwait(false);
        }

        _projectService = null;
        _editorService = null;
        _isWindowOpen = null;
        _openWindow = null;
    }

    public async Task WaitAll()
    {
        await Task.WhenAll(_tasks.Values.Select(v => v.Value.Task)).ConfigureAwait(false);
    }

    // Waits for what opening a project that Beutl was started with needs: the extensions, the components, and the projects that
    // come back after a crash, which have the first window before it.
    internal Task WaitForOpeningProjects() => WaitForOpeningProjects(_tasks.Select(task => (task.Key, task.Value.Value.Task)));

    // Those that ask a server are left out, so that a slow one does not hold the projects back. Any other task is waited for.
    internal static Task WaitForOpeningProjects(IEnumerable<(Type Type, Task Task)> tasks)
        => Task.WhenAll(tasks.Where(task => task.Type != typeof(AuthenticationTask) && task.Type != typeof(SettingsSyncTask)
            && task.Type != typeof(CheckForUpdatesTask) && task.Type != typeof(CheckForPackageUpdatesTask)).Select(task => task.Task));

    // For the startup tasks, while they run.
    internal PackageOperationHandler CreatePackageOperations() => new(_apiApp, _editorService!, _projectService!, Notifications);

    // What a notification about packages opens, over the window used last when the user clicks.
    internal void OpenExtensionsLibrary() => _appServices.GetService<AppRuntime>()?.OpenExtensionsLibrary(checkUpdates: true);

    // Quits Beutl as Exit does and starts it again, which applies the extension updates that wait.
    internal async void Relaunch()
    {
        try
        {
            if (_appServices.GetService<AppRuntime>() is { } runtime)
                await runtime.RelaunchAsync();
        }
        catch (Exception e)
        {
            await e.Handle(Notifications);
        }
    }

    public async Task WaitLoadingExtensions()
    {
        LoadInstalledExtensionTask t1 = GetTask<LoadInstalledExtensionTask>();
        LoadPrimitiveExtensionTask t2 = GetTask<LoadPrimitiveExtensionTask>();
        await Task.WhenAll(t1.Task, t2.Task).ConfigureAwait(false);

        LoadSideloadExtensionTask t3 = GetTask<LoadSideloadExtensionTask>();
        await t3.WaitForAcceptedLoadingAsync().ConfigureAwait(false);
        await GetTask<LoadDevelopmentExtensionTask>().Task.ConfigureAwait(false);
    }

    public T GetTask<T>()
        where T : StartupTask
    {
        return (T)_tasks[typeof(T)].Value;
    }

    private void RegisterAll()
    {
        Register(() => new AuthenticationTask(_apiApp, Notifications));
        Register(() => new SettingsSyncTask(
            GetTask<AuthenticationTask>(),
            _appServices.GetService<SettingsSyncService>()));
        Register(() => new ResolvePackageDependenciesTask(
            _apiApp.GetResource<InstalledPackageRepository>(),
            _apiApp.GetResource<PackageInstaller>()));
        Register(() => new CrashRecoveryPromptTask(Configuration.ViewConfig));
        Register(() => new LoadInstalledExtensionTask(
            _apiApp.GetResource<PackageManager>(), this));
        Register(() => new LoadPrimitiveExtensionTask(
            _apiApp.GetResource<PackageManager>(),
            _appServices.GetRequiredService<ITutorialService>()));
        Register(() => new LoadSideloadExtensionTask(_apiApp.GetResource<PackageManager>(), this));
        Register(() => new LoadDevelopmentExtensionTask(_apiApp.GetResource<PackageManager>(), this));
        Register(() => new InstallComponentsTask(this, _appServices.GetRequiredService<RuntimeComponentManager>()));
        Register(() => new AfterLoadingExtensionsTask(this));
        Register(() => new RestoreLastProjectTask(this, _projectService!, _isWindowOpen!, _openWindow!));
        Register(() => new CheckForUpdatesTask(_apiApp, _appServices));
        Register(() => new CheckForPackageUpdatesTask(this, _apiApp.GetResource<PackageManager>(), _apiApp));
    }

    private void Register<T>(Func<T> factory)
        where T : StartupTask
    {
        _tasks.Add(typeof(T), new Lazy<StartupTask>(() => factory()));
    }
}
