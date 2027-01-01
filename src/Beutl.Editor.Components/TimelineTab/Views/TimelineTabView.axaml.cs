using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using MouseFlags = Beutl.Editor.Components.Helpers.TimelineHelper.MouseFlags;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView : UserControl
{
    internal MouseFlags _mouseFlag = MouseFlags.Free;
    internal MediaTime _pointerFrame;
    private readonly TimelineRulerDrag _rulerDrag;
    private SceneMarker? _pressedMarker;
    private Point _markerPressPosition;
    private double _markerGrabOffset;
    private DragSession? _markerDrag;
    private const double MarkerDragThreshold = 4d;
    private static readonly MediaTime s_defaultElementLength = MediaTime.FromSeconds(5);
    private readonly ILogger _logger = Log.CreateLogger<TimelineTabView>();
    private readonly CompositeDisposable _disposables = [];
    private readonly Func<PointerWheelEventArgs, bool> _usesGestureAxes;
    private CancellationTokenSource? _scrollCts;
    private Task _scrollTask = Task.CompletedTask;
    private ElementView? _dragReadoutOwner;

    public TimelineTabView()
        : this(NativeScrollInput.UsesGestureAxes)
    {
    }

    internal TimelineTabView(Func<PointerWheelEventArgs, bool> usesGestureAxes,
        Func<TopLevel, IDisposable?>? attachNativeInput = null)
    {
        _usesGestureAxes = usesGestureAxes;
        NativeScrollInput.AttachWhileShown(this, attachNativeInput);
        _rulerDrag = new TimelineRulerDrag(() => _mouseFlag = MouseFlags.Free);
        _editPointReadout.Tick += (_, _) => EndEditPointReadout();
        InitializeComponent();
        // The way to a mark leads through the overview, which has the marks as well.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.Source != Overview) AgentMarks?.DismissFinished();
            EndTurnPlayback(e);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        InitializeOverview();
        TimelineEditingModeMenu.Populate(EditingModeMenu);
        ShowToolTip(RazorModeButton, Strings.RazorTool, Strings.RazorTool_Description, "timeline.toggleRazorMode");
        ShowToolTip(SlipModeButton, Strings.SlipTool, Strings.SlipTool_Description, "timeline.toggleSlipMode");
        ShowToolTip(RollModeButton, Strings.RollTool, Strings.RollTool_Description, "timeline.toggleRollMode");
        ShowToolTip(SlideModeButton, Strings.SlideTool, Strings.SlideTool_Description, "timeline.toggleSlideMode");
        ShowToolTip(RippleButton, Strings.RippleEdit, Strings.RippleEdit_Description, "timeline.toggleRippleMode");
        ShowToolTip(SnapButton, Strings.TimelineSnap, Strings.TimelineSnap_Description, commandId: null);

        gridSplitter.DragDelta += GridSplitter_DragDelta;
        gridSplitter.DragCompleted += (_, _) =>
        {
            if (ViewModel is { } vm)
                vm.HeaderWidth.Value = grid.ColumnDefinitions[0].ActualWidth;
        };
        // Keep the six editing controls available at their original width. The search button needs more room,
        // but the ruler context menu still opens search when the button is hidden.
        PaneScroll.GetObservable(BoundsProperty)
            .Subscribe(bounds =>
            {
                ToolBar.IsVisible = bounds.Width >= ToolBarMinWidth;
                SearchMarkersButton.IsVisible = bounds.Width >= SearchMarkersMinHeaderWidth;
            });

        RulerBar.AddHandler(PointerWheelChangedEvent, ContentScroll_PointerWheelChanged, RoutingStrategies.Tunnel);
        ContentScroll.AddHandler(PointerWheelChangedEvent, ContentScroll_PointerWheelChanged, RoutingStrategies.Tunnel);
        RulerBar.AddHandler(PointerTouchPadGestureMagnifyEvent, OnTimelineMagnify);
        ContentScroll.AddHandler(PointerTouchPadGestureMagnifyEvent, OnTimelineMagnify);
        MacOSEvents.AddSmartMagnifyHandler(RulerBar, OnSmartMagnify);
        MacOSEvents.AddSmartMagnifyHandler(ContentScroll, OnSmartMagnify);
        ContentScroll.GestureRecognizers.Add(new PinchGestureRecognizer());
        RulerBar.GestureRecognizers.Add(new PinchGestureRecognizer());
        ContentScroll.AddHandler(PinchEvent, ContentScroll_Pinch);
        RulerBar.AddHandler(PinchEvent, RulerBar_Pinch);
        ContentScroll.AddHandler(PinchEndedEvent, OnPinchEnded);
        RulerBar.AddHandler(PinchEndedEvent, OnPinchEnded);
        ContentScroll.ScrollChanged += ContentScroll_ScrollChanged;
        TimelinePanel.AddHandler(PointerReleasedEvent, (_, _) => InvalidateElementViewport(), RoutingStrategies.Tunnel, true);
        TimelinePanel.AddHandler(PointerCaptureLostEvent, (_, _) => InvalidateElementViewport(), RoutingStrategies.Bubble, true);
        // The range gesture captures the pointer to the panel, and capture loss routes directly.
        TimelinePanel.AddHandler(PointerCaptureLostEvent, RangeSelectionCaptureLost, RoutingStrategies.Direct, true);
        TimelinePanel.AddHandler(PointerMovedEvent, OnElementPointerMoved, RoutingStrategies.Tunnel, true);
        TimelinePanel.PointerExited += OnElementPointerExited;
        TrackPointerDrag();

        TimelinePanel.AddHandler(DragDrop.DragOverEvent, TimelinePanel_DragOver);
        TimelinePanel.AddHandler(DragDrop.DropEvent, TimelinePanel_Drop);
        TimelinePanel.AddHandler(DragDrop.DragLeaveEvent, (_, _) => HideDropTargets());
        DragDrop.SetAllowDrop(TimelinePanel, true);

        this.SubscribeDataContextChange<TimelineTabViewModel>(OnDataContextAttached, OnDataContextDetached);

        if (Scale.ContextFlyout is FAMenuFlyout scaleFlyout)
        {
            // The command is one of the editor, whose key can be changed while the timeline is open.
            scaleFlyout.Opening += (_, _) => RenderAndPlayItem.InputGesture = ViewModel?.EditorContext.Extension.GetType() is { } editor
                ? GetCommandGestureExtension.GetKeyGesture(editor, "editor.renderAndPlay")
                : null;
            scaleFlyout.Closed += (_, _) => ReleaseCachedFrames();
        }

        if (TimelinePanel.ContextFlyout is FAMenuFlyout contextFlyout)
        {
            contextFlyout.Opening += (_, _) =>
            {
                PopulateAddElementSubMenu();
                PopulateAddFromTemplateSubMenu();
                if (ViewModel is { } timeline)
                {
                    TimelineSelectionMenu.Populate(BulkSelectionMenu, timeline,
                        timeline.ClickedPosition.X.PixelToTime(timeline.Options.Value.Scale),
                        timeline.CalculateClickedLayer());
                }
            };
        }
    }

    private void OnSmartMagnify(object? sender, PointerEventArgs e)
    {
        ViewModel?.FitAll.Execute();
        e.Handled = true;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearDragReadout();
        ResetPinchScale();
        base.OnDetachedFromVisualTree(e);
    }

    internal void ShowDragReadout(ElementView owner, PointerEventArgs e, string change, string details, bool isStopped = false)
    {
        _editPointReadout.Stop();
        _dragReadoutOwner = owner;
        // Keep the anchor in viewport coordinates so scrolling leaves it under the pointer.
        Point position = e.GetPosition(TimelinePanel) - ContentScroll.Offset;
        overlay.SetDragReadout((position, change, details), isStopped);
    }

    internal void ClearDragReadout(ElementView? owner = null)
    {
        if (owner != null && _dragReadoutOwner != owner) return;

        _dragReadoutOwner = null;
        _editPointReadout.Stop();
        overlay.SetDragReadout(null);
    }

    // Beside the bar of the group that the drag would change.
    private void ShowGroupChange(GroupChangeHint? change)
    {
        if (change is null || ViewModel?.FindViewModelFor(change.Group) is not { } group)
        {
            overlay.SetDragHint(null);
            return;
        }

        const double Gap = 10;
        overlay.SetDragHint((
            new Point(group.BorderMargin.Value.Left + group.Width.Value + Gap, group.Margin.Value.Top + 1), change.Text));
    }

    internal (double Offset, double Width)? ReadVisibleViewport(TimelineTabViewModel model)
    {
        if (!ReferenceEquals(ViewModel, model) || !this.IsAttachedToVisualTree() || !IsEffectivelyVisible
            || !ContentScroll.IsEffectivelyVisible || ContentScroll.Viewport.Width is not (> 0 and < double.PositiveInfinity)
            || !double.IsFinite(ContentScroll.Offset.X))
        {
            return null;
        }

        return (ContentScroll.Offset.X, ContentScroll.Viewport.Width);
    }

    private void OnDataContextDetached(TimelineTabViewModel obj)
    {
        if (obj.ViewportView?.TryGetTarget(out TimelineTabView? view) == true && ReferenceEquals(view, this))
            obj.ViewportView = null;
        ClearDragReadout();
        if (_mouseFlag == MouseFlags.RangeSelectionPressed)
        {
            // End the gesture on the view model that is leaving, as a release would.
            EndRangeSelection();
        }
        else
        {
            _rangeSelectionBase = null;
            overlay.SelectionRange = default;
        }
        Scale.SetFrameSelection(null);
        Overview.Detach();
        ViewModel = null;
        ClearElementViewport();
        _recycledElementViews.Clear();
        int contentStart = TimelinePanel.Children.IndexOf(overlay) + 1;
        TimelinePanel.Children.RemoveRange(contentStart, TimelinePanel.Children.Count - contentStart);

        _disposables.Clear();
    }

    private void OnDataContextAttached(TimelineTabViewModel vm)
    {
        ViewModel = vm;
        if (vm.EditorContext is Beutl.Editor.Services.IReadOnlyEditorContext) MakeReadOnly(vm);
        vm.ViewportView = new(this);
        AttachOverview(vm);
        vm.FrameSelection.Subscribe(Scale.SetFrameSelection).DisposeWith(_disposables);
        SubscribeNoteRanges(vm);
        SubscribeTurnPlayback(vm);
        SubscribeCachedFrames(vm);
        SubscribeClipping(vm);
        SubscribeNarration(vm);
        // The saved width can arrive after the view attaches, when the tab's state is read.
        vm.HeaderWidth
            .Subscribe(_ => ApplyHeaderWidth())
            .DisposeWith(_disposables);
        grid.GetObservable(BoundsProperty)
            .Subscribe(_ => ApplyHeaderWidth())
            .DisposeWith(_disposables);
        ContentScroll.GetObservable(ScrollViewer.ViewportProperty)
            .Subscribe(viewport => vm.ViewportWidth.Value = viewport.Width)
            .DisposeWith(_disposables);
        PopulateAddElementSubMenu();

        TimelinePanel.Children.AddRange(vm.Inlines.Select(e => new InlineAnimationLayer { DataContext = e }));

        foreach (ElementViewModel element in vm.RealizedElements)
        {
            AddElement(element);
        }

        // A clip with no view model does not report that the view can now show it. One with a view model reports
        // through its ViewportElement, and an edit inside a clip moves none.
        void OnSceneEdited(object? sender, EventArgs e)
        {
            if (sender is Scene or TimelineLayer || (sender is Element element && vm.FindViewModelFor(element) is null))
                InvalidateElementViewport();
        }

        vm.ElementRealized += AddElement;
        vm.ElementReleased += RemoveElement;
        vm.FlowInputWarningsInvalidated += InvalidateElementViewport;
        vm.Scene.Edited += OnSceneEdited;
        Disposable.Create(() =>
            {
                vm.ElementRealized -= AddElement;
                vm.ElementReleased -= RemoveElement;
                vm.FlowInputWarningsInvalidated -= InvalidateElementViewport;
                vm.Scene.Edited -= OnSceneEdited;
            })
            .DisposeWith(_disposables);
        // A clip painted from its element has nothing else to report a new color or lock through.
        vm.EditorContext.GetService<HistoryManager>()?.StateChanged
            .Subscribe(_ =>
            {
                if (_showsUnrealizedClips) InvalidateElementViewport();
            })
            .DisposeWith(_disposables);
        vm.GroupChange.Subscribe(ShowGroupChange).DisposeWith(_disposables);
        ShowEditPointMoves(vm);
        vm.RunFoldMotion = move =>
        {
            if (UiMotion.IsReduced(this)) move(1);
            else UiMotion.Run(TimelinePanel, UiMotion.Normal, move);
        };
        Disposable.Create(() =>
            {
                UiMotion.Cancel(TimelinePanel);
                vm.RunFoldMotion = null;
                vm.EndFoldMotion();
            })
            .DisposeWith(_disposables);
        vm.Scale.Subscribe(_ => InvalidateElementViewport()).DisposeWith(_disposables);
        vm.LayerHeightChanged.Subscribe(_ => InvalidateElementViewport()).DisposeWith(_disposables);
        AgentMarks?.Marks.Skip(1).Where(_ => _showsUnrealizedClips).Subscribe(_ => InvalidateElementViewport()).DisposeWith(_disposables);
        vm.ShowsThumbnailsByDefault.Skip(1).Subscribe(_ => InvalidateElementViewport()).DisposeWith(_disposables);

        vm.Inlines.TrackCollectionChanged(
                OnAddedInline,
                OnRemovedInline,
                () => { })
            .DisposeWith(_disposables);

        ViewModel.ScrollTo.Subscribe(v => _scrollTask = ScrollTimelinePosition(v.Range, v.ZIndex))
            .DisposeWith(_disposables);
        // A fit asked for while no view showed the timeline arrives here as soon as this view attaches.
        ViewModel.PendingFit.Subscribe(fit =>
            {
                if (fit is { } v) _scrollTask = ZoomTimelineTo(vm, v.Range, v.ZIndex);
            })
            .DisposeWith(_disposables);

        // Scrolling realizes distant clips. Wait for it before looking up the target's control.
        ViewModel.HighlightElement
            .Subscribe(async element =>
            {
                Task scrolling = _scrollTask;
                await scrolling;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ViewModel != vm || _scrollTask != scrolling) return;
                    UpdateElementViewport();
                    if (FindElementView(vm.Folding.GetShown(element)) is { } view) EditFlash.Run(view.border);
                }, DispatcherPriority.Background);
            })
            .DisposeWith(_disposables);
        // A span flashes once the scroll has stopped, so the pulse plays where the span ends up.
        ViewModel.HighlightRange
            .Subscribe(async span =>
            {
                Task scrolling = _scrollTask;
                await scrolling;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ViewModel != vm || _scrollTask != scrolling) return;
                    FlashSpan(vm, span.Range, span.Layer);
                }, DispatcherPriority.Background);
            })
            .DisposeWith(_disposables);

        vm.PendingLocate.CombineLatest(ContentScroll.GetObservable(ScrollViewer.ViewportProperty))
            .Subscribe(_ => TryScrollToPendingLocation(vm))
            .DisposeWith(_disposables);

        vm.CurrentTime
            .ObserveOnUIDispatcher()
            .Subscribe(OnCurrentTimeChangedForAutoScroll)
            .DisposeWith(_disposables);

        vm.IsRazorMode
            .ObserveOnUIDispatcher()
            .Subscribe(isRazor =>
            {
                Cursor cursor = isRazor ? Cursors.Cross : Cursors.Arrow;
                TimelinePanel.Cursor = cursor;
            })
            .DisposeWith(_disposables);
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (ViewModel == null)
        {
            _logger.LogWarning("Timeline loaded without ViewModel.");
            return;
        }

        TimelineTabViewModel viewModel = ViewModel;
        viewModel.Options.Subscribe(options =>
            {
                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ViewModel == viewModel) ApplyScrollOffset(options.Offset);
                }, DispatcherPriority.MaxValue);
            })
            .DisposeWith(_disposables);

        InvalidateElementViewport();
        TryScrollToPendingLocation(viewModel);
    }

    private void TryScrollToPendingLocation(TimelineTabViewModel viewModel)
    {
        if (ViewModel != viewModel || !IsEffectivelyVisible || ContentScroll.Viewport.Width <= 0
            || viewModel.PendingLocate.Value is not { } location)
            return;

        viewModel.PendingLocate.Value = null;
        int layer = location.ZIndex ?? viewModel.ToLayerNumber(ContentScroll.Offset.Y);
        viewModel.ScrollTo.Execute((location.Range, layer));
        if (location.Element is { } element && viewModel.Scene.Children.Contains(element))
            viewModel.HighlightElement.Execute(element);
        else if (location.FlashRange && location.ZIndex is { } layerNumber)
            viewModel.HighlightRange.Execute((location.Range, layerNumber));
    }

    // A span whose element is gone has no clip to outline, so a stand-in of the clip's size takes the flash.
    private void FlashSpan(TimelineTabViewModel viewModel, Beutl.Media.TimeRange range, int layer)
    {
        float scale = viewModel.Options.Value.Scale;
        layer = viewModel.Folding.GetShownRow(layer);
        var target = new Border
        {
            IsHitTestVisible = false,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(range.Start.TimeToPixel(scale), viewModel.CalculateLayerTop(layer), 0, 0),
            Width = Math.Max(0, range.Duration.TimeToPixel(scale)),
            Height = viewModel.LayerRowHeight.Value,
        };
        TimelinePanel.Children.Add(target);
        EditFlash.Run(target);
        // The outline fades out after 1.6 s, so the stand-in can go once it has.
        DispatcherTimer.RunOnce(() => TimelinePanel.Children.Remove(target), TimeSpan.FromSeconds(1.8));
    }

    internal TimelineTabViewModel? ViewModel { get; private set; }

    // The layer headers shrink down to the 14 px reorder handle; LayerHeader drops the rest by width.
    internal const double HeaderMinWidth = 14;
    internal const double ToolBarMinWidth = 200;
    private const double SearchMarkersMinHeaderWidth = 236;
    // What a saved header width leaves for the splitter and the timeline when the tab is narrower than it was.
    internal const double TimelineMinWidth = 100;

    // Shows the saved width, narrowed to leave the timeline on screen; the saved value itself stays.
    private void ApplyHeaderWidth()
    {
        if (ViewModel is not { } vm) return;

        double width = Math.Max(vm.HeaderWidth.Value, HeaderMinWidth);
        if (grid.Bounds.Width > 0)
            width = Math.Min(width, Math.Max(grid.Bounds.Width - TimelineMinWidth, HeaderMinWidth));

        ColumnDefinition def = grid.ColumnDefinitions[0];
        // A drag that ended in the 390 px snap leaves its Min and Max behind, which would outweigh the width here.
        def.MinWidth = HeaderMinWidth;
        def.MaxWidth = double.PositiveInfinity;
        if (def.Width.Value != width || !def.Width.IsAbsolute)
            def.Width = new GridLength(width);
    }

    private void GridSplitter_DragDelta(object? sender, VectorEventArgs e)
    {
        ColumnDefinition def = grid.ColumnDefinitions[0];
        double last = def.ActualWidth + e.Vector.X;

        if (last is < 395 and > 385)
        {
            def.MaxWidth = 390;
            def.MinWidth = 390;
        }
        else
        {
            def.MaxWidth = double.PositiveInfinity;
            def.MinWidth = HeaderMinWidth;
        }
    }

    // The name with its key, written as the tip opens because the key map can change while the view lives, and what
    // the button does under it.
    private static void ShowToolTip(Control control, string name, string description, string? commandId)
    {
        ToolTip.SetTip(control, CreateToolTip(name, description, commandId));
        ToolTip.AddToolTipOpeningHandler(control,
            (_, _) => ToolTip.SetTip(control, CreateToolTip(name, description, commandId)));
    }

    // extensionType has the command, which is that of the timeline when it is null.
    private static StackPanel CreateToolTip(string name, string description, string? commandId, Type? extensionType = null)
    {
        KeyGesture? gesture = commandId is null
            ? null
            : GetCommandGestureExtension.GetKeyGesture(extensionType ?? typeof(TimelineTabExtension), commandId);
        var descriptionBlock = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap };
        descriptionBlock.Bind(TextBlock.ForegroundProperty,
            descriptionBlock.GetResourceObservable("TextSecondaryBrush"));
        return new StackPanel
        {
            MaxWidth = 300,
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = gesture is null ? name : $"{name} ({gesture.ToString("p", null)})" },
                descriptionBlock
            }
        };
    }

    private void OnAddedInline(InlineAnimationLayerViewModel viewModel)
    {
        var view = new InlineAnimationLayer { DataContext = viewModel };

        TimelinePanel.Children.Add(view);
    }

    private void OnRemovedInline(InlineAnimationLayerViewModel viewModel)
    {
        IAnimatablePropertyAdapter prop = viewModel.Property;
        for (int i = 0; i < TimelinePanel.Children.Count; i++)
        {
            Control item = TimelinePanel.Children[i];
            if (item.DataContext is InlineAnimationLayerViewModel vm && vm.Property == prop)
            {
                TimelinePanel.Children.RemoveAt(i);
                break;
            }
        }
    }

    private ElementView? FindElementView(Element element)
    {
        if (ViewModel?.GetViewModelFor(element) is null) return null;
        ViewportElement? entry = _viewportEntries.GetValueOrDefault(element);
        if (entry is { ShowView: false }) UpdateElementViewport();
        return entry is null ? null : entry.View ?? RealizeCompactElement(entry);
    }
}
