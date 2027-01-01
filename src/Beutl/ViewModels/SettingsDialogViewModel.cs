using System.Reactive.Subjects;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Services.ExportNotifications;
using Beutl.ViewModels.SettingsPages;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.ViewModels;

public sealed class SettingsDialogViewModel : IDisposable
{
    private readonly INotificationService _notifications;
    private readonly IServiceProvider _services;
    private readonly BeutlApiApplication _clients;
    private readonly ExtensionProvider _extensionProvider;
    private readonly Action? _refreshAgentProviders;
    private readonly Func<CancellationToken, Task<GitIdentity?>>? _requestIdentity;
    // Removes the development builds of this PC from the extension settings; null without an editor (b-editor/beutl#5431).
    private readonly DevelopmentExtensionReloader? _developmentBuilds;

    private readonly Subject<object> _navigateRequested = new();
    private readonly Lazy<AccountSettingsPageViewModel> _account;
    private readonly Lazy<PrivacySettingsPageViewModel> _privacy;
    private readonly Lazy<FontSettingsPageViewModel> _font;
    private readonly Lazy<KeyMapSettingsPageViewModel> _keyMap;
    private readonly Lazy<ComponentsSettingsPageViewModel> _components;
    private readonly Lazy<BrowserSettingsPageViewModel> _browser = new(() => new BrowserSettingsPageViewModel());
    // The pages with synced settings, which are built again when the scope selector changes whose settings they show.
    private SyncedPages _pages;
    private bool _disposed;

    public SettingsDialogViewModel(IServiceProvider services,
        BeutlApiApplication clients,
        ExtensionProvider extensionProvider,
        Action? refreshAgentProviders = null,
        EditorService? editors = null)
        : this(
            services,
            clients,
            extensionProvider,
            requestIdentity: null,
            refreshAgentProviders: refreshAgentProviders,
            editors: editors)
    {
    }

    internal SettingsDialogViewModel(IServiceProvider services,
        BeutlApiApplication clients,
        ExtensionProvider extensionProvider,
        Func<CancellationToken, Task<GitIdentity?>>? requestIdentity,
        Action? refreshAgentProviders = null,
        EditorService? editors = null)
    {
        _services = services;
        _clients = clients;
        _extensionProvider = extensionProvider;
        _refreshAgentProviders = refreshAgentProviders;
        _requestIdentity = requestIdentity;
        _notifications = services.GetRequiredService<INotificationService>();
        _developmentBuilds = editors is null
            ? null
            : new DevelopmentExtensionReloader(clients.GetResource<PackageManager>(),
                clients.GetResource<InstalledPackageRepository>(), editors, _notifications);
        var configuration = services.GetRequiredService<GlobalConfiguration>();
        // The pages without synced settings always act on this PC.
        _account = new(() => new AccountSettingsPageViewModel(
            _notifications, clients, services.GetService<SettingsSyncService>(),
            services.GetService<RemoteControlService>()));
        _privacy = new(() => new PrivacySettingsPageViewModel(configuration.TelemetryConfig));
        _font = new(() => new FontSettingsPageViewModel(configuration.FontConfig));
        _keyMap = new(() => new KeyMapSettingsPageViewModel(clients.GetResource<ContextCommandManager>(), extensionProvider));
        _components = new(() => new ComponentsSettingsPageViewModel(
            services.GetRequiredService<RuntimeComponentManager>(),
            clients.GetResource<InstalledPackageRepository>().ExistsPackage,
            services.GetService<RuntimeComponentNotifier>()));
        SettingsSync = new SettingsSyncScopeViewModel(services.GetService<SettingsSyncService>(), configuration);
        _pages = new SyncedPages(this);
        SettingsSync.EditedConfigurationChanged += OnEditedConfigurationChanged;
    }

    // Raised after the pages with synced settings got new view models, over the configuration of the environment the
    // scope selector now names. The dialog shows the page it is on again, with the new one.
    internal event EventHandler? SyncedPagesReplaced;

    public TerminalSettingsPageViewModel Terminal => _pages.Terminal.Value;

    // Where the dialog's edits go while settings sync is on, and what its rows show of the other environments.
    internal SettingsSyncScopeViewModel SettingsSync { get; }

    public AccountSettingsPageViewModel Account => _account.Value;

    public ViewSettingsPageViewModel View => _pages.View.Value;

    public EditorSettingsPageViewModel Editor => _pages.Editor.Value;

    public PreviewSettingsPageViewModel Preview => _pages.Preview.Value;

    public PerformanceSettingsPageViewModel Performance => _pages.Performance.Value;

    public VersionControlSettingsPageViewModel VersionControl => _pages.VersionControl.Value;

    public PrivacySettingsPageViewModel Privacy => _privacy.Value;

    public FontSettingsPageViewModel Font => _font.Value;

    public ExtensionsSettingsPageViewModel ExtensionsPage => _pages.Extensions.Value;

    public InformationPageViewModel Information => _pages.Information.Value;

    public KeyMapSettingsPageViewModel KeyMap => _keyMap.Value;

    public AiAgentSettingsPageViewModel AiAgent => _pages.AiAgent.Value;

    public BrowserSettingsPageViewModel Browser => _browser.Value;

    public ComponentsSettingsPageViewModel Components => _components.Value;

    // Every extension that is loaded. They come and go while the dialog is open.
    internal ICoreReadOnlyList<Extension> LoadedExtensions => _extensionProvider.AllExtensions;

    // The page with the settings of an extension.
    internal AnExtensionSettingsPageViewModel CreateExtensionSettingsPage(Extension extension)
        => new(extension, _extensionProvider, _services);

    public void GoToBrowserSettingsPage() => _navigateRequested.OnNext(Browser);
    public void GoToComponentsSettingsPage() => _navigateRequested.OnNext(Components);
    public void GoToAiAgentSettingsPage() => _navigateRequested.OnNext(AiAgent);

    public IObservable<object> NavigateRequested => _navigateRequested;

    public void GoToSettingsPage()
    {
        _navigateRequested.OnNext(Information);
    }

    public void GoToAccountSettingsPage()
    {
        _navigateRequested.OnNext(Account);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        // What the pages write while they are disposed is no edit of another environment.
        SettingsSync.StopRecording();
        SettingsSync.EditedConfigurationChanged -= OnEditedConfigurationChanged;
        _navigateRequested.Dispose();
        if (_browser.IsValueCreated) _browser.Value.Dispose();
        if (_account.IsValueCreated)
            _account.Value.Dispose();

        if (_privacy.IsValueCreated)
            _privacy.Value.Dispose();

        if (_font.IsValueCreated)
            _font.Value.Dispose();

        if (_keyMap.IsValueCreated)
            _keyMap.Value.Dispose();

        if (_components.IsValueCreated)
            _components.Value.Dispose();

        _pages.Dispose();

        // Last, so that an edit a page still writes while it closes is recorded under the dialog's scope.
        SettingsSync.Dispose();
    }

    // The selector's choice changes inside its box's own event, and the page that holds the box is about to be replaced,
    // so the pages are swapped once that event is over. Ahead of the next frame, so that no frame shows the old page.
    private void OnEditedConfigurationChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(ReplaceSyncedPages, DispatcherPriority.Send);

    private void ReplaceSyncedPages()
    {
        if (_disposed || ReferenceEquals(_pages.Configuration, SettingsSync.EditedConfiguration))
            return;

        SyncedPages previous = _pages;
        _pages = new SyncedPages(this);
        try
        {
            SyncedPagesReplaced?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            // After the dialog left the page that showed one of them.
            previous.Dispose();
        }
    }

    // The view models of the pages with synced settings, each created when its page is first shown, over one
    // configuration: this PC's, or the copy that holds another environment's settings (#5192).
    private sealed class SyncedPages : IDisposable
    {
        private readonly SettingsSyncScopeViewModel _settingsSync;

        public SyncedPages(SettingsDialogViewModel owner)
        {
            _settingsSync = owner.SettingsSync;
            GlobalConfiguration configuration = _settingsSync.EditedConfiguration;
            // What is about this PC is neither run nor shown for another environment.
            bool thisPC = !_settingsSync.IsEditingOtherEnvironment;
            AppRuntime? runtime = thisPC ? owner._services.GetService<AppRuntime>() : null;
            Configuration = configuration;
            View = Page(() => new ViewSettingsPageViewModel(
                configuration.ViewConfig,
                runtime is not null ? runtime.RelaunchAsync : null,
                promptsRestartOnLanguageChange: runtime is not null));
            SharedMediaFolderService? sharedMediaFolders =
                thisPC ? owner._services.GetService<SharedMediaFolderService>() : null;
            Editor = Page(() => new EditorSettingsPageViewModel(
                configuration,
                sharedMediaFolders,
                thisPC ? owner._clients : null,
                thisPC ? owner._requestIdentity : null,
                thisPC ? owner._notifications : null,
                thisPC ? owner._services.GetService<ExportNotifier>() : null));
            Preview = Page(() => new PreviewSettingsPageViewModel(configuration.EditorConfig) { ShowsReportedDisplay = thisPC });
            Performance = Page(() => new PerformanceSettingsPageViewModel(
                configuration, thisPC ? owner._notifications : null,
                thisPC ? new VideoSettingsViewModel(owner._extensionProvider, owner._services.GetService<RuntimeComponentManager>()) : null,
                thisPC ? owner._services.GetRequiredService<DecoderRegistry>() : null));
            VersionControl = Page(() => new VersionControlSettingsPageViewModel(configuration.VersionControlConfig));
            Terminal = Page(() => new TerminalSettingsPageViewModel(configuration.TerminalConfig));
            AiAgent = Page(() => new AiAgentSettingsPageViewModel(
                configuration.AiAgentConfig, owner._refreshAgentProviders, probesProviders: thisPC, runtime?.AgentRuntimeManager));
            Extensions = Page(() => new ExtensionsSettingsPageViewModel(owner._extensionProvider, owner._services, configuration,
                thisPC ? owner._developmentBuilds : null));
            Information = Page(() => new InformationPageViewModel(configuration.UpdateConfig));
        }

        public GlobalConfiguration Configuration { get; }

        public Lazy<ViewSettingsPageViewModel> View { get; }

        public Lazy<EditorSettingsPageViewModel> Editor { get; }

        public Lazy<PreviewSettingsPageViewModel> Preview { get; }

        public Lazy<PerformanceSettingsPageViewModel> Performance { get; }

        public Lazy<VersionControlSettingsPageViewModel> VersionControl { get; }

        public Lazy<TerminalSettingsPageViewModel> Terminal { get; }

        public Lazy<AiAgentSettingsPageViewModel> AiAgent { get; }

        public Lazy<ExtensionsSettingsPageViewModel> Extensions { get; }

        public Lazy<InformationPageViewModel> Information { get; }

        public void Dispose()
        {
            DisposeIfCreated(View);
            DisposeIfCreated(Editor);
            DisposeIfCreated(Preview);
            DisposeIfCreated(Performance);
            DisposeIfCreated(VersionControl);
            DisposeIfCreated(AiAgent);
            DisposeIfCreated(Extensions);
            DisposeIfCreated(Information);
        }

        // A page's view model writes while it is created: the first GPU of this PC's list for a name the list does not
        // have, a number put back into its range. Over another environment's configuration none of that is recorded, and
        // the result is how that configuration is from there on.
        private Lazy<T> Page<T>(Func<T> create)
            => new(() =>
            {
                using (_settingsSync.SuspendRecording())
                    return create();
            });

        private static void DisposeIfCreated<T>(Lazy<T> page)
            where T : IDisposable
        {
            if (page.IsValueCreated)
                page.Value.Dispose();
        }
    }
}
