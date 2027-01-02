using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
#if DEBUG
using Avalonia.Diagnostics;
#endif
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.NativeContextMenu;
using Beutl.Controls.PropertyEditors;
using Beutl.Controls.Styling;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.VersionControl;
using Beutl.Graphics.Backend;
using Beutl.Helpers;
using Beutl.Html;
using Beutl.Matting;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Services.ExportNotifications;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.StartupTasks;
using Beutl.Services.Tutorials;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.Core;
using FluentAvalonia.Styling;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using LibraryService = Beutl.Services.LibraryService;

namespace Beutl;

public sealed class App : Application
{
    private static readonly ILogger s_logger = Log.CreateLogger<App>();
    private FluentAvaloniaTheme? _theme;
    private ThemeService? _themeService;
    private AppIconService? _appIconService;
    private AppRuntime? _runtime;
    private MainWindows? _windows;
    // Of the first window, until that window is made.
    private MainViewModel? _firstViewModel;
    private Media.FontWatcher? _fontWatcher;
    private readonly LibraryService _libraryService = new();
    private readonly ObjectTemplateService _objectTemplateService;
    private readonly ITutorialService _tutorialService;
    private readonly GlobalConfiguration _configuration;
    private readonly Media.FontManager _fonts;
    private readonly DecoderRegistry _decoders;
    // The software that is installed while Beutl runs, such as the browser that draws HTML clips.
    private readonly RuntimeComponentManager _components = new();
    // Tells of the exports that end while the user is in another app.
    private readonly ExportNotifier _exportNotifier;
    private readonly RuntimeComponentNotifier _componentNotifier;
    private readonly ExtensionComponentRecorder _componentRecorder;
    // Those of the application, which show in the window used last. Each main window has its own.
    private readonly INotificationService _notifications;
    private readonly Beutl.Editor.Services.Narration.OpenALMicrophones _microphones = new();
    private readonly AppUpdateController _appUpdateController;
    private readonly ColorPaletteService _colorPalettes = new(Preferences.Default, Preferences.DefaultStore.CanSave);
    private readonly EditorServiceRegistry _appServices;
    private readonly SharedMediaFolderService _sharedMediaFolderService;
    private readonly SharedMediaRepositoryService _sharedMediaRepositoryService;
    private readonly string _sessionId;
    private ProxyMediaServices? _proxyMediaServices;
    private Startup? _startUp;
    private LoadSideloadExtensionTask? _sideloadExtensionTask;
    private readonly Speech.TranscriptionService _transcription;
    private readonly Speech.VoiceIsolation.VoiceIsolationService _voiceIsolation;
    private readonly Matting.Interpolation.FrameInterpolationService _frameInterpolation;
    private readonly PeopleFinder _people;
    private readonly SemaphoreSlim _beutlLinkGate = new(1, 1);
    private readonly CancellationTokenSource _activationCts = new();

    public App() : this(new GlobalConfiguration(), string.Empty)
    {
    }

    internal App(GlobalConfiguration configuration, string sessionId)
    {
        _configuration = configuration;
        _notifications = new NotificationService(new NotificationServiceHandler(() => _windows?.FindLastUsedView()));
        _exportNotifier = new ExportNotifier(
            SystemNotifiers.ForCurrentOS(), configuration.EditorConfig, () => _windows?.IsInFront == true, () => _windows?.BringLastUsedToFront());
        _tutorialService = new TutorialServiceHandler(configuration.TutorialConfig, () => _runtime?.LastUsedWindow);
        _appUpdateController = new AppUpdateController(configuration.UpdateConfig, _notifications, () => _runtime);
        _componentNotifier = new RuntimeComponentNotifier(_components, _notifications);
        _componentRecorder = new ExtensionComponentRecorder(_components, BeutlEnvironment.GetHomeDirectoryPath());
        _components.Register(new NodeComponent());
        _decoders = new DecoderRegistry(configuration.ExtensionConfig)
        {
            // HTML clips are drawn by CEF in a worker. It is downloaded without asking when a page first needs it. The preview goes on
            // drawing meanwhile, and the renders that write their output wait for it.
            HtmlPages = new CefHtmlPageProvider(new BackgroundCefInstallPolicy(_components.Register(new CefComponent()))),
            // As with the browser, the models are downloaded when an effect first needs them, and the preview goes on meanwhile.
            BackgroundMattes = MattingHost.Create(_components, () => _decoders!),
        };
        // Its models are listed with the others, and downloaded when someone asks for a transcript.
        _transcription = Speech.TranscriptionService.Create(_components, () => _decoders);
        // It is downloaded when an effect first needs it, and until then the sound stays as it is.
        _voiceIsolation = Speech.VoiceIsolation.VoiceIsolationService.Create(_components);
        _voiceIsolation.RegisterTo(_decoders);
        // The waveforms, and what else was made of sounds, are made again with the voices alone.
        _voiceIsolation.Ready += _decoders.Invalidate;
        // The same, once a slow video is to have frames in between, where the system cannot make them.
        _frameInterpolation = Matting.Interpolation.FrameInterpolationService.Create(_components, () => _decoders);
        _frameInterpolation.RegisterTo(_decoders);
        // The same, once a picture is to follow the people in it.
        _people = PeopleFinder.Create(_components, () => _decoders);
        _components.Installed += installer =>
        {
            if (installer.Component.Refresh == RuntimeComponentRefresh.Media)
                _decoders.Invalidate();
        };
        _fonts = new Media.FontManager(configuration.FontConfig);
        _objectTemplateService = new ObjectTemplateService(new SceneRenderServices(_fonts, _decoders, configuration.EditorConfig, configuration.ProxyStoreConfig));
        _sessionId = sessionId;
        var gitInstallation = new GitInstallationLocator(configuration.VersionControlConfig);
        _sharedMediaFolderService = new SharedMediaFolderService(
            configuration.EditorConfig,
            gitInstallation);
        _sharedMediaRepositoryService = new SharedMediaRepositoryService(gitInstallation);
        _appServices = new EditorServiceRegistry()
            .Add(() => _configuration)
            .Add(() => _fonts)
            .Add(() => _decoders)
            .Add(() => _components)
            .Add(() => _transcription)
            .Add(() => _voiceIsolation)
            .Add(() => _frameInterpolation)
            .Add(() => _people)
            .Add(() => _componentNotifier)
            .Add(() => _notifications)
            .Add(() => _exportNotifier)
            .Add(() => _sharedMediaFolderService)
            .Add(() => _sharedMediaRepositoryService)
            .AddOwned<IAgentNotificationSoundPlayer>(() => new AgentNotificationSoundPlayer())
            .AddOwned<ISoundFilePlayer>(() => new SoundFilePlayer(_decoders, () => _runtime?.PauseScenes()))
            .AddOwned(() => new VideoFilePreviews())
            .Add<Beutl.Editor.Services.Narration.IMicrophones>(() => _microphones)
            .Add(() => _appUpdateController)
            .Add(() => _libraryService)
            .Add(() => _objectTemplateService)
            .AddOwned(() => new FileThumbnailService(_decoders, _objectTemplateService))
            .Add<ITutorialService>(() => _tutorialService)
            .Add(() => _colorPalettes)
            .AddOwned(() => new CopiedElement())
            .Add<ProxyMediaServices>(() => _proxyMediaServices)
            // Created with the runtime's API application, for the Account settings page and the Settings dialog.
            .Add<SettingsSyncService>(() => _runtime?.SettingsSync)
            // Lets the mobile app control this desktop; the Account settings and the mobile preview reach it.
            .Add<RemoteControlService>(() => _runtime?.RemoteControl)
            // For what needs the application and is not made by it, such as the Restart button of the extensions.
            .Add(() => _runtime);
    }

    public override void Initialize()
    {
        using Activity? activity = Telemetry.StartActivity("App.Initialize");

        GlobalConfiguration config = _configuration;
        ViewConfig view = config.ViewConfig;

        // Beutl's own motion reads the setting where it runs (UiMotion.IsReduced); FluentAvalonia has one switch.
        view.ReduceMotion.GetObservable().Subscribe(reduced => FAUISettings.SetAnimationsEnabledAtAppLevel(!reduced));

        GraphicsContextFactory.SelectGpuByName(config.GraphicsConfig.SelectedGpuName.Value);

        AvaloniaXamlLoader.Load(this);
#if DEBUG
        this.AttachDeveloperTools();
#endif
        // Before the first window opens, so that it opens with its icon. The OS integrations wait for ThemeService's
        // first apply below.
        _appIconService = new AppIconService(this, view, AppIconPlatformIntegrations.ForCurrentOS());
        _appIconService.Start();
        RegisterBundledEngineFonts(_fonts);
        MainViewModel first = GetFirstViewModel();
        _startUp = GetRuntime().RunStartupTasks(first);
        GetWindows().Start(first);
        _sideloadExtensionTask = _startUp.GetTask<LoadSideloadExtensionTask>();
        _startUp.WaitAll().ContinueWith(_ => _startUp = null);
        ApplyDockStringOverrides();

        _theme = (FluentAvaloniaTheme)Styles[0];

        activity?.AddEvent(new ActivityEvent("Xaml_Loaded"));

        _themeService = new ThemeService(_theme!, view, new ExtensionContext(_appServices));
        _themeService.Start();

        if (!OperatingSystem.IsWindows())
        {
            _theme.RemoveRange(1, _theme.Count - 1);
        }
    }

    // The same fonts and order as the UI, shared with the standalone MCP server (Beutl.AgentToolkit).
    internal static void RegisterBundledEngineFonts(Media.FontManager fonts)
    {
        Media.BundledFonts.Apply(fonts, CultureInfo.CurrentUICulture);
    }

    private void ApplyDockStringOverrides()
    {
        Resources["ToolChromeControlFloatString"] = DockStrings.ToolChromeControlFloatString;
        Resources["ToolChromeControlDockString"] = DockStrings.ToolChromeControlDockString;
        Resources["ToolChromeControlAutoHideString"] = DockStrings.ToolChromeControlAutoHideString;
        Resources["ToolChromeControlCloseString"] = DockStrings.ToolChromeControlCloseString;

        Resources["ToolTabStripItemFloatString"] = DockStrings.ToolTabStripItemFloatString;
        Resources["ToolTabStripItemFloatAllString"] = DockStrings.ToolTabStripItemFloatAllString;
        Resources["ToolTabStripItemDockString"] = DockStrings.ToolTabStripItemDockString;
        Resources["ToolTabStripItemAutoHideString"] = DockStrings.ToolTabStripItemAutoHideString;
        Resources["ToolTabStripItemCloseString"] = DockStrings.ToolTabStripItemCloseString;

        Resources["ToolPinItemControlFloatString"] = DockStrings.ToolPinItemControlFloatString;
        Resources["ToolPinItemControlShowString"] = DockStrings.ToolPinItemControlShowString;
        Resources["ToolPinItemControlCloseString"] = DockStrings.ToolPinItemControlCloseString;

        Resources["DragPreviewControlFloatString"] = DockStrings.DragPreviewControlFloatString;
    }

    public override void RegisterServices()
    {
        using Activity? activity = Telemetry.StartActivity("App.RegisterServices");

        base.RegisterServices();

        UiExceptionBoundary.Install(Dispatcher.UIThread, _notifications);
        RepeaterAutomation.Install();
        RegisterProcessServices(_libraryService, GetContextCommandManager, () =>
        {
            try
            {
                _proxyMediaServices = new ProxyMediaServices(_configuration, _notifications, _decoders);
            }
            catch (Exception ex)
            {
                s_logger.LogWarning(ex, "Proxy media services failed to initialize.");
            }

            // Making the view model of the first main window is slow too.
            _ = GetFirstViewModel();
            if (ApplicationLifetime is IControlledApplicationLifetime lifetime)
                GetRuntime().RegisterExitHandler(lifetime);
        });
    }

    // The process-wide hooks and registrations that the app and the UI tests share.
    internal static void RegisterProcessServices(LibraryService libraryService, Func<ContextCommandManager?> commands, Action? alongside = null)
    {
        PropertyEditorControls.Install();
        AppHelper.GetContextCommandManager = commands;
        GraphSnapshot.PostToDocumentThread = static write =>
        {
            if (Dispatcher.UIThread.CheckAccess())
                write();
            else
                Dispatcher.UIThread.Post(write);
        };

        // They are slow, so alongside runs with them, first: Parallel.Invoke runs that one on the calling thread.
        Action[] actions = alongside is null
            ? [() => LibraryRegistrar.RegisterAll(libraryService), NodesRegistrar.RegisterAll]
            : [alongside, () => LibraryRegistrar.RegisterAll(libraryService), NodesRegistrar.RegisterAll];
        Parallel.Invoke(actions);

        ReactivePropertyScheduler.SetDefault(UiThreadScheduler.Instance);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        MacOSKeyBindings.Install(this);
        ShowSettingsGestureInApplicationMenu();
        Program.ActivationBroker?.SetHandler(HandleBeutlLink);
        if (this.TryGetFeature<IActivatableLifetime>() is { } activatableLifetime)
        {
            activatableLifetime.Activated += (_, args) =>
            {
                if (args is ProtocolActivatedEventArgs protocol)
                    HandleBeutlLink(protocol.Uri.OriginalString);
            };
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (OperatingSystem.IsMacOS())
                NativeContextMenus.Install();

            MainWindows windows = GetWindows();
            var launches = new LaunchRequests(windows, _startUp?.WaitForOpeningProjects() ?? Task.CompletedTask, HandleBeutlLink);
            // A later start asks for a window over the pipe of the links. It is answered once the first window is there.
            Program.ActivationBroker?.SetWindowHandler(launches.AnswerAsync, launches.AnswerLate);
            // The lifetime shows it.
            windows.CreateWindow(GetFirstViewModel());
            _firstViewModel = null;
            _fontWatcher = new Media.FontWatcher(_fonts, _configuration.FontConfig);
            desktop.Exit += (_, _) =>
            {
                launches.Stop();
                _activationCts.Cancel();
                _fontWatcher.Dispose();
                windows.Dispose();
                _appServices.Dispose();
                _exportNotifier.Dispose();
                _componentNotifier.Dispose();
                _componentRecorder.Dispose();
                _components.Dispose();
                _sharedMediaFolderService.Dispose();
                _sharedMediaRepositoryService.Dispose();
                _objectTemplateService.Dispose();
                _libraryService.Dispose();
            };
            launches.OpenArguments(desktop.Args ?? []);
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal void HandleBeutlLink(string value)
    {
        if (BeutlLinkRequest.TryParse(value, out BeutlLinkRequest? request))
            Dispatcher.UIThread.Post(() => OpenBeutlLinkAsync(request));
    }

    private async void OpenBeutlLinkAsync(BeutlLinkRequest request)
    {
        CancellationToken token = _activationCts.Token;
        bool entered = false;
        try
        {
            await _beutlLinkGate.WaitAsync(token);
            entered = true;
            MainWindows windows = GetWindows();
            await windows.Opened.WaitAsync(token);
            // Authentication and extension registration must finish before creating the store models.
            await WaitStartupTask().AsTask().WaitAsync(token);
            if (GetRuntime().LastUsedWindow is null)
                return;

            this.TryGetFeature<IActivatableLifetime>()?.TryLeaveBackground();
            await windows.OpenLinkAsync(request, GetRuntime().ApiApplication, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            s_logger.LogError(e, "Failed to open a Beutl protocol link.");
            await e.Handle(_notifications);
        }
        finally
        {
            if (entered)
                _beutlLinkGate.Release();
        }
    }

    // windows are mainWindow's own, whenever they are looked at.
    internal static async Task OpenPackageAsync(PackageInstallRequest request,
        IEnumerable<Window> windows, Window mainWindow, MainViewModel main,
        BeutlApiApplication clients, CancellationToken token)
    {
        var package = await clients.GetResource<DiscoverService>().GetPackage(request.PackageName, token);
        token.ThrowIfCancellationRequested();

        ExtensionsPage? page = windows.OfType<ExtensionsPage>().FirstOrDefault();
        if (page == null)
        {
            var viewModel = new ExtensionsPageViewModel(clients, main.EditorService, main.ProjectService);
            if (ToolWindowLauncher.CreateWindow(viewModel.Extension, viewModel, mainWindow, ControlNotifications.GetOrDefault(mainWindow))
                is ExtensionsPage created)
            {
                created.Closed += (_, _) => viewModel.Dispose();
                created.OpenPackage(package, request.Version);
                _ = created.ShowDialog(mainWindow);
            }
        }
        else
        {
            page.OpenPackage(package, request.Version);
            if (page.WindowState == WindowState.Minimized)
                page.WindowState = WindowState.Normal;
            page.Activate();
        }
    }

    public static ContextCommandManager? GetContextCommandManager()
    {
        return ((App)Current!).GetRuntime().ContextCommandManager;
    }

    public static FluentAvaloniaTheme? GetFATheme()
    {
        return (Current as App)?._theme;
    }

    public static async ValueTask WaitStartupTask()
    {
        if (Current is App { _startUp: { } obj })
        {
            await obj.WaitAll();
        }
    }

    public static async ValueTask WaitLoadingExtensions()
    {
        if (Current is App { _startUp: { } obj })
        {
            await obj.WaitLoadingExtensions();
        }
        else if (Current is App { _sideloadExtensionTask: { } sideloadTask })
        {
            await sideloadTask.WaitForAcceptedLoadingAsync();
        }
    }

    public static async ValueTask WaitWindowOpened()
    {
        if (Current is App app)
        {
            await app.GetWindows().Opened.ConfigureAwait(false);
        }
    }

    internal static void CloseEveryWindow()
    {
        (Current as App)?._windows?.CloseAll();
    }

    private AppRuntime GetRuntime()
    {
        return _runtime ??= new AppRuntime(_appServices, _sessionId);
    }

    private MainWindows GetWindows()
    {
        return _windows ??= new MainWindows(
            GetRuntime(), ApplicationLifetime as IClassicDesktopStyleApplicationLifetime, showProgress: ExportProgressDisplays.ForCurrentOS());
    }

    // Only until its window is made: no window is the main one after that.
    private MainViewModel GetFirstViewModel()
    {
        return _firstViewModel ??= GetWindows().CreateViewModel();
    }

    private void AboutBeutlClicked(object? sender, EventArgs e)
    {
        _runtime?.LastUsedWindow?.MenuBar.ShowInformation.Execute();
    }

    private void OpenSettingsClicked(object? sender, EventArgs e)
    {
        // AppKit gives the entry its key before the key map's flyout sees it, and the key is then the one being assigned.
        if (sender is NativeMenuItem { Gesture: { } gesture }
            && (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is { } window
            && FocusedEditCommand.IsCurrentEventKeyDown(window)
            && KeyMapFlyout.TakeMenuKey(gesture))
        {
            return;
        }

        _runtime?.LastUsedWindow?.MenuBar.ShowSettings.Execute();
    }

    // The application menu's entry shows the command's gesture, which is known once the commands are registered, and
    // follows the key map after that.
    private void ShowSettingsGestureInApplicationMenu()
    {
        if (NativeMenu.GetMenu(this)?.Items.OfType<NativeMenuItem>().FirstOrDefault(item => item.Header == Strings.OpenSettingsMenu) is not { } settings)
            return;

        void Show() => settings.Gesture = GetCommandGestureExtension.GetKeyGesture(
            typeof(MainViewExtension), MainViewExtension.ShowSettingsCommandId);

        Task registered = _startUp?.GetTask<LoadPrimitiveExtensionTask>().Task ?? Task.CompletedTask;
        registered.ContinueWith(
            _ => Dispatcher.UIThread.Post(() =>
            {
                Show();
                if (AppHelper.GetContextCommandManager?.Invoke() is { } commands)
                    commands.GesturesChanged += (_, _) => Dispatcher.UIThread.Post(Show);
            }),
            TaskScheduler.Default);
    }
}
