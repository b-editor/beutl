using System.Reactive.Subjects;
using Avalonia;
using Beutl.Collections.Pooled;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class TimelineTabViewModel : IToolContext, IContextCommandStateNotifier
{
    private readonly ILogger _logger = Log.CreateLogger<TimelineTabViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly Subject<LayerHeaderViewModel?> _layerHeightChanged = new();
    private readonly Subject<System.Reactive.Unit> _canExecuteChangedSubject = new();
    private readonly Dictionary<int, TrackedLayerTopObservable> _trackerCache = [];
    private readonly Dictionary<PropertyPair, IDisposable> _inlinePairs = [];
    private readonly IEditorSelection _selection;
    private readonly IEditorClock _editorClock;
    // Where Shift+click measures a range from: the clip the selection last moved to with a plain click.
    private Element? _rangeAnchor;
    private MediaTime? _clickedFrame;
    private bool _duplicateAtClick;
    private bool _isDisposed;
    private bool _updatingToolMode;
    private bool _addingLayerHeaders;
    private int _pendingLayerHeaderCount;

    public TimelineTabViewModel(IEditorContext editorContext)
    {
        _logger.LogInformation("Initializing TimelineTabViewModel.");
        EditorContext = editorContext;
        var timelineOptions = editorContext.GetRequiredService<ITimelineOptionsProvider>();
        _editorClock = editorContext.GetRequiredService<IEditorClock>();
        Scene = timelineOptions.Scene;
        // Share the distinct value: one subscription to Options, rather than running a filter
        // for every clip binding each time the scroll offset changes.
        Scale = timelineOptions.Scale.DistinctUntilChanged()
            .ToReadOnlyReactivePropertySlim().AddTo(_disposables);
        Options = timelineOptions.Options;
        CurrentTime = _editorClock.CurrentTime;
        MaximumTime = _editorClock.MaximumTime;
        BufferStatus = editorContext.GetRequiredService<IBufferStatus>();

        SeekBarMargin = CurrentTime
            .CombineLatest(Scale)
            .Select(item => new Thickness(Math.Max(item.First.TimeToPixel(item.Second), 0), 0, 0, 0))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        ViewportWidth = new ReactivePropertySlim<double>().DisposeWith(_disposables);
        (StartingBarMargin, EndingBarMargin, PanelWidth) = TimelineHelper.CreateSceneBarMargins(
            Scene, _editorClock, Scale, ViewportWidth, _disposables);

        EditorConfig editorConfig = editorContext.GetRequiredService<GlobalConfiguration>().EditorConfig;
        ShowsThumbnailsByDefault = editorConfig.ShowTimelineThumbnailsByDefault.GetObservable()
            .ToReadOnlyReactivePropertySlim().AddTo(_disposables);
        FrameRate = TimelineHelper.ObserveFrameRate(Scene, _disposables);
        TimeDisplayFormat = TimelineHelper.ObserveTimeDisplayFormat(editorConfig, _disposables);
        LayerRowHeight = editorConfig.TimelineLayerSize.GetObservable()
            .Select(size => Enum.IsDefined(size) ? (double)size : FrameNumberHelper.LayerHeight)
            .DistinctUntilChanged()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        LayerRowHeight.Skip(1).Subscribe(ApplyLayerRowHeight).AddTo(_disposables);
        FoldButtonMargin = LayerRowHeight.Select(row => new Thickness(2, (row - 4 - FoldButtonHeight) / 2, 0, 0))
            .ToReadOnlyReactivePropertySlim().AddTo(_disposables);
        MiniatureTop = LayerRowHeight.Select(row => row - 5)
            .ToReadOnlyReactivePropertySlim().AddTo(_disposables);

        AddElement.WithSubscribe(AddElementCore).AddTo(_disposables);

        Paste = new AsyncReactiveCommand()
            .WithSubscribe(PasteCore)
            .DisposeWith(_disposables);

        Duplicate.Subscribe(DuplicateSelectedElements)
            .AddTo(_disposables);

        InitializeTransitionParticipants();
        TrackElementCollections();

        TrackLayerModels().AddTo(_disposables);

        TimelineOptions options = Options.Value;
        LayerHeaders.AddRange(Enumerable.Range(0, options.MaxLayerCount)
            .Select(num => new LayerHeaderViewModel(num, this)));
        if (Scene.Children.Count > 0)
        {
            AddLayerHeaders(Scene.Children.Max(i => i.ZIndex.Value) + 1);
        }

        // A persisted layer-only model (solo/mute/lock on a clipless row) still
        // feeds the compositor, so it needs a header to show and clear its flags.
        if (Scene.Layers.Count > 0)
        {
            AddLayerHeaders(Scene.Layers.Max(l => l.ZIndex.Value) + 1);
        }

        TrackSceneElements();
        TrackFlowInputWarnings();
        TrackGroups();

        // SelectedElements mirrors the editor's selection, which outlives this tab.
        _selection = editorContext.GetRequiredService<IEditorSelection>();
        _selection.SelectedElements.ForEachItem(
                element => SetSelected(element, true),
                element => SetSelected(element, false),
                () =>
                {
                    foreach (ElementViewModel item in SelectedElements)
                        item.IsSelected.Value = false;
                    SelectedElements.Clear();
                    RaiseCanExecuteChanged();
                })
            .AddTo(_disposables);
        TrackSelectionBar();
        TrackNotice();
        TrackNarration();
        TrackEditPoint();

        FitAll = new ReactiveCommandSlim().WithSubscribe(FitScene).DisposeWith(_disposables);
        FrameSelection.Skip(1).Subscribe(_ => RaiseCanExecuteChanged()).DisposeWith(_disposables);
        BufferStatus.CacheBlocks.Skip(1).Subscribe(_ => RaiseCanExecuteChanged()).DisposeWith(_disposables);

        // Like the graph editor's, it waits for a selection. A selection change raises CanExecuteChanged.
        FitSelection = CanExecuteChanged.Select(_ => SelectedElements.Count > 0)
            .ToReactiveCommandSlim(SelectedElements.Count > 0)
            .WithSubscribe(FitSelectedElements)
            .DisposeWith(_disposables);

        Options.Select(x => x.MaxLayerCount)
            .DistinctUntilChanged()
            .Subscribe(TryApplyLayerCount)
            .AddTo(_disposables);

        SetStartTimeToPointerPosition.Subscribe(OnSetStartTimeToPointerPosition);
        SetEndTimeToPointerPosition.Subscribe(OnSetEndTimeToPointerPosition);
        SetStartTimeToCurrentTime.Subscribe(OnSetStartTimeToCurrentTime);
        SetEndTimeToCurrentTime.Subscribe(OnSetEndTimeToCurrentTime);
        CloseGap = new ReactiveCommandSlim().WithSubscribe(CloseSelectedGap).DisposeWith(_disposables);
        CloseGapAtPointerPosition = new ReactiveCommandSlim().WithSubscribe(CloseGapAtPointer).DisposeWith(_disposables);
        CloseAllGaps = new ReactiveCommandSlim().WithSubscribe(CloseAllSceneGaps).DisposeWith(_disposables);
        GoToNextGap = new ReactiveCommandSlim().WithSubscribe(() => GoToGap(forward: true)).DisposeWith(_disposables);
        GoToPreviousGap = new ReactiveCommandSlim().WithSubscribe(() => GoToGap(forward: false)).DisposeWith(_disposables);
        AutoAdjustSceneDuration = editorConfig.AutoAdjustSceneDuration.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);
        AutoAdjustSceneDuration.Subscribe(b =>
        {
            _logger.LogDebug("AutoAdjustSceneDuration changed to {Value}.", b);
            editorConfig.AutoAdjustSceneDuration.Value = b;
        });

        IsSnapEnabled = editorConfig.IsTimelineSnapEnabled.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);
        IsSnapEnabled.Subscribe(b => editorConfig.IsTimelineSnapEnabled.Value = b)
            .DisposeWith(_disposables);

        IsRippleEnabled = editorConfig.IsRippleEnabled.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);
        IsRippleEnabled.Subscribe(b => editorConfig.IsRippleEnabled.Value = b)
            .DisposeWith(_disposables);

        RenderAndPlay = new ReactiveCommandSlim()
            .WithSubscribe(() => EditorContext.GetService<IPreviewPlayer>()?.RenderAndPlay());

        DeleteAllFrameCache = new ReactiveCommandSlim()
            .WithSubscribe(() =>
            {
                _logger.LogInformation("Deleting all frame cache.");
                BufferStatus.ClearCache();
            });

        DeleteFrameCache = TargetedCache.Select(static target => target is not null)
            .ToReactiveCommandSlim()
            .WithSubscribe(() =>
            {
                if (TargetedCache.Value is { } target) DeleteCachedFrames(target);
            });

        SubscribeToolMode(IsRazorMode);
        SubscribeToolMode(IsSlipMode);
        SubscribeToolMode(IsRollMode);
        SubscribeToolMode(IsSlideMode);

        _logger.LogInformation("TimelineTabViewModel initialized successfully.");
    }

    private async Task AddElementCore(ElementDescription description)
        => await AddElementWithResultAsync(description);

    private void TrackElementCollections()
    {
        void ThumbnailsOverrideChanged(Guid id)
        {
            foreach (ElementViewModel element in RealizedElementsSnapshot())
            {
                if (element.Model.Id.Value == id) element.RefreshIsThumbnailsDisabled();
            }
        }

        ThumbnailsDisabledElements.Attached += ThumbnailsOverrideChanged;
        ThumbnailsDisabledElements.Detached += ThumbnailsOverrideChanged;
        ThumbnailsEnabledElements.Attached += ThumbnailsOverrideChanged;
        ThumbnailsEnabledElements.Detached += ThumbnailsOverrideChanged;
        Disposable.Create(() =>
        {
            ThumbnailsDisabledElements.Attached -= ThumbnailsOverrideChanged;
            ThumbnailsDisabledElements.Detached -= ThumbnailsOverrideChanged;
            ThumbnailsEnabledElements.Attached -= ThumbnailsOverrideChanged;
            ThumbnailsEnabledElements.Detached -= ThumbnailsOverrideChanged;
        }).AddTo(_disposables);

        ShowsThumbnailsByDefault
            .Skip(1).ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                foreach (ElementViewModel element in RealizedElementsSnapshot()) element.RefreshIsThumbnailsDisabled();
            }).AddTo(_disposables);

        void RefreshThumbnails()
        {
            foreach (ElementViewModel element in RealizedElementsSnapshot()) element.InvalidateAndUpdateThumbnails();
        }

        // A source-mode change invalidates filmstrips. Subscribe once per tab so opening/closing
        // a large scene does not add/remove tens of thousands of global configuration handlers.
        EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig.PreviewSourceMode.GetObservable()
            .Skip(1).DistinctUntilChanged().ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshThumbnails()).AddTo(_disposables);
        EditorContext.GetRequiredService<GlobalConfiguration>().ProxyStoreConfig.DefaultPreset.GetObservable()
            .Skip(1).DistinctUntilChanged()
            .Where(_ => ElementViewModel.ShouldRefreshThumbnailsForDefaultPresetChange(
                EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig.PreviewSourceMode.Value))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshThumbnails()).AddTo(_disposables);
        // Another decoder may be able to read what none could before.
        DecoderRegistry decoders = EditorContext.GetRequiredService<DecoderRegistry>();
        Observable.FromEventPattern(h => decoders.DecodersChanged += h, h => decoders.DecodersChanged -= h)
            .ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshThumbnails()).AddTo(_disposables);
    }

    public Task<ElementAddResult> AddElementWithResultAsync(
        ElementDescription description, CancellationToken cancellationToken = default)
        => AddElementsWithResultAsync([description], cancellationToken);

    // Adds them all or none in one undo step, and shows the first.
    public async Task<ElementAddResult> AddElementsWithResultAsync(
        IReadOnlyList<ElementDescription> descriptions, CancellationToken cancellationToken = default)
    {
        ElementAddResult result = await EditorContext
            .GetRequiredService<IElementAdder>()
            .AddAsync(descriptions, cancellationToken);
        if (result.IsSuccess)
        {
            Element scrollTarget = result.Items[0].PrimaryElement;
            ScrollTo.Execute((scrollTarget.Range, scrollTarget.ZIndex.Value));
        }
        else
        {
            SceneFileDrop.ReportFailure(
                EditorContext.GetRequiredService<INotificationService>(), result.Failure, _logger);
        }

        return result;
    }

    // What a command for the cached frames at a time acts on: the selected range around it, as Render and Play takes that range
    // first, or else the cached frames around it up to the next gap. Null without any cached frame there.
    internal CacheBlock? FindCachedFrames(MediaTime time)
        => FrameSelection.Value is { } selection && selection.Start <= time && time < selection.End
            && GetCachedFrames(selection) is { } selected
                ? selected
                : FindCacheBlock(time);

    internal CacheBlock? FindCacheBlock(MediaTime time)
        => Array.Find(BufferStatus.CacheBlocks.Value, block => block.Start <= time && time < block.Start + block.Length);

    // For a command that no pointer says a time for.
    internal CacheBlock? FindCachedFrames()
        => (FrameSelection.Value is { } selection ? GetCachedFrames(selection) : null)
            ?? FindCachedFrames(EditorContext.GetRequiredService<IEditorClock>().CurrentTime.Value);

    internal void DeleteCachedFrames(CacheBlock range)
    {
        _logger.LogInformation("Deleting {Count} cached frames from frame {StartFrame}.", range.LengthFrame, range.StartFrame);
        BufferStatus.DeleteCache(range.StartFrame, range.StartFrame + range.LengthFrame);
    }

    private CacheBlock? GetCachedFrames(FrameSelectionRange selection)
    {
        Rational rate = FrameRate.Value;
        int start = (int)selection.Start.ToFrame(rate, MidpointRounding.AwayFromZero);
        int end = (int)selection.End.ToFrame(rate, MidpointRounding.AwayFromZero);
        return BufferStatus.CacheBlocks.Value.Any(block => block.StartFrame < end && start < block.StartFrame + block.LengthFrame)
            ? new CacheBlock(rate, start, end - start)
            : null;
    }

    private void RaiseCanExecuteChanged()
    {
        if (!_isDisposed)
        {
            _canExecuteChangedSubject.OnNext(System.Reactive.Unit.Default);
        }
    }

    public Scene Scene { get; }

    public IObservable<float> Scale { get; }

    public ReadOnlyReactivePropertySlim<double> LayerRowHeight { get; }

    // The same for every element, so the elements share these two.
    internal ReadOnlyReactivePropertySlim<Thickness> FoldButtonMargin { get; }

    internal ReadOnlyReactivePropertySlim<double> MiniatureTop { get; }

    public IReactiveProperty<TimelineOptions> Options { get; }

    public IReadOnlyReactiveProperty<MediaTime> CurrentTime { get; }

    public IReadOnlyReactiveProperty<MediaTime> MaximumTime { get; }

    public IBufferStatus BufferStatus { get; }

    public IEditorContext EditorContext { get; }

    public ReadOnlyReactivePropertySlim<double> PanelWidth { get; }

    internal ReactivePropertySlim<double> ViewportWidth { get; }

    internal WeakReference<TimelineTabView>? ViewportView { get; set; }

    // The width of the layer header column, kept with the tab's state; the view writes it when a splitter drag ends.
    public const double DefaultHeaderWidth = 275;

    public ReactivePropertySlim<double> HeaderWidth { get; } = new(DefaultHeaderWidth);

    public ReadOnlyReactivePropertySlim<Thickness> SeekBarMargin { get; }

    public ReadOnlyReactivePropertySlim<Thickness> StartingBarMargin { get; }

    public ReadOnlyReactivePropertySlim<Thickness> EndingBarMargin { get; }

    // The rate and the format that the ruler writes times in, which are the player's.
    public ReadOnlyReactivePropertySlim<Rational> FrameRate { get; }

    public ReadOnlyReactivePropertySlim<TimeDisplayFormat> TimeDisplayFormat { get; }

    public AsyncReactiveCommand<ElementDescription> AddElement { get; } = new();

    internal ReadOnlyReactivePropertySlim<bool> ShowsThumbnailsByDefault { get; }

    public CoreList<Guid> ThumbnailsDisabledElements { get; } = [];

    // Clips whose thumbnails are on while ShowTimelineThumbnailsByDefault is off.
    public CoreList<Guid> ThumbnailsEnabledElements { get; } = [];

    public CoreList<InlineAnimationLayerViewModel> Inlines { get; } = [];

    public CoreList<LayerHeaderViewModel> LayerHeaders { get; } = [];

    public AsyncReactiveCommand Paste { get; }

    public ReactiveCommand Duplicate { get; } = new();

    public ReactiveCommand<(TimeRange Range, int ZIndex)> ScrollTo { get; } = new();

    // A range to zoom to until it fills the view's width, and a layer to bring into view when there is one. It waits
    // until a view with a size takes it, which clears it.
    public ReactivePropertySlim<(TimeRange Range, int? ZIndex)?> PendingFit { get; } = new();

    public ReactiveCommandSlim FitAll { get; }

    public ReactiveCommandSlim FitSelection { get; }

    // Asks the view to flash an element so an edit made outside the timeline is easy to spot.
    public ReactiveCommand<Element> HighlightElement { get; } = new();

    // Asks the view to flash a span on a layer, for a place whose element no longer exists.
    public ReactiveCommand<(TimeRange Range, int Layer)> HighlightRange { get; } = new();

    // Other tools may take this dock before a location's timeline has been laid out.
    internal ReactivePropertySlim<(TimeRange Range, int? ZIndex, Element? Element, bool FlashRange)?> PendingLocate { get; } = new();

    public ReactiveCommandSlim SetStartTimeToPointerPosition { get; } = new();

    public ReactiveCommandSlim SetEndTimeToPointerPosition { get; } = new();

    public ReactiveCommandSlim SetStartTimeToCurrentTime { get; } = new();

    public ReactiveCommandSlim SetEndTimeToCurrentTime { get; } = new();

    public ReactiveCommandSlim CloseGap { get; }

    public ReactiveCommandSlim CloseGapAtPointerPosition { get; }

    public ReactiveCommandSlim CloseAllGaps { get; }

    public ReactiveCommandSlim GoToNextGap { get; }

    public ReactiveCommandSlim GoToPreviousGap { get; }

    public IListProperty<SceneMarker> Markers => Scene.Markers;

    internal ReactiveCommandSlim RenderAndPlay { get; }

    public ReactiveCommandSlim DeleteAllFrameCache { get; }

    public ReactiveCommandSlim DeleteFrameCache { get; }

    public ReactiveProperty<bool> AutoAdjustSceneDuration { get; }

    public ReactiveProperty<bool> IsSnapEnabled { get; }

    public ReactiveProperty<bool> IsRippleEnabled { get; }

    internal ReactivePropertySlim<FrameSelectionRange?> FrameSelection { get; } = new();

    public ReactivePropertySlim<double?> SnapBarPosition { get; } = new();

    // The frames that the menu of the ruler acts on while it is open, or else those whose line the pointer is on.
    internal ReactivePropertySlim<CacheBlock?> TargetedCache { get; } = new();

    public MediaTime ClickedFrame
    {
        get => _clickedFrame.GetValueOrDefault();
        set => _clickedFrame = value;
    }

    public Point ClickedPosition { get; set; }

    public HashSet<ElementViewModel> SelectedElements { get; } = [];

    public ReactivePropertySlim<bool> IsRazorMode { get; } = new();

    // Mutually exclusive with IsRazorMode and each other; SubscribeToolMode/EnforceSingleToolMode
    // clears the other flags whenever one becomes true, however it was set.
    public ReactivePropertySlim<bool> IsSlipMode { get; } = new();
    public ReactivePropertySlim<bool> IsRollMode { get; } = new();
    public ReactivePropertySlim<bool> IsSlideMode { get; } = new();

    public ToolTabExtension Extension => TimelineTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    // A null header means all rows changed height.
    public IObservable<LayerHeaderViewModel?> LayerHeightChanged => _layerHeightChanged;

    public IObservable<System.Reactive.Unit> CanExecuteChanged => _canExecuteChangedSubject;

    public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>(Strings.Timeline);

    public void Seek(MediaTime time) => _editorClock.Seek(time);

    public void Dispose()
    {
        _logger.LogInformation("Disposing TimelineViewModel.");
        // Dispose は throw しない契約。HistoryManager が先に Dispose されている等で
        // Commit が失敗しても残りのクリーンアップは必ず進める。
        try
        {
            FlushPendingNudgeCommit();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to flush pending nudge during dispose.");
        }
        // 以降の OnNext を抑止してから内部 Subject を Dispose する。
        _isDisposed = true;
        // Without the timeline, nothing would tell of them or stop them.
        _leveling?.Cancel();
        _syncing?.Cancel();
        _disposables.Dispose();
        _flowInputWarnings.Clear();
        ElementViewModel[] elements = RealizedElementsSnapshot();
        foreach (ElementViewModel item in elements)
        {
            item.Dispose();
        }

        foreach (LayerHeaderViewModel item in LayerHeaders)
        {
            item.Dispose();
        }

        foreach (InlineAnimationLayerViewModel item in Inlines)
        {
            item.Dispose();
        }

        foreach (IDisposable item in _inlinePairs.Values)
        {
            item.Dispose();
        }

        _inlinePairs.Clear();

        // A copy, since disposing a tracker runs its Deinitialize, which removes it from _trackerCache.
        foreach (TrackedLayerTopObservable? item in _trackerCache.Values.ToArray())
        {
            item.Dispose();
        }

        _layerHeightChanged.Dispose();
        _canExecuteChangedSubject.Dispose();
        PendingLocate.Dispose();
        FrameSelection.Dispose();

        Inlines.Clear();
        LayerHeaders.Clear();
        _elementsByModel.Clear();
        foreach (ElementViewModel item in elements)
        {
            ElementReleased?.Invoke(item);
        }

        _logger.LogInformation("TimelineViewModel disposed successfully.");
    }

    internal bool CanDuplicateSelectedElements()
        => SelectedElements.Count > 0
            && _selection.GetTargetElements(Scene).Any(element => ElementDuplicateService.IsEligibleSource(Scene, element));

    // Runs through the command, so that usage tracking counts it as it counts the shortcut.
    internal void DuplicateSelectedElementsAtClick()
    {
        _duplicateAtClick = true;
        try
        {
            Duplicate.Execute();
        }
        finally
        {
            _duplicateAtClick = false;
        }
    }

    // A shortcut or a button has no click to place the copies at: they keep their time on the next free layers.
    private DuplicateOutcome DuplicateBesideSources(IElementDuplicateService service, Element[] sources)
    {
        Element[] eligible = [.. sources.Where(element => ElementDuplicateService.IsEligibleSource(Scene, element))];
        if (eligible.Length == 0) return DuplicateOutcome.Failed;

        (TimeRange range, _, int maxZIndex) = DuplicateHelper.ComputePlacementRange(eligible);
        if (ElementPlacementHelper.FindFreeLayer(Scene, eligible, maxZIndex + 1) is not { } layer)
            return DuplicateOutcome.Failed;

        return service.DuplicateAtClickedPosition(Scene, eligible, range.Start, layer, null);
    }

    private void DuplicateSelectedElements()
    {
        if (SelectedElements.Count == 0) return;

        if (Scene.Uri is null)
        {
            EditorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.Duplicate_Failed, Strings.Duplicate_ProjectNotSaved);
            return;
        }

        Element[] sources = _selection.GetTargetElements(Scene);

        try
        {
            IElementDuplicateService service = EditorContext.GetRequiredService<IElementDuplicateService>();
            DuplicateOutcome outcome = _duplicateAtClick
                ? service.DuplicateAtClickedPosition(Scene, sources, ClickedFrame, CalculateClickedLayer(), null)
                : DuplicateBesideSources(service, sources);
            if (outcome.Success)
            {
                ScrollTo.Execute((outcome.ScrollToRange, outcome.ScrollToZIndex));
            }
            else
            {
                EditorContext.GetRequiredService<INotificationService>().ShowError(Strings.Duplicate_Failed, string.Empty);
            }
        }
        catch (Exception ex)
        {
            HandleDuplicateException(ex);
        }
    }

    private void HandleDuplicateException(Exception ex)
    {
        switch (ex)
        {
            case IOException:
            case UnauthorizedAccessException:
                _logger.LogError(ex, "Duplicate failed: I/O error.");
                EditorContext.GetRequiredService<INotificationService>().ShowError(Strings.Duplicate_Failed, Strings.Duplicate_IOFailed);
                break;
            default:
                _logger.LogError(ex, "An exception has occurred while duplicating.");
                EditorContext.GetRequiredService<INotificationService>().ShowError(MessageStrings.UnexpectedError, ex.Message);
                break;
        }
    }

    internal static void ShowPasteFailure(INotificationService notifications, ElementAddFailure failure)
    {
        switch (failure)
        {
            case LockedElementLayerFailure:
                notifications.ShowWarning(Strings.Lock, Strings.LayerIsLocked);
                break;
            case ElementSceneNotSavedFailure:
                notifications.ShowWarning(Strings.Paste, Strings.Paste_ProjectNotSaved);
                break;
            case ElementEditorSuspendedFailure:
                notifications.ShowWarning(Strings.Paste, Strings.Output_WorkspaceBusy);
                break;
            default:
                notifications.ShowError(Strings.AddElement, MessageStrings.UnexpectedError);
                break;
        }
    }

    private async Task PasteCore()
    {
        try
        {
            (MediaTime start, int layer) = _clickedFrame is { } frame
                ? (frame, CalculateClickedLayer())
                : PlayheadPlacement.Find(EditorContext, Scene);
            IElementClipboardService clipboard = EditorContext.GetRequiredService<IElementClipboardService>();
            ElementPasteOutcome outcome = _clickedFrame is null
                ? await clipboard.PasteSkippingLocksAsync(Scene, start, layer)
                : await clipboard.PasteAsync(Scene, start, layer);

            if (outcome.Pasted && outcome.ScrollTo.Duration > MediaTime.Zero)
            {
                ScrollTo.Execute((outcome.ScrollTo, outcome.ScrollToZIndex));
            }
            else if (outcome.AddFailure is { } failure)
            {
                ShowPasteFailure(EditorContext.GetRequiredService<INotificationService>(), failure);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred.");
            EditorContext.GetRequiredService<INotificationService>().ShowError(MessageStrings.UnexpectedError, ex.Message);
        }
    }

    public void AttachInline(IAnimatablePropertyAdapter property, Element element)
    {
        _logger.LogInformation("Attaching inline animation for element {ElementId} and property {Property}.",
            element.Id.Value, property);
        if (PropertyPair.Find(property) is { } pair)
        {
            // One layer while the two stand as one, and a layer for each otherwise.
            if (pair.IsSeparated.Value && ReferenceEquals(property, pair))
            {
                foreach (IAnimatablePropertyAdapter adapter in pair.Adapters.Where(adapter => adapter.Animation != null))
                    AttachInline(adapter, element);
                return;
            }

            if (!pair.IsSeparated.Value)
                property = pair;
            if (!_inlinePairs.ContainsKey(pair))
            {
                _inlinePairs[pair] = pair.IsSeparated.Skip(1).Subscribe(_ => ReplaceInlines(pair, element));
            }
        }

        if (FindInline(element, property) != null)
        {
            _logger.LogWarning("Inline animation already attached for element {ElementId}.", element.Id.Value);
            return;
        }

        if (GetViewModelFor(element) is not { } viewModel)
        {
            _logger.LogError("Failed to attach inline animation for element {ElementId}.", element.Id.Value);
            return;
        }

        Inlines.Add(new InlineAnimationLayerViewModel(property, this, viewModel));
        _logger.LogInformation("Inline animation attached successfully for element {ElementId}.", element.Id.Value);
    }

    // The layer that shows property on element's track. Each caller makes its own adapter of a property, so a layer
    // of the same engine property counts as well, and a property of two that stand as one is in their one layer, as
    // AttachInline shows it.
    internal InlineAnimationLayerViewModel? FindInline(Element element, IAnimatablePropertyAdapter property)
    {
        if (PropertyPair.Find(property) is { IsSeparated.Value: false } pair)
            property = pair;

        IProperty? engineProperty = property.GetEngineProperty();
        return Inlines.FirstOrDefault(x => x.Element.Model == element
            && (ReferenceEquals(x.Property, property)
                || (engineProperty != null && ReferenceEquals(x.Property.GetEngineProperty(), engineProperty))));
    }

    // Snaps a drag to element edges but exclude's and moving's, the scene's targets and extra, else to the BPM grid.
    internal SnapResult SnapTime(MediaTime time, float scale, bool disabled, Element? exclude,
        IEnumerable<ElementViewModel>? moving = null, IEnumerable<MediaTime>? extra = null)
    {
        if (disabled || !IsSnapEnabled.Value)
        {
            return new SnapResult(time, false);
        }

        // Only an element that touches the reach has an edge in it. Scene order decides between equally near edges.
        MediaTime reach = SnapHelper.GetReach(scale);
        using var near = new PooledList<Element>();
        SceneElementIndex index = Scene.ElementIndex;
        index.Query(time - reach, time + reach, near);
        near.Span.Sort(index.CompareSceneOrder);

        HashSet<Element>? leaving = moving?.Select(item => item.Model).ToHashSet();
        IEnumerable<Element> others = leaving is null
            ? near
            : near.Where(element => !leaving.Contains(element));
        IEnumerable<MediaTime> candidates = SnapHelper
            .CollectElementCandidates(others, exclude)
            .Concat(SnapHelper.CollectSceneCandidates(Scene, CurrentTime.Value));
        if (extra != null)
        {
            candidates = candidates.Concat(extra);
        }

        return SnapHelper.Snap(
            time, candidates, Options.Value.BpmGrid, Scene.GetFrameRate(), scale);
    }

    private void ReplaceInlines(PropertyPair pair, Element element)
    {
        InlineAnimationLayerViewModel[] layers = [.. Inlines.Where(x => x.Element.Model == element && pair.Contains(x.Property))];
        if (layers.Length == 0)
        {
            if (_inlinePairs.Remove(pair, out IDisposable? subscription))
                subscription.Dispose();
            return;
        }

        foreach (InlineAnimationLayerViewModel layer in layers)
            RemoveInline(layer);
        AttachInline(pair, element);
    }

    public void DetachInline(InlineAnimationLayerViewModel item)
    {
        RemoveInline(item);
        // This holds on to the two and to the object they belong to, which nothing shows any more.
        if (PropertyPair.Find(item.Property) is { } pair && !Inlines.Any(x => pair.Contains(x.Property))
            && _inlinePairs.Remove(pair, out IDisposable? subscription))
        {
            subscription.Dispose();
        }
    }

    private void RemoveInline(InlineAnimationLayerViewModel item)
    {
        _logger.LogInformation("Detaching inline animation for element {ElementId}.", item.Element.Model.Id.Value);
        if (item.LayerHeader.Value is { } layerHeader)
        {
            layerHeader.Inlines.Remove(item);
        }

        Inlines.Remove(item);
        item.Dispose();
        _logger.LogInformation("Inline animation detached successfully for element {ElementId}.",
            item.Element.Model.Id.Value);
    }

    public void ClearSelected()
    {
        ClearSelectedElements();
        ClearEditPoint();
        FrameSelection.Value = null;
    }

    internal void ClearSelectedElements()
    {
        _selection.SelectedElements.Clear();
        _rangeAnchor = null;
        // The selected object outlived the list before; a cleared selection left commands and the
        // inspector pointing at a clip that is no longer selected.
        if (_selection.SelectedObject.Value is not null)
            _selection.Select(null);
    }

    internal void SelectAll()
    {
        _selection.SelectAll(Scene);
        SettleSelection();
    }

    internal const float ZoomStep = 1.2f;

    // The playhead stays where it is in the view, as the pointer does when zooming with the wheel.
    internal void ZoomAroundPlayhead(float factor) => SetScaleAroundPlayhead(Options.Value.Scale * factor);

    internal void ResetZoom() => SetScaleAroundPlayhead(1);

    // Where the scene ends, or the last element if that is later.
    internal MediaTime GetContentEnd()
    {
        MediaTime end = Scene.Start.Value + Scene.Duration.Value;
        return MaximumTime.Value > end ? MaximumTime.Value : end;
    }

    private void FitScene() => RequestFit(new TimeRange(Scene.Start.Value, Scene.Duration.Value), null);

    // From the first selected element's start to the last one's end, and the topmost one's layer.
    private void FitSelectedElements()
    {
        if (SelectedElements.Count == 0) return;

        MediaTime start = MediaTime.MaxValue;
        MediaTime end = MediaTime.MinValue;
        int top = int.MaxValue;
        foreach (ElementViewModel item in SelectedElements)
        {
            TimeRange range = item.Model.Range;
            if (range.Start < start) start = range.Start;
            if (range.End > end) end = range.End;
            top = Math.Min(top, item.Model.ZIndex.Value);
        }

        RequestFit(TimeRange.FromRange(start, end), top);
    }

    // A shown view takes the fit at once. A fit still pending means another tab hides the timeline, as when the
    // palette runs one, so the timeline comes to the front, where its new view takes the fit.
    private void RequestFit(TimeRange range, int? zindex)
    {
        PendingFit.Value = (range, zindex);
        if (PendingFit.Value is not null) EditorContext.OpenToolTab(this);
    }

    private void SetScaleAroundPlayhead(float scale)
        => SetScaleAround(_editorClock.CurrentTime.Value.TimeToPixel(Options.Value.Scale), Options.Value.Offset, scale);

    // Changes the scale keeping the content at anchor, in pixels at the current scale, where it is in a view scrolled to
    // offset. TimelineOptions keeps the scale in range and the offset at or past zero.
    internal void SetScaleAround(double anchor, System.Numerics.Vector2 offset, float scale)
    {
        TimelineOptions options = Options.Value;
        scale = Math.Clamp(scale, TimelineOptions.MinScale, TimelineOptions.MaxScale);
        offset.X = TimelineHelper.ZoomOffsetX(anchor, offset.X, options.Scale, scale);
        Options.Value = options with { Scale = scale, Offset = offset };
    }

    public void SelectElement(ElementViewModel item)
    {
        if (!_selection.SelectedElements.Contains(item.Model))
            _selection.SelectedElements.Add(item.Model);
    }

    // Selects the elements in range on the layers and no others. A pointer move changes few of them, so only those
    // that enter or leave the selection notify. An additive range keeps the elements it started with, so Shift
    // extends the selection as it does in the graph editor. The bounds of a rectangle, in timeline pixels, leave out what
    // it misses on the row of a folded group, where the elements beside the bar are on lines of their own.
    internal void SelectRange(
        TimeRange range, int firstLayer, int lastLayer, IReadOnlyCollection<Element>? keep = null, (double Top, double Bottom)? bounds = null)
    {
        using var candidates = new PooledList<Element>();
        SceneElementIndex index = Scene.ElementIndex;
        for (int layer = firstLayer; layer <= lastLayer; layer++)
        {
            index.Query(range.Start, range.End, candidates, layer);
        }

        var entering = new HashSet<Element>(candidates.Count);
        foreach (Element element in candidates)
        {
            if (range.Intersects(element.Range) && !_folding.Hides(element) && IsInBounds(element)) entering.Add(element);
        }

        entering.UnionWith(_folding.FindTails(range, firstLayer, lastLayer).Where(IsInBounds));
        if (keep is not null)
        {
            foreach (Element element in keep)
            {
                if (Scene.Children.Contains(element)) entering.Add(element);
            }
        }

        ApplySelection(entering);

        bool IsInBounds(Element element)
        {
            if (bounds is not { } shown || _folding.GetLines(_folding.GetShownRow(element)) == 0
                || FindViewModelFor(element) is not { } clip) return true;

            double top = clip.GetTop();
            return top < shown.Bottom && top + clip.GetHeight() > shown.Top;
        }
    }

    // The selection an additive range starts with, while its rectangle holds no clip.
    internal void SelectOnly(IEnumerable<Element> elements)
        => ApplySelection(elements.Where(Scene.Children.Contains).ToHashSet());

    private void ApplySelection(HashSet<Element> entering)
    {
        // A run leaves at once, so the clips after it shift once however long the run is.
        ICoreList<Element> selected = _selection.SelectedElements;
        int leaving = 0;
        for (int i = selected.Count - 1; i >= 0; i--)
        {
            if (!entering.Remove(selected[i]))
            {
                leaving++;
            }
            else if (leaving > 0)
            {
                selected.RemoveRange(i + 1, leaving);
                leaving = 0;
            }
        }

        selected.RemoveRange(0, leaving);
        selected.AddRange(entering);
    }

    public void SwitchSelectedElement(ElementViewModel item)
    {
        ICoreList<Element> selected = _selection.SelectedElements;
        if (!selected.Remove(item.Model))
        {
            selected.Add(item.Model);
            // The clip just added becomes the one commands and the inspector follow, as a plain click would.
            _selection.Select(item.Model);
            _rangeAnchor = item.Model;
        }
        else
        {
            if (ReferenceEquals(_rangeAnchor, item.Model))
                _rangeAnchor = selected.Count > 0 ? selected[^1] : null;

            if (ReferenceEquals(_selection.SelectedObject.Value, item.Model))
            {
                // The object the selection pointed at left it; move it to a clip that is still selected.
                _selection.Select(selected.Count > 0 ? selected[^1] : null);
            }
        }
    }

    // A plain click on one of several selected clips, released without a drag, leaves only that clip selected.
    internal void SelectSingleElement(Element element)
    {
        ICoreList<Element> selected = _selection.SelectedElements;
        if (selected.Count == 1 && ReferenceEquals(selected[0], element))
        {
            // The list can already hold one clip while the primary is null, as after SelectElement.
            _selection.Select(element);
            _rangeAnchor = element;
            return;
        }

        // Drop the others one by one so the clicked clip stays attached and does not flash unselected.
        for (int i = selected.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(selected[i], element))
                selected.RemoveAt(i);
        }

        if (!selected.Contains(element))
            selected.Add(element);
        _selection.Select(element);
        _rangeAnchor = element;
    }

    // A plain click starts the range a later Shift+click measures from.
    internal void SetSelectionAnchor(Element element)
    {
        if (Scene.Children.Contains(element))
            _rangeAnchor = element;
    }

    // Selects what a marquee spanning the anchor and the clicked clip would, with the clicked clip as the primary.
    // With additive (Ctrl/Cmd+Shift) the clips already selected stay in the range.
    internal void ExtendSelectionTo(Element target, bool additive)
    {
        Element? anchor = _rangeAnchor is { } candidate
            && Scene.Children.Contains(candidate)
            && _selection.SelectedElements.Contains(candidate)
                ? candidate
                : GetPrimarySelectedElement();
        if (anchor is not null)
            _rangeAnchor = anchor;

        if (anchor is null || ReferenceEquals(anchor, target))
        {
            if (!additive)
            {
                // A Shift+click on the anchor collapses the previous range to that one clip.
                SelectSingleElement(target);
            }
            else
            {
                if (!_selection.SelectedElements.Contains(target))
                    _selection.SelectedElements.Add(target);
                // Keep the existing selection, but the clip just clicked leads it.
                _selection.Select(target);
                _rangeAnchor = target;
            }

            return;
        }

        MediaTime start = anchor.Start.Value < target.Start.Value ? anchor.Start.Value : target.Start.Value;
        MediaTime end = anchor.Range.End > target.Range.End ? anchor.Range.End : target.Range.End;
        int anchorLayer = _folding.GetShownRow(anchor);
        int targetLayer = _folding.GetShownRow(target);
        SelectRange(TimeRange.FromRange(start, end), Math.Min(anchorLayer, targetLayer), Math.Max(anchorLayer, targetLayer),
            additive ? _selection.SelectedElements.ToArray() : null);
        if (_selection.SelectedElements.Contains(target))
            _selection.Select(target);
    }

    // Keeps the primary object on a clip the selection still holds. Marquee and menu selections change the list
    // without a click that would move it, so they settle it once the gesture ends.
    internal void SettleSelection()
    {
        Element? primary = GetPrimarySelectedElement();
        _selection.Select(primary);
        _rangeAnchor = primary;
    }

    // The selected clip the inspector and commands follow: the primary one while it is selected, else the first
    // clip in timeline order.
    private Element? GetPrimarySelectedElement()
    {
        if (_selection.SelectedObject.Value is Element primary && _selection.SelectedElements.Contains(primary))
            return primary;

        return _selection.SelectedElements
            .OrderBy(element => element.Start.Value)
            .ThenBy(element => element.ZIndex.Value)
            .FirstOrDefault();
    }

    private void SetSelected(Element element, bool selected)
    {
        // Selecting an element gives it a view model; one that has none was not selected.
        if ((selected ? GetViewModelFor(element) : FindViewModelFor(element)) is not { } item)
            return;

        item.IsSelected.Value = selected;
        if (selected)
            SelectedElements.Add(item);
        else
            SelectedElements.Remove(item);

        RaiseCanExecuteChanged();
    }

    public object? GetService(Type serviceType)
    {
        return EditorContext.GetService(serviceType);
    }
}
