using System.Globalization;
using System.Reactive;
using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.Services;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services.PrimitiveImpls;
using Beutl.Utilities;
using FluentAvalonia.UI.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ElementViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly Subject<Unit> _thumbnailsInvalidatedSubject = new();
    private readonly Subject<Unit> _elementEditedSubject = new();
    private readonly ReactivePropertySlim<string?> _flowInputWarning = new();
    private CancellationTokenSource? _thumbnailsCts;
    private IThumbnailsProvider? _currentThumbnailsProvider;
    private readonly IThumbnailCacheService _thumbnailCacheService = ThumbnailCacheService.Instance;
    private EventHandler? _thumbnailsInvalidatedHandler;
    private int _lastVisibleStart = -1;
    private int _lastVisibleEnd = -1;
    private CancellationTokenSource? _scrollThumbnailsCts;

    // The proxy store/queue handlers marshal via Dispatcher.UIThread.Post, so a posted callback can
    // run after Dispose; they bail on this flag instead of touching disposed reactive state.
    private bool _isDisposed;
    private bool _viewStateInitialized;
    private readonly Subject<(int Start, int End)> _visibleRangeSubject = new();
    private readonly IProxyStore? _proxyStore;
    private readonly IProxyJobQueue? _proxyJobQueue;
    private IReadOnlyList<(Uri Uri, VideoDeinterlaceOptions Deinterlace)>? _proxySourceKey;
    private IReadOnlyList<(ProxyFingerprint Fingerprint, VideoDeinterlaceOptions Deinterlace)> _proxyFingerprints = [];

    public Func<int, int, List<int>>? GetMissingThumbnailIndices;
    public Func<int, int, List<int>>? GetMissingWaveformIndices;
    public Func<(int Start, int End)>? GetVisibleThumbnailRange;
    public Func<(int Start, int End)>? GetVisibleWaveformRange;
    internal Func<int, double, (int Start, int End)>? GetVisibleThumbnailRangeForLayout;
    internal Func<int, double, (int Start, int End)>? GetVisibleWaveformRangeForLayout;
    public Func<double>? GetMediaViewportWidth;

    public ElementViewModel(Element element, TimelineTabViewModel timeline)
    {
        Model = element;
        Timeline = timeline;
        Scene = timeline.Scene;

        InitializeElementGroup();
        InitializeGroupDisplay();
        InitializeAgentMark();
        InitializeNoticeLabel();
        InitializeStandsStill();
        InitializeArrival();
        FollowMarker.Subscribe(name => TimelineTabExtension.FollowMarker(this, name)).AddTo(_disposables);
        FollowNearestBeat.Subscribe(() => TimelineTabExtension.FollowNearestBeat(this)).AddTo(_disposables);
        StopFollowing.Subscribe(() => TimelineTabExtension.StopFollowing(this)).AddTo(_disposables);

        FollowIndicator = element.FollowMarker.GetObservable()
            .CombineLatest(element.FollowBeat.GetObservable(), element.FollowOffset.GetObservable(), CreateFollowIndicator)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        IsEnabled = ElementVisibility.Observe(element)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        IsLocked = element.IsLocked.GetObservable()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        Name = element.Name.GetObservable()
            .ToReactiveProperty()
            .AddTo(_disposables)!;
        InitializeShownName();

        IObservable<int> zIndexSubject = element.ZIndex.GetObservable();
        Margin = zIndexSubject.CombineLatest(Tail, ObserveTop)
            .Switch()
            .CombineLatest(FoldOffset, (top, offset) => new Thickness(0, top + offset, 0, 0))
            .ToReactiveProperty()
            .AddTo(_disposables);

        BorderMargin = element.Start.GetObservable()
            .CombineLatest(timeline.Scale)
            .Select(item => new Thickness(item.First.TimeToPixel(item.Second), 0, 0, 0))
            .ToReactiveProperty()
            .AddTo(_disposables);

        Width = element.Length.GetObservable()
            .CombineLatest(timeline.Scale)
            .Select(item => item.First.TimeToPixel(item.Second))
            .ToReactiveProperty()
            .AddTo(_disposables);

        Color = element.AccentColor.GetObservable()
            .Select(c => c.ToAvaColor())
            .ToReactiveProperty()
            .AddTo(_disposables);

        RestBorderColor = Color.Select(GetRestBorderColor)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        TextColor = Color.Select(ColorGenerator.GetTextColor)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        Split.Where(_ => GetClickedTime != null)
            .Subscribe(_ => OnSplit(GetClickedTime!()))
            .AddTo(_disposables);

        SplitByCurrentFrame
            .Subscribe(_ => OnSplit(timeline.CurrentTime.Value))
            .AddTo(_disposables);

        Cut.Subscribe(OnCut)
            .AddTo(_disposables);

        Copy = new AsyncReactiveCommand()
            .WithSubscribe(OnCopy)
            .DisposeWith(_disposables);

        Delete.Subscribe(OnDelete)
            .AddTo(_disposables);

        Color.Skip(1)
            .Subscribe(c => Attributes.SetAccentColor(Model, c.ToBtlColor()))
            .AddTo(_disposables);

        FinishEditingAnimation.Subscribe(OnFinishEditingAnimation)
            .AddTo(_disposables);

        BringAnimationToTop.Subscribe(OnBringAnimationToTop)
            .AddTo(_disposables);

        ChangeToOriginalDuration.Subscribe(OnChangeToOriginalDuration)
            .AddTo(_disposables);

        zIndexSubject.Subscribe(number =>
            {
                // A header's number is its index in LayerHeaders.
                LayerHeader.Value = number >= 0 && number < Timeline.LayerHeaders.Count
                    ? Timeline.LayerHeaders[number]
                    : null;
            })
            .AddTo(_disposables);

        IsLockedItself = IsLocked
            .CombineLatest(
                LayerHeader.Select(h => h is null
                    ? Observable.Return(false)
                    : h.IsLocked).Switch(),
                (el, layer) => el || layer)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        // The user's locks: the element's own, its TimelineLayer's, or that of a group that holds it.
        IsLockedByUser = IsLockedItself
            .CombineLatest(ElementEditability.ObserveLockedGroups(element, Scene), (itself, group) => itself || group)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        IsRecoveryProtected = Observable.FromEventPattern(
                handler => element.RecoveryProtectionChanged += handler,
                handler => element.RecoveryProtectionChanged -= handler)
            .Select(_ => element.IsRecoveryProtected)
            .ToReadOnlyReactivePropertySlim(element.IsRecoveryProtected)
            .AddTo(_disposables);

        // Editable unless it is locked, or recovery keeps its file because part of it could not be
        // loaded (saving would not write the edits).
        IsEditable = IsLockedByUser
            .CombineLatest(IsRecoveryProtected, (locked, isProtected) => !locked && !isProtected)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        IsEditable.Skip(1).Merge(IsLockedByUser.Skip(1))
            .Where(_ => IsSelected.Value)
            .Subscribe(_ => Timeline.InvalidateSelectionBar())
            .AddTo(_disposables);

        // Locking a protected clip would not be saved and would block its repair (see
        // ElementAttributeService.SetLocked); unlocking one stays possible.
        CanToggleLock = IsLocked
            .CombineLatest(IsRecoveryProtected, (locked, isProtected) => locked || !isProtected)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        RecoveryProtectionToolTip = IsRecoveryProtected
            .Select(isProtected => isProtected ? MessageStrings.RecoveryProtectedElementToolTip : null)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        _flowInputWarning.AddTo(_disposables);
        UndisplayableDataToolTip.AddTo(_disposables);
        ClipToolTip = RecoveryProtectionToolTip.CombineLatest(UndisplayableDataToolTip, _flowInputWarning,
                (recovery, data, warning) => string.Join("\n\n", new[] { recovery, data, warning }.OfType<string>()))
            .Select(text => text.Length == 0 ? null : text)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        // Must stay after IsEditable is assigned — the handler reads it. Skip(1) drops the initial
        // sync emit; while locked a rename must not persist, so snap Name.Value back to Model.Name.
        Name.Skip(1)
            .Subscribe(v =>
            {
                if (v == Model.Name.Value) return;

                if (IsEditable.Value)
                    Timeline.EditorContext.GetRequiredService<IElementAttributeService>().SetName(Model, v);
                else Name.Value = Model.Name.Value;
            })
            .AddTo(_disposables);

        Scope = new ElementScopeViewModel(Model, this);

        _enterPart.AddTo(_disposables);
        _exitPart.AddTo(_disposables);
        MatteIndicator.AddTo(_disposables);

        IsThumbnailsKindAudio = ThumbnailsKind.Select(k => k == Engine.ThumbnailsKind.Audio)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        IsThumbnailsKindVideo = ThumbnailsKind.Select(k => k == Engine.ThumbnailsKind.Video)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        // One that is too narrow for its pictures has the same ground, as it has among the others while the pointer is elsewhere.
        // So has one whose pictures are still to come from another computer.
        IsOnMedia = ThumbnailsKind.CombineLatest(IsTail, Width, IsThumbnailsDisabled, Arrival, (kind, isTail, width, isDisabled, arrival) => !isTail
                && (kind != Engine.ThumbnailsKind.None || arrival is not null
                    || (width < MinimumThumbnailWidth && !isDisabled && FindThumbnailsProvider() is not null)))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        IsTooNarrowForTag = IsOnMedia.CombineLatest(Width, (onMedia, width) => onMedia && width < MinimumTagWidth)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        NameTagBrush = IsOnMedia.CombineLatest(Color, (onMedia, color) => onMedia ? new ImmutableSolidColorBrush(color) : null)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        IsLeftOut.AddTo(_disposables);

        _proxyStore = Timeline.EditorContext.GetService<IProxyStore>();
        _proxyJobQueue = Timeline.EditorContext.GetService<IProxyJobQueue>();
        ProxyIndicatorBrush = ProxyIndicatorState
            .Select(GetProxyStateBrush)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables)!;
        ProxyIndicatorTooltip = ProxyIndicatorState
            .Select(GetProxyStateText)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables)!;
    }

    internal void InitializeViewState()
    {
        if (_isDisposed || _viewStateInitialized) return;
        _viewStateInitialized = true;
        InitializeTransition();
        InitializeTrackMatte();
        InitializeThumbnails();
        InitializeProxyIndicator();
        InitializeAnalysisLine();
        InitializeClippingMarks();
        InitializeUndisplayableDataIndicator();
        InitializeAnimationMarks();
    }

    private void InitializeUndisplayableDataIndicator()
    {
        _elementEditedSubject.Merge(IsRecoveryProtected.Skip(1).Select(_ => Unit.Default))
            .Throttle(TimeSpan.FromMilliseconds(250))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshUndisplayableDataIndicator())
            .AddTo(_disposables);
        RefreshUndisplayableDataIndicator();
    }

    private void RefreshUndisplayableDataIndicator()
    {
        if (_isDisposed) return;
        try
        {
            var counts = UndisplayableDataScanner.CountIssues(Model);
            UndisplayableDataToolTip.Value = counts.Count == 0 ? null : string.Format(CultureInfo.CurrentCulture,
                UndisplayableDataStrings.ClipIssueSummary,
                string.Join("\n", counts.OrderBy(pair => pair.Key).Select(pair =>
                    string.Format(CultureInfo.CurrentCulture, UndisplayableDataStrings.IssueCount,
                        UndisplayableDataEntry.GetKindLabel(pair.Key), pair.Value))));
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            _logger.LogWarning(ex, "Failed to inspect undisplayable data in element {ElementId}", Model.Id.Value);
            UndisplayableDataToolTip.Value = null;
        }
    }

    private void InitializeElementGroup()
    {
        GroupSelectedElements.Subscribe(_ => OnGroupSelectedElements())
            .AddTo(_disposables);

        UngroupSelectedElements.Subscribe(_ => OnUngroupSelectedElements())
            .AddTo(_disposables);
    }

    public Func<(Thickness Margin, Thickness BorderMargin, double Width), CancellationToken, Task> AnimationRequested
    {
        get;
        set;
    } = (_, _) => Task.CompletedTask;

    public Action RenameRequested { get; set; } = () => { };

    public Func<MediaTime>? GetClickedTime { get; set; }

    public TimelineTabViewModel Timeline { get; }

    public Element Model { get; }

    public ElementScopeViewModel Scope { get; }

    public Scene Scene { get; }

    public ReadOnlyReactivePropertySlim<bool> IsEnabled { get; }

    public ReadOnlyReactivePropertySlim<bool> IsLocked { get; }

    public ReadOnlyReactivePropertySlim<bool> IsLockedByUser { get; }

    // The element or its layer is locked, which it shows with a lock. In a locked group only the group shows one.
    internal ReadOnlyReactivePropertySlim<bool> IsLockedItself { get; }

    // True while recovery keeps the element's original file (Element.IsRecoveryProtected).
    public ReadOnlyReactivePropertySlim<bool> IsRecoveryProtected { get; }

    public ReadOnlyReactivePropertySlim<bool> IsEditable { get; }

    public ReadOnlyReactivePropertySlim<bool> CanToggleLock { get; }

    public ReadOnlyReactivePropertySlim<string?> RecoveryProtectionToolTip { get; }
    public ReactivePropertySlim<string?> UndisplayableDataToolTip { get; } = new();

    public IReadOnlyReactiveProperty<string?> FlowInputWarning => _flowInputWarning;

    public ReadOnlyReactivePropertySlim<string?> ClipToolTip { get; }

    internal ReadOnlyReactivePropertySlim<FollowIndicatorContent?> FollowIndicator { get; }

    internal void SetFlowInputWarning(string? warning) => _flowInputWarning.Value = warning;

    public ReactiveProperty<string> Name { get; }

    public ReactiveProperty<Thickness> Margin { get; }

    public ReactiveProperty<Thickness> BorderMargin { get; }

    public ReactiveProperty<double> Width { get; }

    public ReactiveProperty<bool> IsSelected { get; } = new(false);

    // Whether what is dragged over the timeline goes on this element, such as an effect.
    internal ReactivePropertySlim<bool> IsDropTarget { get; } = new();

    public ReactivePropertySlim<LayerHeaderViewModel?> LayerHeader { get; } = new();

    public ReactiveProperty<Avalonia.Media.Color> Color { get; }

    public ReadOnlyReactivePropertySlim<Avalonia.Media.Color> RestBorderColor { get; }

    internal static Avalonia.Media.Color GetRestBorderColor(Avalonia.Media.Color color)
        => ((Color2)color).LightenPercent(-0.3f);

    public ReadOnlyReactivePropertySlim<Avalonia.Media.Color> TextColor { get; }

    public ReactiveCommand Split { get; } = new();

    public ReactiveCommand SplitByCurrentFrame { get; } = new();

    public AsyncReactiveCommand Cut { get; } = new();

    public AsyncReactiveCommand Copy { get; }

    public ReactiveCommand Delete { get; } = new();

    public ReactiveCommand GroupSelectedElements { get; } = new();

    public ReactiveCommand UngroupSelectedElements { get; } = new();

    public ReactiveCommand FinishEditingAnimation { get; } = new();

    public ReactiveCommand BringAnimationToTop { get; } = new();

    public ReactiveCommand ChangeToOriginalDuration { get; } = new();

    internal ReactiveCommand<string> FollowMarker { get; } = new();

    internal ReactiveCommand FollowNearestBeat { get; } = new();

    internal ReactiveCommand StopFollowing { get; } = new();

    public ReactivePropertySlim<ThumbnailsKind> ThumbnailsKind { get; } = new(Engine.ThumbnailsKind.None);

    public ReadOnlyReactivePropertySlim<bool> IsThumbnailsKindVideo { get; }

    public ReadOnlyReactivePropertySlim<bool> IsThumbnailsKindAudio { get; }

    // Whether the element shows pictures or a waveform, on a dark ground with its name on a tag. Beside a folded group only
    // the color of the element is left.
    internal ReadOnlyReactivePropertySlim<bool> IsOnMedia { get; }

    internal ReadOnlyReactivePropertySlim<bool> IsTooNarrowForTag { get; }

    internal ReadOnlyReactivePropertySlim<ImmutableSolidColorBrush?> NameTagBrush { get; }

    // Whether nothing of the element is rendered because its layer is off or others are soloed. The view sets it for the
    // elements it shows.
    internal ReactivePropertySlim<bool> IsLeftOut { get; } = new();

    public ReactivePropertySlim<bool> IsThumbnailsDisabled { get; } = new();

    public ReactivePropertySlim<int> VideoThumbnailCount { get; } = new();

    public ReactivePropertySlim<int> WaveformChunkCount { get; } = new();

    public ReactivePropertySlim<double> ThumbnailContentWidth { get; } = new(double.NaN);

    public ReactivePropertySlim<double> ThumbnailContentOffsetX { get; } = new(0d);

    public ReactivePropertySlim<bool> IsThumbnailPreviewActive { get; } = new(false);

    public ReactivePropertySlim<bool> ShowProxyIndicator { get; } = new();

    public ReactivePropertySlim<ProxyState> ProxyIndicatorState { get; } = new(ProxyState.None);

    public ReadOnlyReactivePropertySlim<IBrush> ProxyIndicatorBrush { get; }

    public ReadOnlyReactivePropertySlim<string> ProxyIndicatorTooltip { get; }

    internal event Action<IReadOnlyList<(int Index, Avalonia.Media.Imaging.Bitmap? Thumbnail)>>? ThumbnailBatchReady;

    public event Action? ThumbnailsClear;

    internal event Action? MediaPreviewClear;

    internal event Action? MediaPreviewCommitted;

    internal event Action<IReadOnlyList<WaveformChunk>>? WaveformBatchReady;

    public event Action? WaveformClear;

    public IReadOnlyList<ElementViewModel> GetGroupOrSelectedElements()
    {
        return GetGroupOrSelectedModels()
            .Select(Timeline.GetViewModelFor)
            .OfType<ElementViewModel>()
            .ToArray();
    }

    // The same clips, for what only reads them: a clip that is not on screen has no view model until it needs one.
    internal Element[] GetGroupOrSelectedModels()
        => DuplicateHelper.FindTargets(
            Scene, Timeline.SelectedElements.Select(item => item.Model.Id.Value), Model.Id.Value);

    // The elements a trim acts on. The bar of a group changes its own time alone, not that of what is in it.
    internal Element[] GetLinkedOrSelectedModels()
        => DuplicateHelper.FindWithGroupSiblings(
            Scene, Timeline.SelectedElements.Select(item => item.Model.Id.Value), Model.Id.Value);

    internal Element[] GetGroupOrSelectedModelsOrSelf()
    {
        Element[] models = GetGroupOrSelectedModels();
        return models.Length == 0 ? [Model] : models;
    }

    // What an item of the menu acts on that gives elements a value, such as a color: this element, and those that are selected
    // together with it. What is only linked with them keeps its own.
    internal IEnumerable<Element> SelectionOrSelf()
    {
        var selection = Timeline.EditorContext.GetRequiredService<IEditorSelection>().SelectedElements;
        return selection.Contains(Model) ? selection : [Model];
    }

    internal Element[] GetEditableSelectionOrSelf() => [.. SelectionOrSelf().Where(IsEditableInScene)];

    private bool IsEditableInScene(Element element)
        => ReferenceEquals(element.HierarchicalParent, Scene) && !Scene.IsElementLocked(element);

    // Without the elements of a locked layer, where a lock of their own shows no difference, and without those that recovery
    // protects, which cannot be locked (ElementAttributeService.SetLocked).
    internal Element[] GetLockableSelectionOrSelf()
        => [.. SelectionOrSelf().Where(element => !Scene.IsLayerLocked(element.ZIndex.Value)
            && (element.IsLocked.Value || !element.IsRecoveryProtected))];

    // The one of targets whose state the menu shows, and turns for all of them: this element, or the first of the others while
    // this one cannot be changed.
    internal Element LeadOf(Element[] targets) => targets.Contains(Model) ? Model : targets[0];

    internal bool IsLeadShown(Element[] targets) => ElementVisibility.IsShown(LeadOf(targets));

    private IElementAttributeService Attributes => Timeline.EditorContext.GetRequiredService<IElementAttributeService>();

    // Edits each of targets in one step of the history, which the services that edit calls join.
    internal void EditAll(
        Element[] targets, Action<Element> edit, string name, [CallerArgumentExpression(nameof(name))] string? expression = null)
    {
        if (targets.Length == 0) return;

        Timeline.EditorContext.GetRequiredService<HistoryManager>().ExecuteInTransaction(() =>
        {
            foreach (Element element in targets)
                edit(element);
        }, name, expression);
    }

    internal void ToggleEnabled()
    {
        if (GetEditableSelectionOrSelf() is not { Length: > 0 } targets) return;

        bool show = !IsLeadShown(targets);
        EditAll(targets, element => ElementVisibility.Set(element, show, Timeline.EditorContext), CommandNames.ChangeElementEnabled);
    }

    internal void ToggleLocked()
    {
        if (GetLockableSelectionOrSelf() is not { Length: > 0 } targets) return;

        bool isLocked = !LeadOf(targets).IsLocked.Value;
        EditAll(targets, element => Attributes.SetLocked(element, isLocked), CommandNames.ChangeElementLocked);
    }

    // What the color picker starts with for targets.
    internal Avalonia.Media.Color GetAccentColor(Element[] targets) => LeadOf(targets).AccentColor.Value.ToAvaColor();

    // The color picker stays open while other things are done, so an element can have been locked or removed since it was chosen.
    internal void SetAccentColor(Element[] elements, Avalonia.Media.Color color)
        => EditAll(
            [.. elements.Where(IsEditableInScene)], element => Attributes.SetAccentColor(element, color.ToBtlColor()),
            CommandNames.ChangeElementColor);

    internal sealed record FollowIndicatorContent(string Label, string Tooltip, bool IsMarker);

    private static FollowIndicatorContent? CreateFollowIndicator(string? marker, double? beat, MediaTime offset)
    {
        if (marker is null && beat is null) return null;

        CultureInfo culture = CultureInfo.CurrentCulture;
        string signedOffset = offset.ToSeconds().ToString("+0.00;-0.00;+0.00", culture);
        if (marker is not null)
        {
            string name = marker.Length == 0 ? Strings.MarkerSearch_Unnamed : marker;
            return new(name, string.Format(culture, Strings.FollowsMarkerTooltip, name, signedOffset), IsMarker: true);
        }

        string beatLabel = beat!.Value.ToString("0.########", culture);
        return new($"♩ {beatLabel}", string.Format(culture, Strings.FollowsBeatTooltip, beatLabel, signedOffset), IsMarker: false);
    }

    public bool CanGroupSelectedElements()
    {
        HashSet<Guid> ids = GetEditableSelectedIdsOrSelf();
        // SetEquals copies ids into a new set for every group; compare the sizes first instead.
        return ids.Count >= 2 && !Scene.Groups.Any(x => x.Count == ids.Count && x.All(ids.Contains));
    }

    public bool CanUngroupSelectedElements()
    {
        HashSet<Guid> ids = GetEditableSelectedIdsOrSelf();
        return ids.Any(id => Scene.FindGroup(id) is not null);
    }

    public void Dispose()
    {
        _isDisposed = true;

        if (_currentThumbnailsProvider != null && _thumbnailsInvalidatedHandler != null)
        {
            _currentThumbnailsProvider.ThumbnailsInvalidated -= _thumbnailsInvalidatedHandler;
        }
        _thumbnailsInvalidatedSubject.Dispose();
        _elementEditedSubject.Dispose();
        _visibleRangeSubject.Dispose();
        _previewTimer?.Stop();
        CancelThumbnailsLoading();
        CancelScrollThumbnailsLoading();

        _disposables.Dispose();
        LayerHeader.Dispose();
        Scope.Dispose();

        ThumbnailsKind.Dispose();
        VideoThumbnailCount.Dispose();
        WaveformChunkCount.Dispose();
        ThumbnailContentWidth.Dispose();
        ThumbnailContentOffsetX.Dispose();
        IsThumbnailPreviewActive.Dispose();
        ShowProxyIndicator.Dispose();
        ProxyIndicatorState.Dispose();
        KeyFrameMarkTimes.Dispose();
        KeyFrameRepeatTimes.Dispose();
        IsDropTarget.Dispose();

        LayerHeader.Value = null!;
        AnimationRequested = (_, _) => Task.CompletedTask;
        GetClickedTime = null;
        GetMissingThumbnailIndices = null;
        GetMissingWaveformIndices = null;
        GetVisibleThumbnailRange = null;
        GetVisibleWaveformRange = null;
        GetVisibleThumbnailRangeForLayout = null;
        GetVisibleWaveformRangeForLayout = null;
        GetMediaViewportWidth = null;
    }

    public async void AnimationRequest(int layerNum)
    {
        var inlines = Timeline.Inlines
            .Where(x => x.Element == this)
            .Select(x => (ViewModel: x, Context: x.PrepareAnimation()))
            .ToArray();
        var scope = Scope.PrepareAnimation();

        Timeline.FlushGroups();
        Thickness newMargin = new(0, Tail.Value is null ? Timeline.CalculateLayerTop(layerNum) : GetTop(), 0, 0);

        foreach (var (item, context) in inlines)
            item.AnimationRequest(context, newMargin, BorderMargin.Value);

        Task task1 = Scope.AnimationRequest(scope);
        Task task2 = AnimationRequested((newMargin, BorderMargin.Value, Width.Value), CancellationToken.None);

        await Task.WhenAll(task1, task2);
        Margin.Value = newMargin;
    }

    public async Task AnimationRequest(PrepareAnimationContext context, CancellationToken cancellationToken = default)
    {
        Timeline.FlushGroups();
        var margin = new Thickness(0, GetTop(), 0, 0);
        var borderMargin = new Thickness(Model.Start.Value.TimeToPixel(Timeline.Options.Value.Scale), 0, 0, 0);
        double width = Model.Length.Value.TimeToPixel(Timeline.Options.Value.Scale);

        BorderMargin.Value = context.BorderMargin;
        Margin.Value = context.Margin;
        Width.Value = context.Width;

        foreach (var (item, inlineContext) in context.Inlines)
        {
            item.AnimationRequest(inlineContext, margin, borderMargin, cancellationToken);
        }

        Task task1 = Scope.AnimationRequest(context.Scope, cancellationToken);
        Task task2 = AnimationRequested((margin, borderMargin, width), cancellationToken);

        await Task.WhenAll(task1, task2);
        BorderMargin.Value = borderMargin;
        Margin.Value = margin;
        Width.Value = width;
    }

    // Ripple shifts the dragged edge's delta onto neighbours, so the untouched edge must carry its
    // exact model coordinate — re-deriving it through a lossy pixel->frame round-trip would leak a
    // sub-frame delta onto the wrong side for an off-frame clip and ripple the wrong neighbours.
    internal static (MediaTime Start, MediaTime Length) ResolveRippleResizeBounds(
        bool leftEdge, MediaTime roundedStart, MediaTime roundedLength, MediaTime modelStart, MediaTime modelEnd)
    {
        return leftEdge
            ? (roundedStart, modelEnd - roundedStart)
            : (modelStart, roundedLength);
    }

    internal TimeRange GetResizeRange(bool ripple, bool leftEdge, float scale, Rational rate)
    {
        MediaTime roundedStart = BorderMargin.Value.Left.PixelToTime(scale).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime roundedLength = Width.Value.PixelToTime(scale).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        (MediaTime start, MediaTime length) = ripple || leftEdge
            ? ResolveRippleResizeBounds(leftEdge, roundedStart, roundedLength, Model.Start.Value, Model.Range.End)
            : (roundedStart, roundedLength);
        return new TimeRange(start, length);
    }

    internal ElementResizeRequest GetResizeRequest(bool ripple, bool leftEdge, float scale, Rational rate, bool addHeaders)
    {
        TimeRange range = GetResizeRange(ripple, leftEdge, scale, rate);
        return new ElementResizeRequest(Model, range.Start, range.Duration, GetShownLayer(addHeaders));
    }

    public async Task SubmitViewModelChanges(bool ripple = false, bool leftEdge = false)
    {
        PrepareAnimationContext context = PrepareAnimation();
        MediaTime beforeStart = Model.Start.Value;
        MediaTime beforeEnd = Model.Range.End;

        ElementResizeRequest request = GetResizeRequest(ripple, leftEdge,
            Timeline.Options.Value.Scale, Timeline.FrameRate.Value, addHeaders: true);
        Timeline.EditorContext.GetRequiredService<IElementResizeService>()
            .Resize(Scene, [request], ripple);

        EndResizeMediaPreview(beforeStart, beforeEnd);
        await AnimationRequest(context);
    }

    public PrepareAnimationContext PrepareAnimation()
    {
        return new PrepareAnimationContext(
            Margin: Margin.Value,
            BorderMargin: BorderMargin.Value,
            Width: Width.Value,
            Inlines: Timeline.Inlines
                .Where(x => x.Element == this)
                .Select(x => (ViewModel: x, Context: x.PrepareAnimation()))
                .ToArray(),
            Scope: Scope.PrepareAnimation());
    }

    private void OnDelete()
    {
        Element[] targets = RemovableTargets();
        if (targets.Length == 0) return;
        Timeline.EditorContext.GetRequiredService<IElementStructureService>()
            .Delete(Scene, targets, Timeline.IsRippleEnabled.Value);
    }

    internal Element[] EditableTargets()
        => GetGroupOrSelectedModels().Where(e => !Scene.IsElementLocked(e)).ToArray();

    // IElementStructureService skips the user-locked ones.
    private Element[] RemovableTargets()
        => Timeline.EditorContext.GetRequiredService<IEditorSelection>().GetTargetElements(Scene);

    private void OnBringAnimationToTop()
    {
        if (LayerHeader.Value is { } layerHeader)
        {
            InlineAnimationLayerViewModel[] inlines = Timeline.Inlines.Where(x => x.Element == this).ToArray();
            Array.Sort(inlines, (x, y) => x.Index.Value - y.Index.Value);

            for (int i = 0; i < inlines.Length; i++)
            {
                InlineAnimationLayerViewModel? item = inlines[i];
                int oldIndex = layerHeader.Inlines.IndexOf(item);
                if (oldIndex >= 0)
                {
                    layerHeader.Inlines.Move(oldIndex, i);
                }
            }
        }
    }

    private void OnFinishEditingAnimation()
    {
        if (!IsEditable.Value) return;
        foreach (InlineAnimationLayerViewModel item in Timeline.Inlines.Where(x => x.Element == this).ToArray())
        {
            Timeline.DetachInline(item);
        }
    }

    private HashSet<Guid> GetEditableSelectedIdsOrSelf()
    {
        var ids = new HashSet<Guid>(Timeline.SelectedElements
            .Where(x => x.IsEditable.Value)
            .Select(x => x.Model.Id.Value));

        if (ids.Count == 0 && IsEditable.Value)
        {
            ids.Add(Model.Id.Value);
        }

        return ids;
    }

    private void OnGroupSelectedElements()
    {
        // No self-editability guard: a mixed selection dispatched through a
        // locked first clip must still group its editable members.
        IReadOnlyCollection<Guid> ids = GetEditableSelectedIdsOrSelf();
        if (ids.Count == 0) return;
        Timeline.EditorContext.GetRequiredService<IElementStructureService>().Group(Scene, ids);
    }

    private void OnUngroupSelectedElements()
    {
        IReadOnlyCollection<Guid> ids = GetEditableSelectedIdsOrSelf();
        if (ids.Count == 0) return;
        Timeline.EditorContext.GetRequiredService<IElementStructureService>().Ungroup(Scene, ids);
    }

    private async Task OnCopy()
    {
        Element[] models = GetGroupOrSelectedModels();
        await Timeline.EditorContext.GetRequiredService<IElementClipboardService>().CopyAsync(models);
    }

    private async Task OnCut()
    {
        Element[] models = EditableTargets();
        if (models.Length == 0) return;
        await Timeline.EditorContext.GetRequiredService<IElementClipboardService>()
            .CutAsync(Scene, models, Timeline.IsRippleEnabled.Value);
    }

    public void SplitAt(MediaTime timeSpan)
    {
        SplitCore([.. Scene.IncludeGroupContents([Model])], timeSpan);
    }

    private void OnSplit(MediaTime timeSpan)
    {
        SplitCore(GetGroupOrSelectedModelsOrSelf(), timeSpan);
    }

    private void SplitCore(Element[] targets, MediaTime timeSpan)
    {
        Rational rate = Scene.GetFrameRate();
        MediaTime at = timeSpan.RoundToFrame(rate, MidpointRounding.AwayFromZero);

        Timeline.EditorContext.GetRequiredService<IElementStructureService>().Split(Scene, targets, at);
    }

    private async void OnChangeToOriginalDuration()
    {
        if (!IsEditable.Value) return;

        PrepareAnimationContext context = PrepareAnimation();
        if (Timeline.EditorContext.GetRequiredService<IElementResizeService>()
            .ResizeToOriginalDuration(Scene, Model, Timeline.IsRippleEnabled.Value))
        {
            await AnimationRequest(context);
        }
    }

    public bool HasOriginalDuration()
    {
        return SlippableMedia.HasOriginalDuration(Model, Timeline.EditorContext.GetRequiredService<DecoderRegistry>());
    }

    public record struct PrepareAnimationContext(
        Thickness Margin,
        Thickness BorderMargin,
        double Width,
        (InlineAnimationLayerViewModel ViewModel, InlineAnimationLayerViewModel.PrepareAnimationContext Context)[]
            Inlines,
        ElementScopeViewModel.PrepareAnimationContext Scope);

    private static readonly IBrush s_proxyReadyBrush = new ImmutableSolidColorBrush(Avalonia.Media.Color.FromRgb(0x4C, 0xAF, 0x50));
    private static readonly IBrush s_proxyGeneratingBrush = new ImmutableSolidColorBrush(Avalonia.Media.Color.FromRgb(0x21, 0x96, 0xF3));
    private static readonly IBrush s_proxyStaleBrush = new ImmutableSolidColorBrush(Avalonia.Media.Color.FromRgb(0xFF, 0xB3, 0x00));
    private static readonly IBrush s_proxyFailedBrush = new ImmutableSolidColorBrush(Avalonia.Media.Color.FromRgb(0xF4, 0x43, 0x36));
    private static readonly IBrush s_proxyNoneBrush = new ImmutableSolidColorBrush(Avalonia.Media.Color.FromRgb(0x9E, 0x9E, 0x9E));
}
