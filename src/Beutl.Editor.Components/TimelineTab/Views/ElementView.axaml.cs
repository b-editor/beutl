using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AutoSplitTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TranscriptTab.ViewModels;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Transitions;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;
using Setter = Avalonia.Styling.Setter;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ElementView : UserControl
{
    private static readonly ILogger s_logger = Log.CreateLogger<ElementView>();
    private readonly CompositeDisposable _disposables = [];
    private TimelineTabView? _timeline;
    private MediaTime _pointerPosition;
    private static SimpleColorPickerFlyout? s_colorPickerFlyout;
    private _ResizeBehavior? _resizeBehavior;
    // The press is the second of a double click that did something else than to choose an edit point.
    private bool _isDoubleClickTaken;
    // The width of an element's edge that counts as its boundary with the element beside it; the same zone
    // the edge resize uses.
    private const double BoundaryHitWidth = 10;
    private ElementEdge? _draggingTransitionEdge;
    private double _transitionDragStartX;
    private MediaTime _transitionDragStartDuration;
    private readonly TimelineSnapFeedback _snapFeedback = new();
    private IPointer? _interactionPointer;
    private int _keepRealized;
    // What the color picker was opened for, which stays that when the selection changes meanwhile.
    private Element[] _colorTargets = [];

    internal bool KeepRealized => _keepRealized > 0 || IsKeyboardFocusWithin
        || border.ContextFlyout?.IsOpen == true
        || _interactionPointer?.Captured is Visual captured
            && (ReferenceEquals(captured, this) || this.IsVisualAncestorOf(captured));

    public ElementView()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            _interactionPointer = e.Pointer;
            if (DataContext is ElementViewModel viewModel && e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
                _pointerPosition = e.GetPosition(this).X.PixelToTime(viewModel.Timeline.Options.Value.Scale);
        }, RoutingStrategies.Tunnel, true);
        LostFocus += (_, _) => _timeline?.InvalidateElementViewport();

        var cm = AppHelper.GetContextCommandManager?.Invoke();
        cm?.Attach(this, TimelineTabExtension.Instance);
        (border.ContextFlyout as FAMenuFlyout)!.Opening += OnContextFlyoutOpening;
        textBox.LostFocus += OnTextBoxLostFocus;
        textBox.KeyDown += OnTextBoxKeyDown;
        foreach (Border handle in (ReadOnlySpan<Border>)[enterTransitionHandle, exitTransitionHandle])
        {
            handle.AddHandler(PointerPressedEvent, OnTransitionHandlePressed);
            handle.AddHandler(PointerMovedEvent, OnTransitionHandleMoved);
            handle.AddHandler(PointerReleasedEvent, OnTransitionHandleReleased);
            handle.AddHandler(PointerCaptureLostEvent, OnTransitionHandleCaptureLost);
        }
        InitializeMarkerStrip();
        InitializeFolding();
        InitializeName();
        this.SubscribeDataContextChange<ElementViewModel>(OnDataContextAttached, OnDataContextDetached);
    }

    private ElementViewModel ViewModel => (ElementViewModel)DataContext!;

    // Keeps the view realized while it is scrolled away, until the scope is disposed.
    private IDisposable KeepRealizedScope()
    {
        _keepRealized++;
        return Disposable.Create(() =>
        {
            _keepRealized--;
            _timeline?.InvalidateElementViewport();
        });
    }

    // A flyout the view has just shown is anchored to it, so the view stays realized until the flyout closes.
    private void KeepRealizedWhileOpen(FlyoutBase flyout)
    {
        if (!flyout.IsOpen) return;

        IDisposable scope = KeepRealizedScope();
        flyout.Closed += OnClosed;

        void OnClosed(object? sender, EventArgs e)
        {
            flyout.Closed -= OnClosed;
            scope.Dispose();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.LeftCtrl)
        {
            _resizeBehavior?.OnLeftCtrlPressed(e);
        }
    }

    // The object of the element that shows or plays another scene.
    private static EngineObject? FindPlacement(ElementViewModel viewModel)
        => viewModel.Model.Objects.FirstOrDefault(content => PlacedScene.CanOpen(viewModel.Timeline.EditorContext, content));

    private void OpenScene_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel && FindPlacement(viewModel) is { } placement)
            PlacedScene.Open(viewModel.Timeline.EditorContext, placement);
    }

    // The menu lists only what can be done with the element.
    private void OnContextFlyoutOpening(object? sender, EventArgs e)
    {
        if (DataContext is not ElementViewModel viewModel) return;

        TimelineTabViewModel timeline = viewModel.Timeline;
        Element model = viewModel.Model;
        bool editable = viewModel.IsEditable.Value;
        bool several = IsAmongSeveralSelected(viewModel);
        // A locked element alone does not offer what would act only on the elements linked with it.
        bool actsOnSelection = editable || several;

        openScene.IsVisible = !several && FindPlacement(viewModel) is not null;
        expandScene.IsVisible = !several && timeline.CanExpandScene(model);
        closeInlines.IsVisible = editable && viewModel.HasInlines;
        split.IsVisible = editable;
        splitByCurrent.IsVisible = editable
                                   && model.Range.Contains(timeline.EditorContext.GetRequiredService<IEditorClock>().CurrentTime.Value);
        trimMenu.IsVisible = actsOnSelection && timeline.CanTrimToPlayhead(viewModel);
        freezeFrameMenu.IsVisible = timeline.CanFreezeFrame(model);
        cut.IsVisible = editable;
        paste.IsVisible = !viewModel.Scene.IsLayerLocked(model.ZIndex.Value);
        duplicate.IsVisible = actsOnSelection && timeline.CanDuplicateSelectedElements();
        // Recovery protection makes an element read-only but still lets it be removed.
        delete.IsVisible = !viewModel.IsLockedByUser.Value;

        transcribe.IsVisible = TranscriptTabViewModel.CanOpen(timeline.EditorContext, model);
        autoSplit.IsVisible = AutoSplitTabViewModel.CanOpen(viewModel.Scene, [.. viewModel.SelectionOrSelf()]);
        // It sets one tempo for the whole timeline.
        estimateBpm.IsVisible = editable && !several && BpmEstimateService.CanAnalyze(model);
        levelVolumeMenu.IsVisible = timeline.CanLevelVolume(model);
        matchColor.IsVisible = timeline.CanMatchColor(model);
        change2OriginalDuration.IsVisible = editable && viewModel.HasOriginalDuration();
        addMarker.IsVisible = editable && !several;

        // Not gated by `editable`: these act on the selection's editable members, so they
        // stay valid from a locked element's menu when other selected elements are editable.
        // The checks already filter.
        bool canUngroup = timeline.CanUngroupSelection();
        // The bar of a group alone goes into another group only by its key.
        groupSelectedElements.IsVisible = actsOnSelection && timeline.CanGroupSelection() && (several || !canUngroup);
        ungroupSelectedElements.IsVisible = canUngroup;
        linkSelectedElements.IsVisible = viewModel.CanGroupSelectedElements();
        unlinkSelectedElements.IsVisible = viewModel.CanUngroupSelectedElements();
        collectIntoScene.IsVisible = actsOnSelection && timeline.CanCollectSelection();
        var toggleLinkAction = TimelineTabExtension.GetGroupToggleAction(timeline);
        KeyGesture? toggleLinkGesture = GetCommandGestureExtension.GetKeyGesture(
            typeof(TimelineTabExtension), TimelineTabExtension.ToggleGroupCommandId);
        linkSelectedElements.InputGesture = toggleLinkAction is { IsUngroup: false } ? toggleLinkGesture : null;
        unlinkSelectedElements.InputGesture = toggleLinkAction is { IsUngroup: true } ? toggleLinkGesture : null;
        alignMenu.IsVisible = several && timeline.CanAlignSelection();
        syncSound.IsVisible = syncSoundSeparator.IsVisible = alignMenu.IsVisible && timeline.CanSyncSound();
        transitionMenu.IsVisible = editable && !several;
        PopulatePasteSettingsMenu(viewModel);
        PopulateTrackMatteMenu(viewModel, editable);
        PopulateAnimationMenu(viewModel, editable && !several);
        PopulateFollowMenu(viewModel);

        rename.IsVisible = editable && !several;
        Element[] editableTargets = viewModel.GetEditableSelectionOrSelf();
        changeColor.IsVisible = enableElement.IsVisible = editableTargets.Length > 0;
        enableElement.IsChecked = editableTargets.Length > 0 && viewModel.IsLeadShown(editableTargets);
        Element[] lockableTargets = viewModel.GetLockableSelectionOrSelf();
        lockElement.IsVisible = lockableTargets.Length > 0;
        lockElement.IsChecked = lockableTargets.Length > 0 && viewModel.LeadOf(lockableTargets).IsLocked.Value;
        showThumbnails.IsVisible = TimelineTabViewModel.HasThumbnails(model);
        showThumbnails.IsChecked = !viewModel.IsThumbnailsDisabled.Value;

        TimelineSelectionMenu.Populate(bulkSelectionMenu, timeline, _pointerPosition, model.ZIndex.Value, model);
        sendToAgent.IsVisible = AgentComposerLauncher.IsAvailable(timeline.EditorContext);
    }

    private static bool IsAmongSeveralSelected(ElementViewModel viewModel)
    {
        var selection = viewModel.Timeline.EditorContext.GetRequiredService<IEditorSelection>().SelectedElements;
        return selection.Count > 1 && selection.Contains(viewModel.Model);
    }

    private void PopulateFollowMenu(ElementViewModel viewModel)
    {
        string[] names = viewModel.Scene.GetMarkerNamesInTimeOrder();
        Element[] targets = viewModel.GetEditableSelectionOrSelf();
        // Nearest beat needs no marker, and Stop following stays available after the followed marker is deleted.
        followMenu.IsVisible = targets.Length > 0;
        followMenu.Items.Clear();
        foreach (string name in names)
        {
            followMenu.Items.Add(new FAMenuFlyoutItem
            {
                Text = name.Length == 0 ? Strings.MarkerSearch_Unnamed : name,
                Command = viewModel.FollowMarker,
                CommandParameter = name,
            });
        }

        if (names.Length > 0)
            followMenu.Items.Add(new FAMenuFlyoutSeparator());

        followMenu.Items.Add(new FAMenuFlyoutItem { Text = Strings.FollowNearestBeat, Command = viewModel.FollowNearestBeat });
        if (targets.Any(element => element.FollowMarker.Value is not null || element.FollowBeat.Value is not null))
            followMenu.Items.Add(new FAMenuFlyoutItem { Text = Strings.StopFollowing, Command = viewModel.StopFollowing });
    }

    // The list that was opened last, for tests.
    internal PasteSettingsFlyout? OpenedPasteSettings { get; private set; }

    private void PopulatePasteSettingsMenu(ElementViewModel viewModel)
    {
        TimelineTabViewModel timeline = viewModel.Timeline;
        IReadOnlyCollection<SettingKind>? last = timeline.EditorContext.GetService<CopiedElement>()?.LastKinds;
        PasteSettingsMenu.Populate(
            pasteSettingsMenu, timeline, timeline.FindPastedSettings([.. viewModel.SelectionOrSelf()]), last,
            settings =>
            {
                timeline.FlushPendingNudgeCommit();
                var flyout = new PasteSettingsFlyout(
                    settings, timeline.EditorContext.GetRequiredService<HistoryManager>(), last,
                    kinds => timeline.RememberPastedSettings(settings, kinds));
                OpenedPasteSettings = flyout;
                flyout.ShowAt(border, true);
                KeepRealizedWhileOpen(flyout);
            });
    }

    private void Align_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel && sender is Control { Tag: ElementAlignment alignment })
            viewModel.Timeline.AlignSelection(alignment);
    }

    private void SyncSound_Click(object? sender, RoutedEventArgs e) => (DataContext as ElementViewModel)?.Timeline.SyncSound();

    private async void SendToAgent_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ElementViewModel viewModel) return;

        var editor = viewModel.Timeline.EditorContext;
        Element[] elements = IsAmongSeveralSelected(viewModel)
            ? [.. editor.GetRequiredService<IEditorSelection>().SelectedElements]
            : [viewModel.Model];
        await AgentComposerLauncher.SendElementsAsync(editor, elements);
    }

    private void Transcribe_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel)
            TranscriptTabViewModel.Open(viewModel.Timeline.EditorContext, viewModel.Model);
    }

    private void AutoSplit_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel)
            AutoSplitTabViewModel.Open(viewModel.Timeline.EditorContext, [.. viewModel.SelectionOrSelf()], viewModel.Model);
    }

    private void ExpandScene_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.Timeline.ExpandScene(viewModel.Model);
    }

    private void CollectIntoScene_Click(object? sender, RoutedEventArgs e) => (DataContext as ElementViewModel)?.Timeline.CollectSelection();

    private void TrimStartToPlayhead_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.Timeline.TrimToPlayhead(viewModel, atStart: true);
    }

    private void TrimEndToPlayhead_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.Timeline.TrimToPlayhead(viewModel, atStart: false);
    }

    private void InsertFreezeFrame_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.Timeline.InsertFreezeFrame(viewModel.Model);
    }

    private void FreezeToEnd_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.Timeline.FreezeToEnd(viewModel.Model);
    }

    private void LevelVolumeToElement_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.Timeline.LevelVolume(viewModel.Model, toAverage: false);
    }

    private void LevelVolumeToAverage_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.Timeline.LevelVolume(viewModel.Model, toAverage: true);
    }

    private void OpenVolumeLevels_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.Timeline.OpenVolumeLevels(viewModel.Model, toValue: true);
    }

    private void MatchColor_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.Timeline.MatchColor(viewModel.Model);
    }

    private async void EstimateBpm_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ElementViewModel { IsEditable.Value: true } viewModel
            || !BpmEstimateService.CanAnalyze(viewModel.Model))
        {
            return;
        }

        IEditorContext editor = viewModel.Timeline.EditorContext;
        var flyout = new BpmEstimateFlyout(
            viewModel.Scene,
            viewModel.Model,
            editor.GetRequiredService<Beutl.Media.FontManager>(),
            ExtensionGuard.FindService<DecoderRegistry>(editor),
            viewModel.Timeline.Options.Value.BpmGrid,
            // The grid flyout writes the same options; it records no history, so neither does this.
            options => viewModel.Timeline.Options.Value = viewModel.Timeline.Options.Value with { BpmGrid = options });
        flyout.ShowAt(border, true);
        KeepRealizedWhileOpen(flyout);
        await flyout.AnalyzeAsync();
    }

    private void Transition_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel && sender is Control { Tag: ElementEdge edge })
            viewModel.OpenTransition(edge);
    }

    private void OnTransitionHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        ElementEdge edge = ReferenceEquals(sender, enterTransitionHandle) ? ElementEdge.Start : ElementEdge.End;
        if (DataContext is not ElementViewModel { IsEditable.Value: true } viewModel
            || viewModel.Timeline.IsRazorMode.Value
            || TimelineHelper.IsTouchOrPen(e)
            || viewModel.GetOwnTransitionDuration(edge) is not { } duration
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _draggingTransitionEdge = edge;
        _transitionDragStartX = e.GetPosition(border).X;
        _transitionDragStartDuration = duration;
        e.Pointer.Capture((IInputElement?)sender);
        e.Handled = true;
    }

    private void OnTransitionHandleMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingTransitionEdge is not { } edge || DataContext is not ElementViewModel viewModel) return;

        viewModel.PreviewTransitionDuration(edge, GetDraggedTransitionDuration(viewModel, edge, e));
        e.Handled = true;
    }

    private void OnTransitionHandleReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingTransitionEdge is not { } edge || DataContext is not ElementViewModel viewModel) return;

        _draggingTransitionEdge = null;
        MediaTime duration = GetDraggedTransitionDuration(viewModel, edge, e);
        e.Pointer.Capture(null);
        viewModel.CommitTransitionDuration(edge, duration);
        e.Handled = true;
    }

    private void OnTransitionHandleCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_draggingTransitionEdge is not { } edge) return;

        _draggingTransitionEdge = null;
        (DataContext as ElementViewModel)?.PreviewTransitionDuration(edge, null);
    }

    // The side grows by however far the pointer has moved since the press, away from its edge, snapped to
    // frames and kept within the element. A press without a drag keeps the duration as it is, even when it
    // is not a whole number of frames.
    private MediaTime GetDraggedTransitionDuration(ElementViewModel viewModel, ElementEdge edge, PointerEventArgs e)
    {
        double delta = e.GetPosition(border).X - _transitionDragStartX;
        if (delta == 0) return _transitionDragStartDuration;

        float scale = viewModel.Timeline.Options.Value.Scale;
        Rational rate = viewModel.Scene.GetFrameRate();
        if (edge == ElementEdge.End) delta = -delta;

        MediaTime duration = (_transitionDragStartDuration + delta.PixelToTime(scale)).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        if (duration < MediaTime.Zero) duration = MediaTime.Zero;
        if (duration > viewModel.Model.Length.Value) duration = viewModel.Model.Length.Value;
        return duration;
    }

    // A double-click on a transition part edits it; one on an edge another element meets adds the default
    // transition there, or edits the one already there. Returns whether the click was taken.
    internal bool HandleTransitionDoubleClick(PointerPressedEventArgs e)
    {
        if (DataContext is not ElementViewModel viewModel) return false;

        if (IsWithin(e, enterTransitionPart))
        {
            viewModel.EditTransition(ElementEdge.Start);
            return true;
        }

        if (IsWithin(e, exitTransitionPart))
        {
            viewModel.EditTransition(ElementEdge.End);
            return true;
        }

        double x = e.GetPosition(border).X;
        ElementEdge? edge = x < BoundaryHitWidth ? ElementEdge.Start
            : x > border.Bounds.Width - BoundaryHitWidth ? ElementEdge.End
            : null;
        if (edge is not { } boundaryEdge || !viewModel.HasTransitionPartner(boundaryEdge)) return false;

        if (viewModel.GetTransitionType(boundaryEdge) != null)
            viewModel.EditTransition(boundaryEdge);
        else
            viewModel.ApplyTransition(boundaryEdge, typeof(CrossDissolveTransition));
        return true;
    }

    private static bool IsWithin(RoutedEventArgs e, Visual part)
    {
        return part.IsVisible
               && e.Source is Visual source
               && (source == part || part.IsVisualAncestorOf(source));
    }

    private void LockElement_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.ToggleLocked();
    }

    private void OnDataContextDetached(ElementViewModel obj)
    {
        _timeline?.ClearDragReadout(this);
        nameHost.ShowsWholeName = false;
        obj.AnimationRequested = (_, _) => Task.CompletedTask;
        obj.RenameRequested = () => { };
        obj.GetClickedTime = null;

        obj.GetMissingThumbnailIndices = null;
        obj.GetMissingWaveformIndices = null;
        obj.GetVisibleThumbnailRange = null;
        obj.GetVisibleWaveformRange = null;
        obj.GetVisibleThumbnailRangeForLayout = null;
        obj.GetVisibleWaveformRangeForLayout = null;
        obj.GetMediaViewportWidth = null;
        thumbnailStrip.VisibleRangeChanged -= obj.OnVisibleRangeChanged;
        waveformControl.VisibleRangeChanged -= obj.OnWaveformVisibleRangeChanged;

        obj.ThumbnailBatchReady -= thumbnailStrip.SetThumbnails;
        obj.ThumbnailsClear -= OnThumbnailsClear;
        obj.MediaPreviewClear -= OnMediaPreviewClear;
        obj.MediaPreviewCommitted -= OnMediaPreviewCommitted;
        obj.WaveformBatchReady -= waveformControl.SetChunkBatch;
        obj.WaveformClear -= OnWaveformClear;

        obj.SetTimelineViewAttached(false);
        thumbnailStrip.ClearThumbnails();
        waveformControl.ClearChunks();
        _interactionPointer = null;

        _disposables.Clear();
    }

    private void OnDataContextAttached(ElementViewModel obj)
    {
        _pointerPosition = obj.Model.Start.Value;
        obj.InitializeViewState();
        obj.AnimationRequested = async (args, token) =>
        {
            using (KeepRealizedScope())
            {
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var animation1 = TimelineSettleAnimation.Create(
                        this,
                        [new Setter(MarginProperty, border.Margin), new Setter(WidthProperty, border.Width)],
                        [new Setter(MarginProperty, args.BorderMargin), new Setter(WidthProperty, args.Width)]);
                    var animation2 = TimelineSettleAnimation.Create(
                        this,
                        [new Setter(MarginProperty, obj.Margin.Value)],
                        [new Setter(MarginProperty, args.Margin)]);

                    Task task1 = animation1.RunAsync(border, token);
                    Task task2 = animation2.RunAsync(this, token);
                    await Task.WhenAll(task1, task2);
                });
            }
        };
        obj.RenameRequested = () => Rename_Click(null, null!);
        obj.GetClickedTime = () => _pointerPosition;

        obj.GetMissingThumbnailIndices = thumbnailStrip.GetMissingIndices;
        obj.GetMissingWaveformIndices = waveformControl.GetMissingIndices;
        obj.GetVisibleThumbnailRange = thumbnailStrip.GetVisibleRange;
        obj.GetVisibleWaveformRange = waveformControl.GetVisibleRange;
        obj.GetVisibleThumbnailRangeForLayout = thumbnailStrip.GetVisibleRange;
        obj.GetVisibleWaveformRangeForLayout = waveformControl.GetVisibleRange;
        obj.GetMediaViewportWidth = () => mediaClip.Bounds.Width;
        thumbnailStrip.VisibleRangeChanged += obj.OnVisibleRangeChanged;
        waveformControl.VisibleRangeChanged += obj.OnWaveformVisibleRangeChanged;

        obj.IsSelected
            .ObserveOnUIDispatcher()
            .Subscribe(v =>
            {
                ZIndex = v ? 5 : 0;
                if (!v) _timeline?.InvalidateElementViewport();
            })
            .DisposeWith(_disposables);

        obj.Clippings.CombineLatest(obj.Model.Length.GetObservable(), obj.Model.Name.GetObservable())
            .Subscribe(clipped => clippingMarks.Show(clipped.First, clipped.Second, clipped.Third))
            .DisposeWith(_disposables);

        obj.ThumbnailBatchReady += thumbnailStrip.SetThumbnails;
        obj.ThumbnailsClear += OnThumbnailsClear;
        obj.MediaPreviewClear += OnMediaPreviewClear;
        obj.MediaPreviewCommitted += OnMediaPreviewCommitted;
        obj.WaveformBatchReady += waveformControl.SetChunkBatch;
        obj.WaveformClear += OnWaveformClear;
        obj.SetTimelineViewAttached(true);
    }

    private void OnThumbnailsClear()
    {
        thumbnailStrip.ClearThumbnails();
    }

    private void OnMediaPreviewClear()
    {
        thumbnailStrip.ClearPreview();
        waveformControl.ClearPreview();
    }

    private void OnMediaPreviewCommitted()
    {
        thumbnailStrip.CommitPreview();
        waveformControl.CommitPreview();
    }

    private void OnWaveformClear()
    {
        waveformControl.ClearChunks();
    }

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        _timeline = this.FindLogicalAncestorOfType<TimelineTabView>();
        FollowScrolling(_timeline?.ContentScroll);

        BehaviorCollection behaviors = Interaction.GetBehaviors(this);
        behaviors.Clear();
        behaviors.Add(new _SelectBehavior());
        behaviors.Add(_resizeBehavior = new _ResizeBehavior());
        behaviors.Add(new _MoveBehavior());
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromLogicalTree(e);
        _timeline?.ClearDragReadout(this);
        FollowScrolling(null);
        _timeline = null;
        BehaviorCollection behaviors = Interaction.GetBehaviors(this);
        behaviors.Clear();
        _resizeBehavior = null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point point = e.GetPosition(this);
        float scale = ViewModel.Timeline.Options.Value.Scale;
        _pointerPosition = point.X.PixelToTime(scale);
        UpdateHoveredName(e);
    }

    private void ShowThumbnails_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel)
            viewModel.IsThumbnailsDisabled.Value = !viewModel.IsThumbnailsDisabled.Value;
    }

    private void EnableElementClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel viewModel) viewModel.ToggleEnabled();
    }

    private void OnTextBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        namePlate.IsVisible = true;
        textBox.IsVisible = false;
    }

    // Leaving the box saves the name, so Escape puts the old one back first.
    private void OnTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is not ElementViewModel viewModel) return;

        textBox.SetCurrentValue(TextBox.TextProperty, viewModel.Name.Value);
        Focus();
        e.Handled = true;
    }

    private void Duplicate_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ElementViewModel viewModel) return;
        viewModel.Timeline.FlushPendingNudgeCommit();
        viewModel.Timeline.DuplicateSelectedElementsAtClick();
    }

    private void Rename_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ElementViewModel { IsEditable.Value: true }) return;

        BeginRename();
    }

    private void BeginRename()
    {
        namePlate.IsVisible = false;
        textBox.IsVisible = true;
        textBox.SelectAll();
        textBox.Focus();
    }

    private void GroupSelection_Click(object? sender, RoutedEventArgs e)
        => (DataContext as ElementViewModel)?.Timeline.GroupSelection();

    private void UngroupSelection_Click(object? sender, RoutedEventArgs e)
        => (DataContext as ElementViewModel)?.Timeline.UngroupSelection();

    private void SaveAsTemplate_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ElementViewModel viewModel) return;

        // The clips Copy takes: the selection, each clip with its group.
        var templates = viewModel.Timeline.EditorContext.GetRequiredService<ObjectTemplateService>();
        KeepRealizedWhileOpen(TemplateSaving.ShowSaveFlyout(viewModel.Timeline.EditorContext.GetRequiredService<INotificationService>(),
            templates, viewModel.Timeline.EditorContext.GetService<Media.FontManager>(), this,
            ElementTemplateResolver.CreateTemplateContent(viewModel.Scene, viewModel.GetGroupOrSelectedModelsOrSelf()),
            TimelineTabExtension.GetDefaultTemplateName(viewModel.Model, templates),
            showAtPointer: true));
    }

    private void ChangeColor_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ElementViewModel viewModel
            || viewModel.GetEditableSelectionOrSelf() is not { Length: > 0 } targets)
        {
            return;
        }

        s_colorPickerFlyout ??= new SimpleColorPickerFlyout();
        // The picker stays open while another clip is chosen; closing it first lets its clip let go of it before
        // this one takes it.
        if (s_colorPickerFlyout.IsOpen)
        {
            s_colorPickerFlyout.Hide();
        }

        s_colorPickerFlyout.ColorPicker.IsAlphaEnabled = false;
        s_colorPickerFlyout.ColorPicker.Color = viewModel.GetAccentColor(targets);
        s_colorPickerFlyout.Placement = PlacementMode.Top;

        _colorTargets = targets;
        s_colorPickerFlyout.Confirmed += OnColorPickerFlyoutConfirmed;
        s_colorPickerFlyout.Closed += OnColorPickerFlyoutClosed;

        s_colorPickerFlyout.ShowAt(border);
        KeepRealizedWhileOpen(s_colorPickerFlyout);
    }

    private void OnColorPickerFlyoutClosed(object? sender, EventArgs e)
    {
        s_colorPickerFlyout!.Confirmed -= OnColorPickerFlyoutConfirmed;
        s_colorPickerFlyout.Closed -= OnColorPickerFlyoutClosed;
        _colorTargets = [];
    }

    private void OnColorPickerFlyoutConfirmed(DraggablePickerFlyout<SimpleColorPicker> sender, EventArgs args)
    {
        if (DataContext is ElementViewModel viewModel)
            viewModel.SetAccentColor(_colorTargets, sender.ColorPicker.Color);
    }

    // The clips moving along with this one leave where they are, so their edges do not count.
    private SnapResult SnapTime(
        MediaTime time, float scale, bool disabled, IEnumerable<ElementViewModel>? moving = null)
        => ViewModel.Timeline.SnapTime(time, scale, disabled, ViewModel.Model, moving);

    // The delta of a slip, roll or slide drag, from the press point to the snapped current time, rounded to a frame. The
    // press point snaps with the same function, so a click that does not move near a cut resolves to zero.
    private MediaTime GetSnappedDragDelta(double pressX, MediaTime current, float scale, bool alt, Rational rate)
        => (current - SnapTime(pressX.PixelToTime(scale), scale, alt).Time).RoundToFrame(rate, MidpointRounding.AwayFromZero);

    // Publish only the final preview, after any trim constraints have been applied.
    // Intermediate calculations and commit/undo must not produce feedback.
    private void UpdateSnapFeedback(MediaTime? target, float scale, ulong timestamp)
        => _snapFeedback.Update(ViewModel.Timeline, this, target, scale, timestamp);

    private void ClearDragFeedback()
    {
        _timeline?.ClearDragReadout(this);
        if (DataContext is not ElementViewModel viewModel) return;

        viewModel.Timeline.SetEditPointStopped(false);
        _snapFeedback.Clear(viewModel.Timeline);
    }

    private string FormatDragTime(MediaTime time) => ViewModel.Timeline.FormatTime(time);

    private void ShowDragReadout(PointerEventArgs e, MediaTime delta, string details, bool isStopped = false)
    {
        string change = delta < MediaTime.Zero ? "-" + FormatDragTime(-delta) : FormatDragTime(delta);
        if (delta > MediaTime.Zero) change = "+" + change;
        _timeline?.ShowDragReadout(this, e, change, details, isStopped);
    }

    // The pressed clip's group or selection and the clip itself. Locked members stay: the Roll/Slide check needs
    // them, and the slip service drops them itself.
    private static Element[] CollectTrimMembers(ElementViewModel viewModel)
    {
        var members = viewModel.GetLinkedOrSelectedModels().ToList();
        if (!members.Contains(viewModel.Model))
        {
            members.Add(viewModel.Model);
        }

        return [.. members];
    }
}
