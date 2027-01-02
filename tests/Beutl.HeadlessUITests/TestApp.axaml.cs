using Avalonia;
using Avalonia.Markup.Xaml;
using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Helpers;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Beutl.Services.StartupTasks;
using Beutl.UnitTests.Core.RuntimeComponents;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

public sealed class TestApp : Application
{
    // Mirrors LoadPrimitiveExtensionTask's built-in package slot (LocalPackage.Reserved0, which is internal).
    private const int BuiltInExtensionPackageId = 0;

    private MainViewModel? _mainViewModel;
    internal DecoderRegistry Decoders { get; }
    internal Beutl.Media.FontManager Fonts { get; }
    internal NotificationCapture Notifications { get; } = NotificationCapture.CreateForwardingRoot();

    internal Beutl.Editor.Services.Narration.IMicrophones? Microphones { get; set; }
    internal GlobalConfiguration Configuration { get; } = new();
    // What is installed while Beutl runs, as the application has it, without anything in it. A test registers what it needs. Nothing is
    // installed by itself or downloaded.
    internal RuntimeComponentManager Components { get; } = new(
        BeutlEnvironment.GetHomeDirectoryPath(),
        static () => new FakeServer(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "The tests have no network.")))
    {
        AllowsStartupInstallations = false,
    };
    internal Beutl.Services.LibraryService Library { get; } = new();
    internal Beutl.Editor.Services.ObjectTemplateService Templates { get; }
    internal Beutl.Services.Tutorials.ITutorialService Tutorials { get; }
    internal Beutl.Controls.PropertyEditors.ColorPaletteService Palettes { get; } = Beutl.Controls.PropertyEditors.ColorPaletteService.CreateDefault();
    // None unless a test gives one, which has a relay of its own.
    internal Beutl.Services.RemoteControlService? RemoteControl { get; set; }
    internal IExtensionContext ExtensionContext { get; }
    internal IServiceProvider Services { get; }

    // None, unless a test sets its own: a computer that runs the tests has no sound device.
    internal Beutl.Editor.Components.FileBrowserTab.Services.ISoundFilePlayer? SoundPlayer { get; set; }

    // None unless a test gives one: it would list its models among the components.
    internal Beutl.Speech.TranscriptionService? Transcription { get; set; }

    // The same.
    internal Beutl.Matting.PeopleFinder? People { get; set; }

    // The same.
    internal Beutl.Speech.VoiceIsolation.VoiceIsolationService? Voices { get; set; }

    private readonly Beutl.Services.SharedMediaFolderService _sharedMediaFolders;
    private readonly Beutl.Services.SharedMediaRepositoryService _sharedMediaRepositories;

    public TestApp()
    {
        Tutorials = new Beutl.Services.Tutorials.TutorialServiceHandler(Configuration.TutorialConfig);
        Decoders = new DecoderRegistry(Configuration.ExtensionConfig);
        Fonts = new Beutl.Media.FontManager(Configuration.FontConfig);
        Templates = new(new SceneRenderServices(Fonts, Decoders, Configuration.EditorConfig, Configuration.ProxyStoreConfig));
        _sharedMediaFolders = new Beutl.Services.SharedMediaFolderService(
            Configuration.EditorConfig,
            new GitInstallationLocator(Configuration.VersionControlConfig));
        _sharedMediaRepositories = new Beutl.Services.SharedMediaRepositoryService(
            new GitInstallationLocator(Configuration.VersionControlConfig));
        Services = new Beutl.Editor.Services.EditorServiceRegistry()
            .Add(() => Configuration)
            .Add(() => Fonts)
            .Add(() => Decoders)
            .Add(() => Components)
            .Add<Beutl.Speech.TranscriptionService>(() => Transcription)
            .Add<Beutl.Matting.PeopleFinder>(() => People)
            .Add<Beutl.Speech.VoiceIsolation.VoiceIsolationService>(() => Voices)
            .Add(() => _sharedMediaFolders)
            .Add(() => _sharedMediaRepositories)
            .AddOwned(() => new Beutl.Editor.Components.FileBrowserTab.Services.FileThumbnailService(Decoders, Templates))
            .Add<Beutl.Editor.Components.FileBrowserTab.Services.ISoundFilePlayer>(() => SoundPlayer)
            .AddOwned(() => new Beutl.Services.VideoFilePreviews(() => null))
            .Add<Beutl.Services.INotificationService>(() => Notifications)
            .AddOwned(() => new Beutl.Services.AppUpdateController(Configuration.UpdateConfig, Notifications))
            // None unless a test has some, so that no test listens to the microphone of the computer.
            .Add<Beutl.Editor.Services.Narration.IMicrophones>(() => Microphones)
            .Add(() => Library)
            .Add(() => Templates)
            .Add(() => Tutorials)
            .AddOwned(() => new Beutl.Editor.Services.CopiedElement())
            .Add<Beutl.Services.RemoteControlService>(() => RemoteControl)
            .Add(() => Palettes);
        ExtensionContext = new ExtensionContext(Services);
    }

    public override void Initialize()
    {
        Beutl.Controls.RepeaterAutomation.Install();
        Beutl.Testing.Headless.ControlHost.ConfigureWindow = window =>
        {
            if (Beutl.Controls.ControlNotifications.GetNotifications(window) is null)
                Beutl.Controls.ControlNotifications.SetNotifications(window, Notifications);
            if (Beutl.Controls.ControlDecoders.GetDecoders(window) is null)
                Beutl.Controls.ControlDecoders.SetDecoders(window, Decoders);
            if (Beutl.Controls.ControlFonts.GetFonts(window) is null)
                Beutl.Controls.ControlFonts.SetFonts(window, Fonts);
            if (Beutl.Controls.ControlConfiguration.GetConfiguration(window) is null)
                Beutl.Controls.ControlConfiguration.SetConfiguration(window, Configuration);
        };
        AvaloniaXamlLoader.Load(this);
        // The app's AppIconService does this with the setting's icon; the tests start with the default, dark one.
        Beutl.Services.AppIconAssets.Apply(Resources, Beutl.Services.AppIconVariant.Dark);
        App.RegisterBundledEngineFonts(Fonts);
    }

    public override void RegisterServices()
    {
        base.RegisterServices();

        App.RegisterProcessServices(Library, () => GetMainViewModel().ContextCommandManager);
        _ = GetMainViewModel();
        foreach (Extension item in LoadPrimitiveExtensionTask.PrimitiveExtensions)
        {
            item.Load(ExtensionContext);
        }
    }

    public MainViewModel GetMainViewModel()
    {
        if (_mainViewModel is null)
        {
            _mainViewModel = new MainViewModel(Services, "headless-test-session");

            // ContextCommandManager.Attach is a no-op until the extension's commands are registered;
            // AddExtensions alone wires up resolution but not keyboard/command gestures.
            foreach (Extension item in LoadPrimitiveExtensionTask.PrimitiveExtensions)
            {
                _mainViewModel.ContextCommandManager.Register(item);
            }

            // Register the loaded built-in extensions in this MainViewModel's provider; the shell resolves
            // editors and tool tabs through it.
            _mainViewModel.ExtensionProvider.AddExtensions(
                BuiltInExtensionPackageId, LoadPrimitiveExtensionTask.PrimitiveExtensions);
        }

        return _mainViewModel;
    }
}
