using System.Collections.Concurrent;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MediaAnalysis;
using Beutl.Editor.Components.MissingMediaTab;
using Beutl.Editor.Observers;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using Dispatcher = Avalonia.Threading.Dispatcher;

namespace Beutl.ViewModels;

public sealed partial class EditViewModel
    : ISavableEditorContext, IUndoRedoEditorContext, ISupportAutoSaveEditorContext,
        IPreviewRenderQuality, IFrameCacheInvalidator, IHistoryNavigator
{
    private readonly ILogger _logger = Log.CreateLogger<EditViewModel>();
    private readonly AutoSaveService _autoSaveService = new();
    private readonly CancellationTokenSource _autoSaveCancellation = new();

    // Auto save cannot be turned off by users; tests suppress it to hold edits in memory.
    internal static bool IsAutoSaveSuppressedForTesting { get; set; }
    private readonly HistoryMutationPlaybackGuard _historyMutationPlaybackGuard = new();
    // Null where the host has no model that removes backgrounds.
    private readonly BackgroundRemovalSession? _backgroundRemoval;
    private readonly FrameInterpolationSession? _frameInterpolation;

    private readonly CompositeDisposable _disposables = [];
    private readonly Beutl.Media.FontManager _fonts;
    private readonly Beutl.Media.FontManager _bundledFonts;
    private readonly TimelineOptionsProviderImpl _timelineOptionsProvider;
    private readonly EditorClockImpl _editorClock;
    private readonly EditorSelectionImpl _editorSelection;
    private readonly ElementAdderImpl _elementAdder;
    private ElementNudgeService? _elementNudgeService;
    private readonly IClipboardGateway _clipboardGateway = new Beutl.Editor.Components.Services.AvaloniaClipboardGateway();
    private volatile bool _viewStateSaveSuppressed;
    private readonly HashSet<string> _pendingProxyInvalidations = new(StringComparer.Ordinal);
    private bool _proxyInvalidationScheduled;
    private volatile bool _disposed;
    private readonly ReadOnlyReactivePropertySlim<bool> _isOnScreen;

    internal bool IsDisposingOrDisposed => _disposed;

    public EditViewModel(Scene scene, Beutl.Api.Services.ExtensionProvider extensionProvider, EditorService editorService)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(extensionProvider);
        ArgumentNullException.ThrowIfNull(editorService);

        _logger.LogInformation("Initializing EditViewModel for Scene ({SceneId}).", scene.Id.Value);

        Scene = scene;
        ExtensionProvider = extensionProvider;
        EditorService = editorService;
        // The files, outputs and version control of the scene's own project, which need not be the active one by
        // the time this editor saves or renders.
        Workspace = editorService.WorkspaceFor(scene);
        SceneId = scene.Id.Value.ToString();
        // A fork of the open project's fonts (or the host's, for a scene outside it), which the editor's services,
        // renders and font pickers resolve with.
        Beutl.Media.FontManager hostFonts = editorService.AppServices.GetRequiredService<Beutl.Media.FontManager>();
        Beutl.Media.FontManager projectFonts = editorService.ProjectFonts?.Invoke(scene.FindHierarchicalParent<Project>()) ?? hostFonts;
        _fonts = projectFonts.Fork();
        // A repair loads the fonts it copies into the project's fork, which the project's other scenes share; without
        // one, into this editor's.
        _bundledFonts = ReferenceEquals(projectFonts, hostFonts) ? _fonts : projectFonts;
        _services = CreateServices();
        _missingMediaDetector = new MissingMediaService(this.GetRequiredService<Beutl.Media.FontManager>(), this.GetRequiredService<DecoderRegistry>());

        _timelineOptionsProvider = new TimelineOptionsProviderImpl(scene)
            .DisposeWith(_disposables);
        _editorClock = new EditorClockImpl(scene)
            .DisposeWith(_disposables);
        _editorSelection = new EditorSelectionImpl()
            .DisposeWith(_disposables);

        PreviewScale = new ReactivePropertySlim<RenderScale>(RenderScale.Full)
            .DisposeWith(_disposables);

        // On-screen previewer size (physical px), used by RenderScale.FitToPreviewer.
        PreviewSurfaceSize = new ReactivePropertySlim<Beutl.Graphics.Size>(default)
            .DisposeWith(_disposables);

        IObservable<(PixelSize FrameSize, float OutputScale)> frameSizeAndScale =
            scene.FrameSize.GetObservable()
                .CombineLatest(PreviewScale, PreviewSurfaceSize,
                    (frameSize, scale, surface) => (FrameSize: frameSize, OutputScale: scale.ResolveOutputScale(frameSize, surface)))
                .DistinctUntilChanged();

        Renderer = frameSizeAndScale
            .Select(t => CreatePreviewRenderer(Scene, t.OutputScale))
            .DisposePreviousValue()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables)!;
        var composerSettings = new ReactivePropertySlim<(PixelSize FrameSize, int SampleRate, AudioChannelLayout ChannelLayout)>(
                (Scene.FrameSize.Value, Scene.GetSampleRate(), Scene.GetChannelLayout()))
            .DisposeWith(_disposables);
        Composer = composerSettings
            .Select(t => CreateComposer(Scene, t.SampleRate, t.ChannelLayout))
            .DisposePreviousValue()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables)!;

        EditorConfig config = this.GetRequiredService<GlobalConfiguration>().EditorConfig;
        _isOnScreen = editorService.IsSelectedEditor(this)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables)!;
        FrameCacheBudget frameCacheBudget = editorService.FrameCacheBudget;

        _frames = CreateSceneFrames(scene);
        PixelSize logicalSize = scene.FrameSize.Value;
        // Derived from Renderer so the swap is ordered: cache subscribers see the new Renderer.
        FrameCacheManager = Renderer
            .Select(renderer => CreateFrameCache(renderer, _frames))
            .DisposePreviousValue()
            .Do(cache =>
            {
                // Different logical sizes can have the same preview dimensions. Invalidate after the
                // previous cache handed its frames to the store and before the player sees this one.
                if (logicalSize != cache.FrameSize) cache.Invalidate();
                logicalSize = cache.FrameSize;
            })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables)!;
        _isOnScreen.Skip(1)
            .Subscribe(onScreen =>
            {
                if (_disposed || FrameCacheManager.Value is not { IsDisposed: false } cache)
                    return;

                frameCacheBudget.SetOnScreen(cache, onScreen);
            })
            .DisposeWith(_disposables);
        // Each renderer brings its own compositor. A replaced one is disposed and reports no more.
        Renderer.Subscribe(renderer =>
        {
            renderer.Compositor.NestedSceneEdited += OnNestedSceneEdited;
            renderer.Compositor.NestedFrameCacheInvalidated += OnNestedFrameCacheInvalidated;
        }).DisposeWith(_disposables);

        Player = new PlayerViewModel(this);
        Scene.FrameSize.GetObservable()
            .CombineLatest(Scene.SampleRate.GetObservable(), Scene.ChannelLayout.GetObservable(),
                (frameSize, _, _) => (frameSize, Scene.GetSampleRate(), Scene.GetChannelLayout()))
            .DistinctUntilChanged()
            .Skip(1)
            .Select(settings => Observable.FromAsync(async () =>
            {
                // Retire the device queue before disposing the composer it is reading.
                await Player.Pause();
                return settings;
            }))
            .Switch()
            .ObserveOnUIDispatcher()
            .Subscribe(settings => composerSettings.Value = settings, ex => _logger.LogError(ex, "Could not replace the composer."))
            .DisposeWith(_disposables);
        Scene.FrameRate.GetObservable()
            .Select(_ => Scene.GetFrameRate())
            .DistinctUntilChanged()
            .Skip(1)
            .Select(_ => Observable.FromAsync(async () => await Player.Pause()))
            .Switch()
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (_disposed || FrameCacheManager.Value.IsDisposed) return;
                // Its frames have other numbers now.
                Player.SkippedFrames.Restore(Scene.GetFrameRate(), []);
                FrameCacheManager.Value.Invalidate();
                Player.QueuePreviewRender();
            }, ex => _logger.LogError(ex, "Could not change frame rate."))
            .DisposeWith(_disposables);
        this.GetRequiredService<GlobalConfiguration>().EditorConfig.PreviewSourceMode.GetObservable()
            .Skip(1)
            .Subscribe(_ =>
            {
                FrameCacheManager.Value.Invalidate();
                // Clearing the cache alone leaves a paused viewport showing the old decode path until
                // an unrelated edit/scrub; queue a render so the switch is visible immediately.
                Player.QueuePreviewRender();
            })
            .DisposeWith(_disposables);
        this.GetRequiredService<GlobalConfiguration>().ProxyStoreConfig.DefaultPreset.GetObservable()
            .Skip(1)
            .Subscribe(_ =>
            {
                FrameCacheManager.Value.Invalidate();
                Player.QueuePreviewRender();
            })
            .DisposeWith(_disposables);
        // What was drawn without software that is installed by now, or with media that no decoder could open before, is drawn again.
        DecoderRegistry decoders = this.GetRequiredService<DecoderRegistry>();
        IObservable<System.Reactive.Unit> drawAgain = Observable
            .FromEventPattern(handler => decoders.DecodersChanged += handler, handler => decoders.DecodersChanged -= handler)
            .Select(_ => System.Reactive.Unit.Default);
        if (this.GetService<RuntimeComponentManager>() is { } components)
        {
            drawAgain = drawAgain.Merge(Observable
                .FromEvent<RuntimeComponentInstaller>(handler => components.Installed += handler, handler => components.Installed -= handler)
                .Where(installer => installer.Component.Refresh == RuntimeComponentRefresh.Frames)
                .Select(_ => System.Reactive.Unit.Default));
        }

        // While a video is looked at, a matte comes every moment, and each time everything that is cached is drawn anew.
        if (decoders.BackgroundMattes is { } mattes)
        {
            drawAgain = drawAgain.Merge(Observable
                .FromEventPattern(handler => mattes.MatteAdded += handler, handler => mattes.MatteAdded -= handler)
                .Select(_ => System.Reactive.Unit.Default)
                .Sample(TimeSpan.FromMilliseconds(250)));
        }

        // The same for the frames between those of a slow video.
        if (decoders.FrameInterpolation is { } interpolation)
        {
            drawAgain = drawAgain.Merge(Observable
                .FromEventPattern(handler => interpolation.FrameAdded += handler, handler => interpolation.FrameAdded -= handler)
                .Select(_ => System.Reactive.Unit.Default)
                .Sample(TimeSpan.FromMilliseconds(250)));
        }

        drawAgain
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (!_disposed && !FrameCacheManager.Value.IsDisposed)
                    ((IMediaRepairHost)this).ClearRenderCaches();
            })
            .DisposeWith(_disposables);
        _fonts.Changed += OnFontsChanged;
        Disposable.Create(() => _fonts.Changed -= OnFontsChanged)
            .DisposeWith(_disposables);

        // Subscribe through the swap-stable facade so a store-root change keeps delivering Changed events
        // (the facade forwards them to the rebuilt store) instead of leaving this bound to the old one.
        if (this.GetService<Beutl.Media.Proxy.IProxyStore>() is { } proxyStore)
        {
            proxyStore.Changed += OnProxyStoreChanged;
            Disposable.Create(() => proxyStore.Changed -= OnProxyStoreChanged)
                .DisposeWith(_disposables);
        }

        config.PropertyChanged += OnEditorConfigPropertyChanged;

        HookCommandStateNotifier();
        var sequenceGenerator = new OperationSequenceGenerator();
        var observer = new CoreObjectOperationObserver(null, Scene, sequenceGenerator)
            .DisposeWith(_disposables);
        _operations = observer.Operations;
        // Each operation as it happens, not at the commit: a query between commits must see it too.
        _mediaReferences = new MediaReferenceIndex(Scene);
        observer.Operations.Subscribe(_mediaReferences.Invalidate)
            .DisposeWith(_disposables);
        _propertyReferences = new PropertyReferenceIndex(Scene);
        observer.Operations.Subscribe(_propertyReferences.Invalidate)
            .DisposeWith(_disposables);
        _unsavedElements = new EditedElements(Scene);
        observer.Operations.Subscribe(_unsavedElements.Add)
            .DisposeWith(_disposables);
        // Analyses the videos and images whose backgrounds are removed, as they are added and edited.
        if (decoders.BackgroundMattes is IBackgroundMatteAnalyzer analyzer)
        {
            _backgroundRemoval = new BackgroundRemovalSession(
                    Scene, analyzer, this.GetRequiredService<SceneRenderServices>(), observer.Operations, _editorClock.CurrentTime)
                .DisposeWith(_disposables);
        }

        // And the slow videos whose frames are interpolated.
        if (decoders.FrameInterpolation is Beutl.Matting.Interpolation.FrameInterpolationService slow)
        {
            _frameInterpolation = new FrameInterpolationSession(
                    Scene, slow, this.GetRequiredService<SceneRenderServices>(), observer.Operations, _editorClock.CurrentTime)
                .DisposeWith(_disposables);
        }
        HistoryManager = new HistoryManager(sequenceGenerator);
        HistoryManager.Subscribe(observer)
            .DisposeWith(_disposables);
        // The BPM grid's flyouts edit the timeline options; the tempo, subdivisions and offset they set belong to the
        // scene, as one undo step.
        _timelineOptionsProvider.Options
            .Subscribe(options => WriteBeatGrid(options.BpmGrid))
            .DisposeWith(_disposables);
        HistoryManager.StateChanged.Subscribe(_ =>
        {
            if (Dispatcher.UIThread.CheckAccess())
                Player?.DropDeleted3DSelection();
            else
                Dispatcher.UIThread.Post(() => Player?.DropDeleted3DSelection());
        }).DisposeWith(_disposables);
        WarnAboutEditsPendingAfterInput();
        Usage = new EditorUsageTracker(Scene, HistoryManager).DisposeWith(_disposables);

        // Ahead of the batch that a step ends, which saves what follows from the step in the HTML compositions with it.
        HistoryManager.StateChanged.Subscribe(_ => FlushHtmlCompositionsBetweenSteps()).DisposeWith(_disposables);
        HistoryManager.BeforeReplay.Subscribe(_ => FlushHtmlCompositionsBetweenSteps()).DisposeWith(_disposables);
        observer.Operations
            .Buffer(HistoryManager.StateChanged.Select(static _ => System.Reactive.Unit.Default).Merge(_htmlCompositionsRead))
            .Subscribe(OnChangeOperations)
            .DisposeWith(_disposables);

        BufferStatus = new BufferStatusViewModel(this)
            .DisposeWith(_disposables);
        InitializeStoredFrames();

        DockHost = new DockHostViewModel(this);
        _editorSelection.SelectedObject
            .Subscribe(OpenSelectionInPropertyTabs)
            .DisposeWith(_disposables);

        _elementAdder = new ElementAdderImpl(this);

        _autoSaveService.SaveError
            .Subscribe(_ =>
            {
                bool firstFailureInBatch = !_autoSaveFailed;
                _autoSaveFailed = true;
                if (firstFailureInBatch)
                {
                    this.GetRequiredService<INotificationService>()
                        .ShowError(string.Empty, MessageStrings.FileSaveException);
                }
            })
            .DisposeWith(_disposables);
        _autoSaveService.DisposeWith(_disposables);

        RestoreState();
        CaptureSavedMediaUris();
        ScheduleMediaFingerprints();
        NotifyMissingMedia();
        FollowArrivingFiles();
        NotifyRecoveryProtectedElements();
        StartHtmlCompositions();

        _logger.LogInformation("Initialized EditViewModel for Scene ({SceneId}).", SceneId);
    }

    // Elements whose file recovery keeps are read-only. Say which ones, once, when the scene opens;
    // the notice stays until it is closed or this editor closes.
    private void NotifyRecoveryProtectedElements()
    {
        if (Beutl.Editor.Services.RecoveryProtectionNotice.Create(
                Scene, _autoSaveCancellation.Token, () => _ = ActivateAndOpenUndisplayableDataAsync()) is { } notice)
        {
            this.GetRequiredService<INotificationService>().Show(notice);
        }
    }

    private SceneRenderServices CreateRenderServices()
    {
        GlobalConfiguration configuration = this.GetRequiredService<GlobalConfiguration>();
        return new SceneRenderServices(
            this.GetRequiredService<Beutl.Media.FontManager>(),
            this.GetRequiredService<DecoderRegistry>(),
            configuration.EditorConfig,
            configuration.ProxyStoreConfig);
    }

    // A renderer that draws as the preview does: the same fonts, working-scale ceiling and media, original or proxy.
    internal SceneRenderer CreatePreviewRenderer(Scene scene, float scale, bool disableResourceShare = false)
    {
        return new SceneRenderer(
            scene, this.GetRequiredService<SceneRenderServices>(), RenderIntent.Preview, scale,
            disableResourceShare: disableResourceShare,
            maxWorkingScale: WorkingScaleCeiling.Preview(scale));
    }

    // frames is for the scene itself: the frames of a copy of it are not kept.
    internal FrameCacheManager CreateFrameCache(SceneRenderer renderer, SceneFrames? frames = null)
    {
        FrameCacheBudget budget = EditorService.FrameCacheBudget;
        var cache = new FrameCacheManager(renderer.FrameSize, CreateFrameCacheOptions(), CreateFrameCacheMaxSize(), budget)
        {
            IsEnabled = this.GetRequiredService<GlobalConfiguration>().EditorConfig.IsFrameCacheEnabled.Value,
            DeviceSize = renderer.DeviceSize,
            Frames = frames
        };
        budget.SetOnScreen(cache, _isOnScreen.Value);
        return cache;
    }

    // At the rate and with the channels of the scene that is edited, whichever scene it plays.
    internal SceneComposer CreateComposer(Scene scene, bool disableResourceShare)
        => CreateComposer(scene, Scene.GetSampleRate(), Scene.GetChannelLayout(), disableResourceShare);

    private SceneComposer CreateComposer(Scene scene, int sampleRate, AudioChannelLayout channelLayout, bool disableResourceShare = false)
        => new(scene, this.GetRequiredService<SceneRenderServices>(), disableResourceShare)
        {
            SampleRate = sampleRate,
            ChannelLayout = channelLayout
        };

    private IObservable<long> CreateFrameCacheMaxSize()
    {
        return this.GetRequiredService<GlobalConfiguration>().EditorConfig
            .FrameCacheMaxSize.GetObservable()
            .Select(v => (long)(v * 1024 * 1024));
    }

    private int _mobileHdrConsumers;

    private bool NeedsLinearLight(EditorConfig config)
        => _mobileHdrConsumers > 0 || config.UseHdrPreview.Value || config.ToneMappingMode.Value.Resolve(showsHdr: false) != UIToneMappingOperator.None;

    private FrameCacheOptions CreateFrameCacheOptions()
    {
        EditorConfig config = this.GetRequiredService<GlobalConfiguration>().EditorConfig;
        return new FrameCacheOptions(Scale: (FrameCacheScale)config.FrameCacheScale.Value,
            ColorType: (FrameCacheColorType)config.FrameCacheColorType.Value)
        {
            PreserveLinearLight = NeedsLinearLight(config)
        };
    }

    // Telemetryで使う
    public string SceneId { get; }

    public Scene Scene { get; private set; }

    // Host services injected from the composition root via EditorExtension.TryCreateContext;
    // exposed so editor-scoped view models (DockHost, output, property editors) can reach them.
    public Beutl.Api.Services.ExtensionProvider ExtensionProvider { get; }

    public EditorService EditorService { get; }

    // The workspace of the scene's project in EditorService.
    internal EditorWorkspace Workspace { get; }

    public ReadOnlyReactivePropertySlim<SceneRenderer> Renderer { get; }

    /// <summary>Per-edit-view preview render quality. Non-persisted; rebuilds Renderer and FrameCacheManager.</summary>
    public ReactivePropertySlim<RenderScale> PreviewScale { get; }

    /// <summary>Selectable preview-quality options for the preview-scale picker.</summary>
    public RenderScale[] PreviewScaleOptions { get; } = [RenderScale.FitToPreviewer, RenderScale.Full, RenderScale.Half, RenderScale.Quarter];

    IReactiveProperty<RenderScale> IPreviewRenderQuality.PreviewScale => PreviewScale;

    IReadOnlyList<RenderScale> IPreviewRenderQuality.PreviewScaleOptions => PreviewScaleOptions;

    /// <summary>On-screen previewer surface size in physical pixels, used by FitToPreviewer.</summary>
    public ReactivePropertySlim<Beutl.Graphics.Size> PreviewSurfaceSize { get; }

    public ReadOnlyReactivePropertySlim<SceneComposer> Composer { get; }

    public ReactivePropertySlim<bool> IsEnabled { get; } = new(true);

    public PlayerViewModel Player { get; private set; }

    public BufferStatusViewModel BufferStatus { get; private set; }

    public HistoryManager HistoryManager { get; private set; }

    internal EditorUsageTracker? Usage { get; }

    public ReadOnlyReactivePropertySlim<FrameCacheManager> FrameCacheManager { get; private set; }

    public EditorExtension Extension => SceneEditorExtension.Instance;

    public CoreObject Object => Scene;

    IReactiveProperty<bool> IEditorContext.IsEnabled => IsEnabled;

    public DockHostViewModel DockHost { get; }

    public async ValueTask DisposeAsync()
    {
        _logger.LogInformation("Disposing EditViewModel ({SceneId}).", SceneId);
        Scene scene = Scene;
        Exception? firstFailure = null;

        void RecordFailure(Exception error)
        {
            if (Interlocked.CompareExchange(ref firstFailure, error, null) is not null)
            {
                try { _logger.LogWarning(error, "An additional editor cleanup step failed ({SceneId}).", SceneId); }
                catch { } // Preserve the original disposal failure even if its diagnostic cannot be written.
            }
        }

        void Cleanup(Action action)
        {
            try { action(); }
            catch (Exception error) { RecordFailure(error); }
        }

        async ValueTask CleanupAsync(Func<ValueTask> action)
        {
            try { await action(); }
            catch (Exception error) { RecordFailure(error); }
        }

        // Block any proxy-invalidation flush already posted to the UI thread from running after this
        // nulls Scene / disposes FrameCacheManager below.
        _disposed = true;
        // Before the sync that holds what is still to be written is let go of with the rest.
        Cleanup(FlushHtmlCompositions);
        Cleanup(_autoSaveCancellation.Cancel);
        Cleanup(DismissMissingMediaNotification);
        Cleanup(() => EditorService.ReleaseSharedMediaFolderNoticeOwner(this));
        Cleanup(HasMediaRepairs.Dispose);
        this.GetRequiredService<GlobalConfiguration>().EditorConfig.PropertyChanged -= OnEditorConfigPropertyChanged;
        try
        {
            if (scene.Uri is not null && !Workspace.IsWorktreeMutationActive)
            {
                using IDisposable fileWrite = await Workspace.BeginProjectFileWriteAsync(
                    CancellationToken.None);
                SaveState();
            }
            else if (scene.Uri is not null)
            {
                _logger.LogDebug(
                    "Skipping the final view-state save during a worktree mutation ({SceneId}).",
                    SceneId);
            }
        }
        catch (Exception error)
        {
            RecordFailure(error);
        }
        finally
        {
            // A view-state save failure must not strand a retired editor's resources. Attempt
            // every cleanup step, and report the original error only after ownership is released.
            Cleanup(() => _editorSelection.Select(null));
            // Player を破棄する前にイベント購読を外し、Subject 破棄後の OnNext を抑止する。
            Cleanup(DisposeCommandStateNotifier);
            Cleanup(DockHost.Dispose);
            if (GetService(typeof(VideoFilePreviewHost)) is VideoFilePreviewHost preview)
            {
                Cleanup(preview.Dispose);
                await CleanupAsync(() => new ValueTask(preview.WhenClosedAsync()));
            }
            // Retire and cancel UI-initiated element operations before waiting for handler leases.
            // Awaiting yields the UI thread so cancellation continuations can release those leases.
            await CleanupAsync(_elementAdder.DisposeAsync);
            await CleanupAsync(EndStoredFramesAsync);
            await CleanupAsync(() => Player.DisposeAsync());
            Cleanup(_services.Dispose);
            Cleanup(_historyMutationPlaybackGuard.Dispose);
            Cleanup(_disposables.Dispose);
            // Renders that captured the fork keep it; the font pickers' copies of its fonts go with the editor.
            Cleanup(() => Beutl.Controls.ControlFonts.Release(_fonts));
            Cleanup(IsEnabled.Dispose);
            Player = null!;
            BufferStatus = null!;

            // Closing the editor discards every live and redoable owner of unsaved sidecars and
            // resources, so its scene-scoped temporary directory must not survive the tab.
            Cleanup(() => UnsavedSceneStorage.Cleanup(scene.Id.Value));
            Scene = null!;
            Cleanup(HistoryManager.Clear);
            Cleanup(() => FrameCacheManager.Value.Dispose());
            Cleanup(FrameCacheManager.Dispose);
        }

        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();

        _logger.LogInformation("Disposed EditViewModel ({SceneId}).", SceneId);
    }

    public T? FindToolTab<T>(Func<T, bool> condition)
        where T : IToolContext
    {
        return DockHost.FindToolTab(condition);
    }

    public T? FindToolTab<T>()
        where T : IToolContext
    {
        return FindToolTab<T>(_ => true);
    }

    public bool OpenToolTab(IToolContext item)
    {
        return DockHost.OpenToolTab(item);
    }

    public void CloseToolTab(IToolContext item)
    {
        DockHost.CloseToolTab(item);
    }

    public ValueTask<bool> UndoAsync()
    {
        if (_disposed || !IsEnabled.Value) return ValueTask.FromResult(false);

        // During a drag, Undo cancels only the drag, as Escape does.
        if (HistoryManager.TryCancelGesture())
            return ValueTask.FromResult(true);

        // A click that picks a subject and still waits for the model is what was done last.
        if (Player.SubjectPicking.Value?.TakeBackWaitingClick() == true)
            return ValueTask.FromResult(true);

        // So is a click that compares two pictures.
        if (Player.ColorMatch.Value?.UndoClick() == true)
            return ValueTask.FromResult(true);

        // So is a stroke that is still being painted.
        if (Player.CutoutBrush.Value?.Drop() == true)
            return ValueTask.FromResult(true);

        return ExecuteHistoryMutationAsync(
            "Undo",
            "Undoing last command.",
            "Undo completed.",
            // Undo() takes back uncommitted edits before the stack, so it can change the scene when CanUndo is false.
            () => HistoryManager.CanUndo || HistoryManager.HasPendingOperations,
            HistoryManager.Undo);
    }

    public ValueTask<bool> RedoAsync()
    {
        return ExecuteHistoryMutationAsync(
            "Redo",
            "Redoing last undone command.",
            "Redo completed.",
            // Redo() takes back uncommitted edits as Undo() does, so it can change the scene when CanRedo is false.
            () => HistoryManager.CanRedo || HistoryManager.HasPendingOperations,
            HistoryManager.Redo);
    }

    internal ValueTask<bool> JumpToHistoryAsync(int index)
    {
        return ExecuteHistoryMutationAsync(
            $"JumpTo({index})",
            null,
            null,
            // A blocked jump still drains pending edits, so pause before that commit.
            () => HistoryManager.HasPendingOperations || HistoryManager.WouldJumpToMove(index),
            () => HistoryManager.JumpTo(index));
    }

    // Resolves the entry inside the guarded change: flushing pending edits first can shift or drop entries.
    // A cancellation (the user switched editors) leaves this history alone. One that arrives while playback
    // pauses still lets the guard drain pending edits, but only while paused: whether to pause does not
    // depend on the token, since a drain without the pause would race a live player.
    internal ValueTask<bool> JumpToHistoryAsync(HistoryEntry entry, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return ValueTask.FromResult(false);

        int IndexOf() => Array.IndexOf(HistoryManager.GetEntriesSnapshot(), entry);
        return ExecuteHistoryMutationAsync(
            "JumpTo",
            null,
            null,
            () => HistoryManager.HasPendingOperations
                  || IndexOf() is var index and >= 0 && HistoryManager.WouldJumpToMove(index),
            () => !cancellationToken.IsCancellationRequested
                  && IndexOf() is var index and >= 0 && HistoryManager.JumpTo(index));
    }

    ValueTask<bool> IHistoryNavigator.JumpToAsync(int index) => JumpToHistoryAsync(index);

    ValueTask<bool> IHistoryNavigator.JumpToAsync(HistoryEntry entry, CancellationToken cancellationToken)
        => JumpToHistoryAsync(entry, cancellationToken);

    internal ValueTask<TResult> ExecuteGuardedHistoryMutationAsync<TResult>(
        Func<bool> shouldPause,
        Func<TResult> mutate,
        CancellationToken cancellationToken = default)
    {
        return _historyMutationPlaybackGuard.RunAsync(
            Player,
            () =>
            {
                // Closing or suspension can start while the playback guard waits.
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (IsEnabled.Value) HistoryManager.FlushPendingMutations();
            },
            shouldPause,
            mutate,
            cancellationToken);
    }

    private async ValueTask<bool> ExecuteHistoryMutationAsync(
        string operationName,
        string? startMessage,
        string? completedMessage,
        Func<bool> shouldPause,
        Func<bool> mutate)
    {
        if (_disposed || !IsEnabled.Value) return false;

        UsageTelemetry? usage = UsageTelemetry.Current;
        long epoch = 0;
        bool collect = usage?.TryGetCollectionEpoch(out epoch) == true;
        string tool = Usage?.ActiveTool ?? "Editor";
        try
        {
            if (startMessage is not null)
            {
                _logger.LogInformation("{Message}", startMessage);
            }

            bool changed = await ExecuteGuardedHistoryMutationAsync(
                () => IsEnabled.Value && shouldPause(),
                () => IsEnabled.Value && mutate());
            if (changed && collect)
                usage!.Record("editor.history", tool,
                    operationName is "Undo" or "Redo" ? operationName : "JumpTo", epoch: epoch);
            if (changed && completedMessage is not null)
            {
                _logger.LogInformation("{Message}", completedMessage);
            }

            return changed;
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "{OperationName} skipped because the editor is disposed.", operationName);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{OperationName} failed.", operationName);
            this.GetRequiredService<INotificationService>().ShowError(Strings.History,
                ex is HistoryReplayException ? Strings.History_RestrictedAfterFailure : Strings.History_OperationFailed);
            return false;
        }
    }

    // Serializing an element to find that its file already holds it takes as long as writing it, so a save writes the
    // elements edited since the last one. The first save writes them all: it also brings their files up to the current
    // format. So does one that moved files or repaired media, which change what elements save without an operation.
    // A file that has gone is written again however it went.
    private Element[] GetElementsToSave(Scene scene, UnsavedSceneStorage.SaveRelocation relocation)
    {
        Element[] children = [.. scene.Children];
        if (_unsavedElements.All || relocation.MovesFiles || HasMediaRepairs.Value) return children;

        var save = new bool[children.Length];
        Parallel.For(0, children.Length, index =>
        {
            Element element = children[index];
            save[index] = element.Uri is not { } uri || !File.Exists(uri.LocalPath);
        });
        return [.. children.Where((element, index) => save[index] || _unsavedElements.Contains(element))];
    }

    // Workers write the elements while the user can go on editing, which can also stop one from being read. What that
    // touched is written again in one go on the thread that edits, so the files hold the elements as they are at that
    // moment. Edits after it belong to the next save.
    private long StoreElements(Scene scene, Element[] elements)
    {
        var unread = new ConcurrentBag<Element>();
        // These block on the disk, and what the user does meanwhile can need a pool thread.
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
        Parallel.ForEach(elements, options, element =>
        {
            try
            {
                CoreSerializer.StoreToUri(element, element.Uri!);
            }
            catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException))
            {
                unread.Add(element);
            }
        });

        return Dispatcher.UIThread.Invoke(() =>
        {
            HashSet<Element> again = [.. unread];
            Element[] retried = [.. scene.Children.Where(element => again.Contains(element) || _unsavedElements.Contains(element))];
            // An element edited meanwhile was not among the files checked before the save began.
            if (!MaySaveOver(retried.Select(element => element.Uri?.LocalPath).OfType<string>()))
                throw new IOException("Another writer changed the file of an element edited during the save.");

            foreach (Element element in retried)
                CoreSerializer.StoreToUri(element, element.Uri!);

            _unsavedElements.Clear();
            return _sceneChangeRevision;
        });
    }

    public async ValueTask<bool> SaveAsync()
    {
        using IDisposable fileWrite = await Workspace.BeginProjectFileWriteAsync(CancellationToken.None);
        return await SaveInReservedWorkspaceAsync();
    }

    // The caller holds either the project-file write lease or a worktree reservation.
    internal async ValueTask<bool> SaveInReservedWorkspaceAsync()
    {
        if (_disposed) return false;

        // The files of the HTML compositions hold the times of their clips, which the scene reads back when it opens.
        FlushHtmlCompositions();

        using UsageTelemetry.Operation? usage = UsageTelemetry.Current?.Begin("scene.save");
        Scene scene = Scene;
        _logger.LogInformation("Saving scene ({SceneId}).", scene.Id.Value);
        Uri sceneUri = scene.Uri
            ?? throw new InvalidOperationException("An unsaved scene needs a destination before it can be saved.");
        UnsavedSceneStorage.SaveRelocation relocation = new(scene, sceneUri);
        // Moving files makes a save write every element, so what it writes is known before the move.
        Element[] elements = GetElementsToSave(scene, relocation);
        // Another writer's change to the files this save replaces is not written over until the user chooses to.
        if (!MaySaveOver(elements.Select(element => element.Uri?.LocalPath).OfType<string>().Prepend(sceneUri.LocalPath)))
            return false;

        bool savedAll;
        long savedRevision;
        // A failure at any step restores the project, scene, element and resource files this
        // save replaced, instead of leaving the files written before it on disk.
        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            try
            {
                relocation.Apply();
                savedAll = elements.Length == scene.Children.Count;
                _unsavedElements.Clear();
                long revision = 0;
                await Task.Run(() => transaction.WriteInBatch(() => revision = StoreElements(scene, elements)));
                // The scene is stored without SaveReferencedObjects, which would store the children
                // again, so its fingerprint file is saved, or removed, here too.
                scene.SaveMediaFingerprintFile();
                // The scene is the commit record for every child/resource URI. Persist it only
                // after every referenced file is durable at its new location.
                CoreSerializer.StoreToUri(scene, sceneUri, CoreSerializationMode.Write);
                transaction.Commit();
                savedRevision = revision;
            }
            catch
            {
                relocation.Rollback();
                transaction.Rollback();
                _unsavedElements.AddAll();
                throw;
            }
        }

        relocation.Commit();
        _savedSceneChangeRevision = savedRevision;
        // This walk also grows with the scene, and closing the project reports what the saves in between did not.
        if (savedAll && scene.FindHierarchicalParent<Project>() is { } project)
            await Task.Run(() => DuplicateIds.Report(project, "save"));

        if (_disposed) return true;

        SaveState(isExplicitUserSave: true);
        _logger.LogInformation("Scene ({SceneId}) saved successfully.", scene.Id.Value);
        usage?.Complete();

        HasMediaRepairs.Value = false;
        CaptureSavedMediaUris();
        ScheduleMediaFingerprints(force: !_fingerprintsFlushedForSave);
        _fingerprintsFlushedForSave = false;
        return true;
    }
}
