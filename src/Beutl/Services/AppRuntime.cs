using System.Collections.ObjectModel;
using System.Reactive;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Editor.Services.Captions;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.RemoteControl;
using Beutl.RuntimeComponents;
using Beutl.Services.ComputerExports;
using Beutl.Services.ExportNotifications;
using Beutl.Services.ProjectSync;
using Beutl.Services.SleepPrevention;
using Beutl.Views;
using DynamicData;
using DynamicData.Binding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services;

// What Beutl runs once per process, however many main windows are open: the ledger of their projects, the account and
// its API client, the extensions, settings sync, the agent runtime, which window the user is in
// (AppRuntime.Windows.cs), the exit that closes the windows (AppRuntime.Exit.cs), and what Beutl does on its way out
// (AppRuntime.Shutdown.cs). App makes it before the first main window, and MainViewModel, which owns what belongs to one
// window, is given it.
internal sealed partial class AppRuntime
{
    private readonly ILogger _logger = Log.CreateLogger<AppRuntime>();
    private readonly HttpClient _authHttpClient;
    private readonly SettingsSyncLanguageNotifier? _settingsSyncLanguageNotifier;
    private readonly SettingsSyncExtensionsNotifier? _settingsSyncExtensionsNotifier;
    private readonly OutputSleepBlocker _keepsAwakeForComputers;

    // Tests give their own hand-off and their own wait for the package installer.
    public AppRuntime(
        IServiceProvider appServices,
        string sessionId,
        Action<BeutlApiApplication>? shutdownHandoff = null,
        Func<TimeSpan, Task>? waitForPackageInstallerIdle = null)
    {
        AppServices = appServices;
        Configuration = appServices.GetRequiredService<GlobalConfiguration>();
        FrameCacheBudget = new FrameCacheBudget(Configuration.EditorConfig);
        _frameStore = new Lazy<FrameStore>(CreateFrameStore);
        SessionId = sessionId;
        _shutdownHandoff = shutdownHandoff ?? PerformShutdownHandoff;
        _waitForPackageInstallerIdle = waitForPackageInstallerIdle;
        var notifications = appServices.GetRequiredService<INotificationService>();
        var objectTemplates = appServices.GetRequiredService<ObjectTemplateService>();
        _authHttpClient = new HttpClient();
        ExtensionProvider = new ExtensionProvider(Configuration.ExtensionConfig, notifications);
        CaptionCatalog = CaptionCatalog.ComposeWithDefaultElementFactory(
            Beutl.Language.Strings.Subtitle_DefaultTemplate,
            objectTemplates.FindByBaseType(
                typeof(Beutl.Graphics.Drawable)),
            CaptionPresentationDefaults.ElementFactory);
        ApiApplication = new BeutlApiApplication(_authHttpClient, ExtensionProvider, Configuration.ViewConfig, Configuration.UpdateConfig, AppServices);
        _extensionNames = new ExtensionNames(ApiApplication);
        string beutlHome = Path.GetFullPath(BeutlEnvironment.GetHomeDirectoryPath());
        var agentLogger = Log.CreateLogger<AgentRuntimeManager>();
        RuntimeComponentInstaller? nodeInstaller = appServices.GetRequiredService<RuntimeComponentManager>().Find(NodeComponent.ComponentId);
        var agentThreads = new AgentThreadStore(beutlHome);
        AgentRuntimeManager = new AgentRuntimeManager(new WorkerAgentRuntimeBridge(nodeInstaller, agentLogger), agentThreads, logger: agentLogger);
        ContextCommandManager = ApiApplication.GetResource<ContextCommandManager>();
        SettingsSync = SettingsSyncService.Create(
            ApiApplication, Configuration, ContextCommandManager, BeutlEnvironment.GetHomeDirectoryPath(),
            [
                new SettingsSyncColorPalettesDocument(appServices.GetRequiredService<ColorPaletteService>()),
                new SettingsSyncPickerPinsDocument(Preferences.DefaultStore),
                new SettingsSyncBrowserDocument(Beutl.Editor.Components.WebBrowserTab.BrowserProfile.Default),
                new SettingsSyncDockLayoutsDocument(DockLayoutPresetService.Instance),
                new SettingsSyncOutputPresetsDocument(OutputPresetSyncStore.App),
                new SettingsSyncTemplatesDocument(
                    objectTemplates.DirectoryPath, Beutl.NodeGraph.Nodes.Group.GroupNodeTemplates.Default.Directory),
                new SettingsSyncExtensionSettingsDocument(ApiApplication.GetResource<PackageManager>()),
            ]);
        RemoteControl = new RemoteControlService(ApiApplication, notifications,
            new AppRemoteProjectSources(BeutlApplication.Current, Configuration.ViewConfig, AgentRuntimeManager, LoadedProjects,
                new SceneRenderServices(appServices.GetRequiredService<Media.FontManager>(), appServices.GetRequiredService<DecoderRegistry>(),
                    Configuration.EditorConfig, Configuration.ProxyStoreConfig),
                Configuration.EditorConfig, ApiApplication, Configuration, appServices),
            files: null,
            new ComputerExportServices(ExtensionProvider, appServices.GetRequiredService<Media.FontManager>(),
                appServices.GetRequiredService<DecoderRegistry>(), appServices.GetService<RuntimeComponentManager>(), ShowOutput,
                ApiApplication.GetResource<PackageManager>(),
                package => ReceivedExtensions.InstallAsync(ApiApplication, ExtensionStartupRestrictedMode, notifications, package))
            {
                TellEnded = (result, name) => Dispatcher.UIThread.Post(() => appServices.GetService<ExportNotifier>()?.Tell(ExportNotice.Of(result, name))),
            },
            hashes => new AppProjectSyncServices(LoadedProjects, Configuration, appServices.GetService<SharedMediaFolderService>(),
                appServices.GetRequiredService<Media.FontManager>(), hashes, agentThreads));
        // The files that linked computers send and get, for exports and for projects, are on their way for longer than an export runs.
        // Read one after another, so that the last one tells how it is.
        RemoteDesktopHost host = RemoteControl.Host;
        ProjectSynchronizer synchronizer = RemoteControl.Synchronizer!;
        OfflineMediaPlaceholder.IsExpected = synchronizer.IsArriving;
        _keepsAwakeForComputers = new OutputSleepBlocker(
            Observable.FromEventPattern(h => host.DirectConnectionsChanged += h, h => host.DirectConnectionsChanged -= h).Select(_ => Unit.Default)
                .Merge(Observable.FromEvent<Guid>(h => synchronizer.Changed += h, h => synchronizer.Changed -= h).Select(_ => Unit.Default))
                .Synchronize().Select(_ => host.HasDirectConnections || synchronizer.IsReceiving).DistinctUntilChanged(),
            static () => SleepInhibitor.AcquireAsync(Strings.Output_KeepAwakeReason),
            OutputSleepBlocker.DefaultReleaseDelay);
        if (SettingsSync is { } settingsSync)
        {
            _settingsSyncLanguageNotifier = new SettingsSyncLanguageNotifier(settingsSync, notifications);
            _settingsSyncExtensionsNotifier = new SettingsSyncExtensionsNotifier(
                settingsSync, notifications, () => OpenExtensionsLibrary(checkUpdates: false));
        }

        ICoreReadOnlyList<Extension> allExtension = ExtensionProvider.AllExtensions;

        var comparer = SortExpressionComparer<Extension>.Ascending(i => i.Name);
        IObservable<IChangeSet<Extension>> changeSet = allExtension
            .ToObservableChangeSet<ICoreReadOnlyList<Extension>, Extension>()
            .Sort(comparer);

        changeSet.Filter(i => i is ToolTabExtension)
            .Cast(item => (ToolTabExtension)item)
            .Bind(out ReadOnlyObservableCollection<ToolTabExtension>? list1)
            .Subscribe();

        changeSet.Filter(i => i is EditorExtension)
            .Cast(item => (EditorExtension)item)
            .Bind(out ReadOnlyObservableCollection<EditorExtension>? list2)
            .Subscribe();

        changeSet.Filter(i => i is ToolWindowExtension)
            .Cast(item => (ToolWindowExtension)item)
            .Bind(out ReadOnlyObservableCollection<ToolWindowExtension>? list4)
            .Subscribe();

        ToolTabExtensions = list1;
        EditorExtensions = list2;
        ToolWindowExtensions = list4;
    }

    public IServiceProvider AppServices { get; }

    public GlobalConfiguration Configuration { get; }

    public string SessionId { get; }

    // The projects of every main window. Each window has those of its own in a registry on it.
    public LoadedProjects LoadedProjects { get; } = LoadedProjects.Of(BeutlApplication.Current);

    public BeutlApiApplication ApiApplication { get; }

    public ExtensionProvider ExtensionProvider { get; }

    // These lists follow the provider until the process ends, so every window shows them instead of making its own.
    public ReadOnlyObservableCollection<ToolTabExtension> ToolTabExtensions { get; }

    public ReadOnlyObservableCollection<EditorExtension> EditorExtensions { get; }

    public ReadOnlyObservableCollection<ToolWindowExtension> ToolWindowExtensions { get; }

    public ContextCommandManager ContextCommandManager { get; }

    // Settings sync of the signed-in account, which the app's services also hand out. Null when the home's sync files
    // cannot be used.
    public SettingsSyncService? SettingsSync { get; }

    public RemoteControlService RemoteControl { get; }

    public CaptionCatalog CaptionCatalog { get; }

    public AgentRuntimeManager AgentRuntimeManager { get; }

    // One for all windows, so that a tool window that opens once opens once in Beutl.
    public ToolWindowLauncher ToolWindows { get; } = new();

    public ReactivePropertySlim<bool> IsRunningStartupTasks { get; } = new();
}
