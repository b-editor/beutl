using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.VersionControl;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Dispatcher = Avalonia.Threading.Dispatcher;
using Window = Avalonia.Controls.Window;

namespace Beutl.ViewModels;

public partial class EditViewModel : IToolActivityHost, IEditorWindowHost
{
    private readonly EditorServiceRegistry _services;

    public object? GetService(Type serviceType) => _services.GetService(serviceType);

    IDisposable IToolActivityHost.BeginToolActivity()
        => Workspace.Activity.Begin(SessionActivityKind.ToolWork);

    // The one place that knows which window shows this editor: the window of its own while the scene is in one, and the main
    // window, which shows every other scene of its projects.
    Window? IEditorWindowHost.Window => EditorService.WindowOf(this);

    bool IEditorWindowHost.IsWindowClosed => EditorService.IsWindowClosed;

    // What analyzes the media of this scene.
    internal IEnumerable<Beutl.Editor.Components.MediaAnalysis.IMediaAnalysisSession> AnalysisSessions
        => new Beutl.Editor.Components.MediaAnalysis.IMediaAnalysisSession?[] { _backgroundRemoval, _frameInterpolation }
            .OfType<Beutl.Editor.Components.MediaAnalysis.IMediaAnalysisSession>();

    // For tests: every type the registry answers.
    internal IReadOnlyCollection<Type> ServiceTypes => _services.Types;

    private EditorServiceRegistry CreateServices() => new EditorServiceRegistry()
        .Add<FileThumbnailService>(() => EditorService.AppServices.GetRequiredService<FileThumbnailService>())
        .Add<ISoundFilePlayer>(() => EditorService.AppServices.GetService<ISoundFilePlayer>())
        .Add<VideoFileRanges>(() => Workspace.VideoRanges)
        .AddOwned<VideoFilePreviewHost>(() => new VideoFilePreviewHost(this))
        .Add<IVideoFilePreview>(() => this.GetRequiredService<VideoFilePreviewHost>())
        .Add<DecoderRegistry>(() => EditorService.AppServices.GetRequiredService<DecoderRegistry>())
        .Add<RuntimeComponentManager>(() => EditorService.AppServices.GetService<RuntimeComponentManager>())
        .Add<Beutl.Speech.TranscriptionService>(() => EditorService.AppServices.GetService<Beutl.Speech.TranscriptionService>())
        .Add<Beutl.Speech.VoiceIsolation.VoiceIsolationService>(() => EditorService.AppServices.GetService<Beutl.Speech.VoiceIsolation.VoiceIsolationService>())
        .Add<RemoteControlService>(() => EditorService.AppServices.GetService<RemoteControlService>())
        .Add<Beutl.Media.FontManager>(() => _fonts)
        .Add<IEditorWindowHost>(() => this)
        .AddOwned<INotificationService>(() => new WindowNotificationService(
            () => ((IEditorWindowHost)this).Window, EditorService.AppServices.GetRequiredService<INotificationService>()))
        .Add<GlobalConfiguration>(() => EditorService.AppServices.GetRequiredService<GlobalConfiguration>())
        .AddOwned<SceneRenderServices>(CreateRenderServices)
        .Add<LibraryService>(() => EditorService.AppServices.GetRequiredService<LibraryService>())
        .Add<ObjectTemplateService>(() => EditorService.AppServices.GetRequiredService<ObjectTemplateService>())
        .Add<Beutl.Services.Tutorials.ITutorialService>(() => EditorService.AppServices.GetRequiredService<Beutl.Services.Tutorials.ITutorialService>())
        .Add<Beutl.Controls.PropertyEditors.ColorPaletteService>(() => EditorService.AppServices.GetRequiredService<Beutl.Controls.PropertyEditors.ColorPaletteService>())
        .Add<CopiedElement>(() => EditorService.AppServices.GetService<CopiedElement>())
        .Add<Beutl.Api.BeutlApiApplication>(() => EditorService.ApiApplication)
        .Add<IEditorFileUsage>(() => EditorService)
        .Add<Beutl.Editor.Components.WebBrowserTab.IBrowserSettingsHost>(() => EditorService.BrowserSettingsHost)
        .Add<Beutl.Editor.Components.FileBrowserTab.FileBrowserStorageProviderRegistry>(() => EditorService.StorageProviders)
        .Add<Beutl.Editor.Components.FileBrowserTab.IProjectAssetHost>(() => Workspace.ProjectAssets)
        .Add<Beutl.Editor.Components.FileBrowserTab.IProjectMediaUse>(() => Workspace.MediaUse)
        .Add<Beutl.Editor.Components.AgentTab.IAgentWorkspaceHost>(() => EditorService.AgentWorkspaceHost)
        .AddOwned<Beutl.Editor.Components.AgentTab.AgentReviewSession>(() => new Beutl.Editor.Components.AgentTab.AgentReviewSession(this))
        .AddOwned<Beutl.Editor.Components.AgentTab.AgentEditMarks>(() => AgentHost.AgentEditObserver.CreateMarks(this))
        .AddOwned<AgentHost.AgentTurnPlayback>(() => new AgentHost.AgentTurnPlayback(
            this, id => (EditorService.AgentWorkspaceHost as AgentHost.BeutlAgentWorkspaceHost)?.FindTurnScene(HistoryManager, id)))
        .Add<Beutl.Editor.Components.AgentTab.IAgentTurnPlayback>(() => this.GetRequiredService<AgentHost.AgentTurnPlayback>())
        .AddOwned<Beutl.Editor.Components.Helpers.MediaArrivals>(() => new Beutl.Editor.Components.Helpers.MediaArrivals(
            EditorService.ArrivingFiles, () => _mediaReferences.GetReferences(includeSharedReferences: true)))
        .Add<Scene>(() => Scene)
        .Add<EditViewModel>(() => this)
        .Add<IEditorContext>(() => this)
        .Add<ISavableEditorContext>(() => this)
        .Add<IUndoRedoEditorContext>(() => this)
        .Add<IPreviewRenderQuality>(() => this)
        .Add<IFrameCacheInvalidator>(() => this)
        .Add<IHistoryNavigator>(() => this)
        .Add<Beutl.Editor.Components.BackgroundMattes.BackgroundRemovalSession>(() => _backgroundRemoval)
        .Add<Beutl.Editor.Components.MediaAnalysis.FrameInterpolationSession>(() => _frameInterpolation)
        .AddOwned<Beutl.Editor.Components.Clipping.ClippingMonitor>(CreateClippingMonitor)
        .AddOwned<Beutl.Editor.Components.SubjectFraming.SubjectFramingSession>(() => new Beutl.Editor.Components.SubjectFraming.SubjectFramingSession(
            this, EditorService.AppServices.GetService<Beutl.Matting.PeopleFinder>()))
        .AddOwned<Beutl.Editor.Components.Narration.NarrationSession>(() =>
            EditorService.AppServices.GetService<Beutl.Editor.Services.Narration.IMicrophones>() is { } microphones
                ? new Beutl.Editor.Components.Narration.NarrationSession(this, Scene, microphones)
                : null!)
        .Add<Beutl.Editor.Components.SubjectFraming.ISceneShapeCopier>(() => EditorService.SceneShapeCopier)
        .Add<HistoryManager>(() => HistoryManager)
        .Add<AutoSaveService>(() => _autoSaveService)
        .Add<IProjectVersionControlService>(() => Workspace.ProjectVersionControlService.Value)
        .Add<IReadOnlyReactiveProperty<IProjectVersionControlService?>>(() => Workspace.ProjectVersionControlService)
        .Add<IProjectVersionControlCoordinator>(() => Workspace.VersionControl)
        .Add<IProjectFileWriteAdmission>(() => Workspace)
        .Add<ITimelineOptionsProvider>(() => _timelineOptionsProvider)
        .Add<IEditorClock>(() => _editorClock)
        .Add<IEditorSelection>(() => _editorSelection)
        .Add<IEffectComparisonSelection>(() => Player)
        .AddOwned<Beutl.Editor.Components.Helpers.NewTextEditing>(() => new Beutl.Editor.Components.Helpers.NewTextEditing())
        .AddOwned<Beutl.Editor.Components.PropertyEditors.Services.OpenBrush>(() => new Beutl.Editor.Components.PropertyEditors.Services.OpenBrush())
        .AddOwned<Beutl.Editor.Components.PropertyEditors.Services.FieldKeyFrameNavigation>(() => new Beutl.Editor.Components.PropertyEditors.Services.FieldKeyFrameNavigation(this, SeekToAdjacentKeyFrame))
        .AddOwned<IPropertyLinkSelection>(() => new PropertyLinkSelectionService(this.GetRequiredService<INotificationService>()))
        .Add<IElementAdder>(() => _elementAdder)
        .Add<IClipboardGateway>(() => _clipboardGateway)
        .Add<IPreviewPlayer>(() => Player)
        .Add<Beutl.Editor.Components.Helpers.IFullScaleFrameRenderer>(() => Player)
        .Add<Beutl.Editor.Components.Helpers.IPreviewEyedropper>(() => Player)
        .Add<Beutl.Editor.Components.Helpers.IPreviewPuppetPinEditor>(() => Player)
        .Add<Beutl.Editor.Components.Helpers.IPreviewSubjectPicker>(() => Player)
        .Add<Beutl.Editor.Components.Helpers.IPreviewCutoutBrush>(() => Player)
        .Add<Beutl.Editor.Components.Helpers.IPreviewColorMatcher>(() => Player)
        .Add<Beutl.Editor.Components.Helpers.IToolDockHost>(() => DockHost)
        .Add<IToolActivityHost>(() => this)
        .Add<Beutl.Editor.Components.Helpers.IExtensionFinder>(() => EditorService.AppServices.GetService<AppRuntime>())
        .Add<Beutl.Editor.Components.OutputTab.IOutputRunHost>(() => Workspace)
        .Add<Beutl.Editor.Components.OutputTab.IOutputPresetStore>(() => OutputPresetService.Instance)
        .Add<Beutl.Editor.Components.MissingMediaTab.IMediaRepairHost>(() => this)
        .Add<Beutl.Editor.Components.Helpers.ISharedMediaFolderHost>(
            () => EditorService.AppServices.GetService<SharedMediaFolderService>())
        .Add<Beutl.Editor.Components.UndisplayableDataTab.IUndisplayableDataNavigator>(() => this)
        .Add<Beutl.Editor.Components.Scene3DTab.IScene3DTabHost>(() => this)
        .Add<Beutl.Editor.Services.ISceneLocator>(() => this)
        .Add<IProjectScenes>(() => this)
        .Add<PathEditorViewModel>(() => Player?.PathEditor)
        .Add<FrameCacheManager>(() => FrameCacheManager.Value)
        .Add<IBufferStatus>(() => BufferStatus)
        .Add<Beutl.Api.Services.ExtensionProvider>(() => ExtensionProvider)
        // The lease-backed view, for editor components that offer work to extensions.
        .Add<IExtensionProvider>(() => ExtensionProvider)
        // The swap-stable facades, so a cached reference survives a store-root or cap change.
        .Add<IProxyStore>(() => EditorService.AppServices.GetService<ProxyMediaServices>()?.StoreFacade)
        .Add<IProxyResolver>(() => EditorService.AppServices.GetService<ProxyMediaServices>()?.ResolverFacade)
        .Add<IProxyJobQueue>(() => EditorService.AppServices.GetService<ProxyMediaServices>()?.QueueFacade)
        .Add<ProxyEvictionService>(() => EditorService.AppServices.GetService<ProxyMediaServices>()?.EvictionService)
        .Add<IProxyStoreCapInfo>(() => EditorService.AppServices.GetService<ProxyMediaServices>()?.CapInfoFacade)
        .AddOwned<ISceneTimeRangeService>(() => new SceneTimeRangeService(HistoryManager))
        .AddOwned<IElementResizeService>(() => new ElementResizeService(HistoryManager, this.GetRequiredService<GlobalConfiguration>().EditorConfig, this.GetRequiredService<DecoderRegistry>()))
        .AddOwned<IElementSlipService>(() => new ElementSlipService(HistoryManager, this.GetRequiredService<DecoderRegistry>()))
        .AddOwned<IElementDuplicateService>(() => new ElementDuplicateService(HistoryManager, this.GetRequiredService<GlobalConfiguration>().EditorConfig))
        .AddOwned<IElementMoveService>(() => new ElementMoveService(
            HistoryManager, this.GetRequiredService<GlobalConfiguration>().EditorConfig, (IElementDuplicateService)GetService(typeof(IElementDuplicateService))!))
        .AddOwned<IElementGapService>(() => new ElementGapService(HistoryManager, this.GetRequiredService<GlobalConfiguration>().EditorConfig))
        .AddOwned<SceneFileImporter>(() => new SceneFileImporter(
            _elementAdder, this.GetRequiredService<DecoderRegistry>(), this.GetRequiredService<ObjectTemplateService>(),
            this.GetRequiredService<INotificationService>(), _elementAdder.HasFileSourceOverride, editor: this))
        .AddOwned<IElementClipboardService>(() => new ProjectFileWriteClipboardService(
            Workspace,
            new ElementClipboardService(
                HistoryManager, this.GetRequiredService<GlobalConfiguration>().EditorConfig,
                _clipboardGateway,
                (IElementDuplicateService)GetService(typeof(IElementDuplicateService))!,
                static () => ElementAccentColorGenerator.GenerateColor(typeof(Beutl.Graphics.SourceImage).FullName!),
                this.GetRequiredService<SceneFileImporter>(),
                new CaptionTemplateChooser(this).ChooseForPasteAsync, editor: this,
                copied: this.GetService<CopiedElement>()), _autoSaveCancellation.Token))
        .AddOwned<IElementStructureService>(() => new ElementStructureService(HistoryManager, this.GetRequiredService<GlobalConfiguration>().EditorConfig, this.GetRequiredService<DecoderRegistry>()))
        .AddOwned<IElementAlignmentService>(() => new ElementAlignmentService(HistoryManager, this.GetRequiredService<GlobalConfiguration>().EditorConfig))
        .AddOwned<IElementGroupService>(() => new ElementGroupService(HistoryManager, this.GetRequiredService<GlobalConfiguration>().EditorConfig))
        .AddOwned<IElementAttributeService>(() => new ElementAttributeService(
            HistoryManager, this.GetRequiredService<LibraryService>()))
        .AddOwned<ITransitionEditorService>(() => new Beutl.Editor.Components.TransitionTab.TransitionEditorService(this))
        .AddOwned<IElementNudgeService>(() => _elementNudgeService = CreateNudgeService())
        .AddOwned<ILayerMoveService>(() => new LayerMoveService(HistoryManager))
        .AddOwned<ILayerAttributeService>(() => new LayerAttributeService(HistoryManager))
        .AddOwned<ISceneSettingsService>(() => new SceneSettingsService(HistoryManager))
        .AddOwned<IKeyFrameClipboardService>(() => new KeyFrameClipboardService(HistoryManager))
        .AddOwned<INodeGraphMutationService>(() => new NodeGraphMutationService(
            HistoryManager, () => this.GetRequiredService<IEditorClock>().CurrentTime.Value))
        .AddOwned<IElementObjectService>(() => new ElementObjectService(HistoryManager))
        .AddOwned<IPropertyEditorFactory>(() => new Beutl.Editor.Components.PropertyEditors.Services.PropertyEditorFactoryAdapter(ExtensionProvider))
        .AddOwned<IPropertiesEditorFactory>(() => new Beutl.Editor.Components.PropertyEditors.Services.PropertiesEditorFactoryImpl(ExtensionProvider));

    private ElementNudgeService CreateNudgeService()
    {
        // The debounce timer fires off the UI thread; post the commit back so it serializes
        // with other editing ops.
        var nudge = new ElementNudgeService(HistoryManager, this.GetRequiredService<GlobalConfiguration>().EditorConfig, action => Dispatcher.UIThread.Post(action));
        // Drain pending nudges before Undo / Redo / JumpTo so they don't merge into the next
        // history transaction.
        HistoryManager.BeforeMutation
            .Subscribe(_ => nudge.Flush())
            .DisposeWith(_disposables);
        return nudge;
    }
}
