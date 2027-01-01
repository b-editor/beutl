using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.ViewModels;
using Beutl.Editor.Components.PathEditorTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using BtlDrawable = Beutl.Graphics.Drawable;
using BtlMatrix = Beutl.Graphics.Matrix;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;
using BtlSize = Beutl.Graphics.Size;

namespace Beutl.Views;

public partial class PlayerView : UserControl
{
    // The UI waits for the render thread at most this long, so a stuck render cannot freeze input (#2873).
    internal static TimeSpan RenderThreadWait { get; set; } = TimeSpan.FromSeconds(5);
    private static readonly ILogger s_logger = Log.CreateLogger<PlayerView>();
    private readonly CompositeDisposable _disposables = [];
    private readonly CameraWheelEdit _cameraWheelEdit = new();
    private readonly ILogger _logger = Log.CreateLogger<PlayerView>();
    private IDisposable? _imageConfigSubscription;
    private IDisposable? _boundsSubscription;
    private TopLevel? _scalingTopLevel;
    internal Control image = null!;

    // An HDR preview's native view, the copy of the UI over its frame, and its frame size feeding the slot.
    internal HdrBitmapView? hdrView;
    private HdrOverlay? _hdrOverlay;
    private IDisposable? _hdrSourceSizeSubscription;

    // Only the render thread touches these, so a clear stays ordered after an overlay query that outlived its wait.
    private BtlDrawable.Resource? _transformHandleResource;
    private BtlDrawable? _transformHandleResourceTarget;

    public PlayerView()
    {
        InitializeComponent();

        zoomComboBox.ItemsSource = s_zoomOptions;

        ConfigureFrameContextMenu(framePanel);
        pathEditorView.SetToolbarHost(pathToolsHost);
        pathEditorView.PanViewport = delta =>
        {
            if (DataContext is PlayerViewModel vm)
                vm.FrameMatrix.Value *= BtlMatrix.CreateTranslation((float)delta.X, (float)delta.Y);
        };
        SetupFrameOnlyInput();
        SetupTurnPlaybackInput();
        SetupMarkerPins();
        SetupMotionPath();
        SetupSceneInputs();
        SetupAgentMarks();
        SetupSelectionBar();
        SetupTextEditing();
        framePanel.PointerPressed += OnFramePointerPressed;
        framePanel.PointerReleased += OnFramePointerReleased;
        framePanel.PointerMoved += OnFramePointerMoved;
        framePanel.PointerCaptureLost += OnFramePointerCaptureLost;
        framePanel.AddHandler(PointerWheelChangedEvent, OnFramePointerWheelChanged, RoutingStrategies.Tunnel);
        framePanel.AddHandler(PointerTouchPadGestureMagnifyEvent, OnFrameMagnify);
        MacOSEvents.AddSmartMagnifyHandler(framePanel, (_, e) =>
        {
            if (DataContext is not PlayerViewModel player) return;
            if (player.FrameMatrix.Value != BtlMatrix.Identity)
                player.RequestPreviewZoom(PreviewZoomAction.Fit);
            else if (ScreenZoom is { } zoom)
                ZoomFrameAt(player, (float)(1 / zoom), e.GetPosition(framePanel));
            e.Handled = true;
        });
        SetupPointPicking();
        SetupSubjectPicking();
        SetupColorMatch();
        SetupSubjectFraming();
        SetupCutoutBrush();

        framePanel.Focusable = true;
        framePanel.KeyDown += OnFrameKeyDown;
        framePanel.KeyUp += OnFrameKeyUp;

        framePanel.GetObservable(BoundsProperty)
            .Subscribe(_ => UpdateMaxFrameSize());

        DragDrop.SetAllowDrop(framePanel, true);
        framePanel.AddHandler(DragDrop.DragOverEvent, OnFrameDragOver);
        framePanel.AddHandler(DragDrop.DropEvent, OnFrameDrop);

        Player.CurrentTimeSubmitted += OnPlayerCurrentTimeSubmitted;
        Player.TemplateApplied += OnPlayerTemplateApplied;
        ConfigurePreviewToolButton(moveToolButton, PreviewTool.Move, SceneEditorExtension.SelectPreviewMoveToolCommandId);
        ConfigurePreviewToolButton(handToolButton, PreviewTool.Hand, SceneEditorExtension.SelectPreviewHandToolCommandId);
        ConfigurePreviewToolButton(cropToolButton, PreviewTool.Crop, SceneEditorExtension.SelectPreviewCropToolCommandId);
        ConfigurePreviewToolButton(cameraToolButton, PreviewTool.Camera3D, SceneEditorExtension.SelectPreviewCameraToolCommandId);
        ConfigurePreviewToolButton(noteToolButton, PreviewTool.Note, SceneEditorExtension.SelectPreviewNoteToolCommandId);
        SetupCamera3DControls();
        ShowShortcutInToolTip(guidesToggle, "editor.togglePreviewGuides");
        ShowShortcutInToolTip(onionSkinToggle, "editor.toggleOnionSkin");
        ShowShortcutInToolTip(checkerboardToggle, "editor.togglePreviewCheckerboard");
        ShowShortcutInToolTip(effectComparisonToggle, SceneEditorExtension.CompareFilterEffectCommandId);
        SetupFrameOnlyControls();
    }

    private void ConfigurePreviewToolButton(RadioButton button, PreviewTool tool, string commandId)
    {
        button.Click += (_, _) => (DataContext as PlayerViewModel)?.SelectPreviewTool(tool);
        ShowShortcutInToolTip(button, commandId);
    }

    // The frame-only view has no tools to choose.
    internal bool CanUsePreviewToolShortcut(Visual source)
        => !IsFrameOnlyView
            && _mouseState is null
            && _temporaryHandPlayer is null
            && !source.GetSelfAndVisualAncestors().Any(visual => visual == pathEditorView || visual == pathToolsHost);

    // Camera3D shortcuts stay scoped to the preview while not flying with right-mouse WASD/QE.
    internal bool CanUseCamera3DShortcut(Visual source)
        => !IsFrameOnlyView
            && DataContext is PlayerViewModel { IsCameraMode.Value: true }
            && _mouseState is not MouseControl3DCamera { IsRightMouseFlying: true }
            && _temporaryHandPlayer is null
            && !source.GetSelfAndVisualAncestors().Any(visual => visual == pathEditorView || visual == pathToolsHost);

    private async void OnPlayerCurrentTimeSubmitted(object? sender, Beutl.Controls.TimecodeSubmittedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm)
        {
            e.Reject(Beutl.Language.MessageStrings.UnexpectedError);
            return;
        }

        // Parse synchronously because Player reads the result right after; seek only after awaiting Pause
        // during playback so the playback timer does not overwrite the new playhead.
        if (!vm.TryParseTimecode(e.Input, out MediaTime target, out GotoTimecodeError error))
        {
            e.Reject(PlayerViewModel.GetTimecodeErrorMessage(error));
            return;
        }

        e.Accept();
        try
        {
            if (vm.IsPlaying.Value)
            {
                await vm.Pause();
            }
            vm.ApplyTimecodeSeek(target);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while applying timecode '{Input}'.", e.Input);
        }
    }

    private void SetupImageControl(bool attached = true)
    {
        if (DataContext is not PlayerViewModel player) return;
        var config = player.EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;
        // A view attached again keeps its image control unless the preview mode changed while it was detached.
        if (image == null || (hdrView != null) != config.UseHdrPreview.Value)
        {
            SwapImageControl(config.UseHdrPreview.Value);
        }
        else
        {
            SubscribeImageBounds();
        }

        // The configuration outlives this view. A detached view listens to it from when it is attached.
        if (!attached) return;

        _imageConfigSubscription = config.UseHdrPreview.GetObservable()
            .Skip(1)
            .Subscribe(useHdr => Dispatcher.UIThread.InvokeAsync(() => SwapImageControl(useHdr)));
    }

    private void SwapImageControl(bool useHdr)
    {
        if (image != null)
        {
            framePanel.Children.Remove(image);
        }

        _boundsSubscription?.Dispose();
        RemoveHdrView();

        const string sourcePath = $"{nameof(PlayerViewModel.ShownPreviewImage)}.Value";
        if (useHdr)
        {
            // A native view covers what the UI draws in its place, and follows neither the frame panel's transform nor
            // its clip. So it covers the whole viewport and draws the frame where the slot is, zoom and pan included,
            // with a copy of what the UI draws over the frame. Around the frame the UI under it shows.
            var slot = new PreviewFrameSlot();
            var view = (HdrBitmapView)PreviewSurface.CreateImage(true, sourcePath);
            _hdrSourceSizeSubscription = view.GetObservable(HdrBitmapView.SourceSizeProperty)
                .Subscribe(size => slot.SourceSize = size);
            image = slot;
            hdrView = view;
            framePanel.Children.Insert(1, slot);
            previewViewport.Children.Insert(0, view);
            _hdrOverlay = new HdrOverlay(slot, this, view);
            view.Overlay = _hdrOverlay;
        }
        else
        {
            image = PreviewSurface.CreateImage(false, sourcePath);
            // Insert after imageBackground, before editingOverlays
            framePanel.Children.Insert(1, image);
        }

        SubscribeImageBounds();
        // An HDR view draws the checkerboard itself, over the one under the frame panel.
        UpdateFrameBackground();
    }

    private void RemoveHdrView()
    {
        if (hdrView is { } view)
        {
            view.Overlay = null;
            view.ClearValue(HdrBitmapView.SourceProperty);
            previewViewport.Children.Remove(view);
            hdrView = null;
        }

        _hdrOverlay?.Dispose();
        _hdrOverlay = null;
        _hdrSourceSizeSubscription?.Dispose();
        _hdrSourceSizeSubscription = null;
    }

    // The layers above and below the preview take the image's size and place. In the middle like it, rounding could put them 1 px
    // beside it. The current bounds arrive on subscribing.
    private void SubscribeImageBounds()
    {
        _boundsSubscription?.Dispose();
        _boundsSubscription = image.GetObservable(BoundsProperty)
            .Subscribe(bounds =>
            {
                foreach (Control layer in (Control[])[imageBackground, editingOverlays])
                {
                    layer.Margin = new Avalonia.Thickness(bounds.X, bounds.Y, 0, 0);
                    layer.Width = bounds.Width;
                    layer.Height = bounds.Height;
                }

                UpdateViewportScale();
                UpdateFrameRects();
            });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Detaching ends the image subscriptions. A view attached again, such as one moved to another dock, takes
        // them up again; otherwise the layers above the preview keep their old size and drift off the image.
        if (_imageConfigSubscription == null)
        {
            SetupImageControl();
        }

        _scalingTopLevel = TopLevel.GetTopLevel(this);
        if (_scalingTopLevel is { } topLevel)
        {
            topLevel.ScalingChanged += OnTopLevelScalingChanged;
        }
        UpdateMaxFrameSize();
        UpdateZoomDisplay();
        SubscribeViewModel(attached: true);
    }

    protected override async void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _cameraWheelEdit.Complete();
        EndTemporaryHand();
        Presentation?.Close();
        // The visual parent is already gone during detachment. Use the original subscription source.
        if (_scalingTopLevel is { } topLevel)
        {
            topLevel.ScalingChanged -= OnTopLevelScalingChanged;
        }
        _scalingTopLevel = null;
        base.OnDetachedFromVisualTree(e);
        _imageConfigSubscription?.Dispose();
        _imageConfigSubscription = null;
        _boundsSubscription?.Dispose();
        _boundsSubscription = null;
        SubscribeViewModel(attached: false);

        InvalidateTransformHandleResource();

        if (DataContext is PlayerViewModel viewModel && viewModel.IsPlaying.Value)
        {
            await viewModel.Pause();
        }
    }

    private void OnTopLevelScalingChanged(object? sender, EventArgs e)
    {
        UpdateMaxFrameSize();
        UpdateZoomDisplay();
    }

    private void UpdateMaxFrameSize()
    {
        if (DataContext is PlayerViewModel player && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            var size = framePanel.Bounds.Size;
            var deviceSize = new BtlSize(
                (float)(size.Width * topLevel.RenderScaling),
                (float)(size.Height * topLevel.RenderScaling));
            player.MaxFrameSize = deviceSize;
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        _cameraWheelEdit.Complete();
        EndTemporaryHand();
        Presentation?.Close();
        base.OnDataContextChanged(e);
        _imageConfigSubscription?.Dispose();
        _imageConfigSubscription = null;
        SetupImageControl(this.IsAttachedToVisualTree());
        RevealMotion.SetIsShown(puppetPlacementHint, false);

        InvalidateTransformHandleResource();
        SubscribeViewModel(this.IsAttachedToVisualTree());
    }

    // The player and its scene outlive this view: a replaced dock layout builds a new one and leaves this one behind.
    // A view that kept listening would stay in memory with the whole layout it was in, so it listens only while it is
    // shown, and takes everything up again when it is shown again, such as after a move to another dock.
    private void SubscribeViewModel(bool attached)
    {
        _disposables.Clear();
        if (!attached) return;

        SubscribeEffectComparison(DataContext as PlayerViewModel);

        if (DataContext is PlayerViewModel vm)
        {
            SubscribeCamera3DControls(vm);
            vm.PreviewInvalidated += Player_PreviewInvalidated;
            Disposable.Create(vm, x => x.PreviewInvalidated -= Player_PreviewInvalidated)
                .DisposeWith(_disposables);

            vm.BeginEditTimecodeRequested
                .ObserveOnUIDispatcher()
                .Subscribe(_ => Player.BeginEditCurrentTime())
                .DisposeWith(_disposables);

            vm.PreviewZoomRequested
                .Subscribe(action => OnPreviewZoomRequested(vm, action))
                .DisposeWith(_disposables);

            vm.EditViewModel.PreviewScale
                .ObserveOnUIDispatcher()
                .Subscribe(scale => resolutionComboBox.SelectedItem = scale)
                .DisposeWith(_disposables);

            vm.LoweredPlaybackStep
                .ObserveOnUIDispatcher()
                .Subscribe(ShowLoweredResolution)
                .DisposeWith(_disposables);

            if (vm.Scene is { } scene)
            {
                WirePlayerMarkers(vm, scene).DisposeWith(_disposables);
                scene.FrameSize.GetObservable()
                    .ObserveOnUIDispatcher()
                    .Subscribe(_ => UpdateViewportScale())
                    .DisposeWith(_disposables);
            }
            else
            {
                Player.Markers = Array.Empty<PlayerMarkerEntry>();
            }

            SubscribeFrameMatrix(vm);

            vm.IsPreviewCheckerboardEnabled
                .ObserveOnUIDispatcher()
                .Subscribe(_ => UpdateFrameBackground())
                .DisposeWith(_disposables);

            SubscribeCursor(vm);
            vm.SelectedPuppetPin.ObserveOnUIDispatcher()
                .Subscribe(pin => transformHandlesOverlay.SetSelectedPuppetPin(pin?.Id.Value.ToString()))
                .DisposeWith(_disposables);

            var selection = vm.EditViewModel.GetRequiredService<Beutl.Editor.Services.IEditorSelection>();
            selection.SelectedObject
                .ObserveOnUIDispatcher()
                .Subscribe(_ => UpdateTransformHandles())
                .DisposeWith(_disposables);

            // End in-flight edits on every start transition, including starts already followed by a stop.
            vm.IsPlaying
                .Skip(1)
                .ObserveOnUIDispatcher()
                .Subscribe(playing =>
                {
                    if (playing) FinishEditingInteraction();
                })
                .DisposeWith(_disposables);

            SubscribeTransformOverlay(vm);
            SubscribeSelectionBar(vm);
            SubscribeGradient(vm);
            SubscribeMotionPath(vm);
            SubscribeSceneInputs(vm);
            SubscribeSubjectPicking(vm);
            SubscribeColorMatch(vm);
            SubscribeCutoutBrush(vm);
            SubscribeRendering(vm);
            SubscribeAgentMarks(vm);
            SubscribeTurnPlayback(vm);
            SubscribeArrivals(vm);
            SubscribeSubjectFraming(vm);
            SubscribeNarration(vm);
            SubscribeCroppedPicture(vm);
            SubscribeNewTexts(vm);
            vm.OverlayDrawableResolver = ResolveOverlayDrawable;
            Disposable.Create(() => vm.OverlayDrawableResolver = null).DisposeWith(_disposables);
            SubscribeFrameOnlyView(vm);
            markerOverlay.Attach(vm).DisposeWith(_disposables);
            noteOverlay.Attach(vm).DisposeWith(_disposables);
        }
        else
        {
            ApplyFrameOnlyView(false);
        }
    }

    private void SubscribeFrameMatrix(PlayerViewModel vm)
    {
        vm.FrameMatrix
            .ObserveOnUIDispatcher()
            .Subscribe(matrix =>
            {
                framePanel.RenderTransformOrigin = Avalonia.RelativePoint.TopLeft;
                framePanel.RenderTransform = new ImmutableTransform(matrix.ToAvaMatrix());
                transformHandlesOverlay.SetEditingHandleZoom(matrix.M11);
                guideOverlay.Zoom = matrix.M11;
                markerOverlay.Zoom = matrix.M11;
                noteOverlay.Zoom = matrix.M11;
                gradientOverlay.Zoom = matrix.M11;
                motionPathOverlay.Zoom = matrix.M11;
                textEditOverlay.Zoom = matrix.M11;
                UpdateFrameOutline(matrix.M11);
                UpdateZoomDisplay();
                UpdateFrameRects();
                UpdateSelectionBar();
                ShowTextEdit();
                PlaceInputOverlay();
                PlaceAgentMarks();
                PlaceSubjectOverlay();
                PlaceBrushOverlay();
                PlaceCroppedPicture();
                ShowPersonAt(null);
            })
            .DisposeWith(_disposables);
    }

    private void SubscribeCursor(PlayerViewModel vm)
    {
        var picking = vm.PointPick.CombineLatest(vm.PuppetPlacementEffect, vm.ShownEditingStage, vm.IsFrameOnlyView, vm.SubjectPicking,
            vm.CutoutBrush.CombineLatest(vm.ColorMatch),
            static (point, effect, stage, frameOnly, subjects, tools) => (point, effect, stage, frameOnly, subjects, tools.First, tools.Second));
        // While inputs are added, a click does the same with these tools as with any other.
        var marks = vm.IsCropMode.CombineLatest(vm.IsNoteMode, vm.IsCameraMode, vm.AddsSceneInputs,
            static (crop, note, camera, adds) => (crop || note || camera) && !adds);
        vm.IsHandMode.CombineLatest(marks, picking)
            .ObserveOnUIDispatcher()
            .Subscribe(t =>
            {
                var (point, puppet, stage, frameOnly, subjects, brush, match) = t.Third;
                // The frame-only view takes no edits, and its pointer is the plain arrow except while it pans.
                if (frameOnly)
                {
                    RevealMotion.SetIsShown(puppetPlacementHint, false);
                    RevealMotion.SetIsShown(subjectPickBar, false);
                    framePanel.Cursor = null;
                    return;
                }

                RevealMotion.SetIsShown(puppetPlacementHint, subjects is null && brush is null && match is null
                    && (puppet is not null || point?.Hint is not null || stage is not null));
                RevealMotion.SetIsShown(subjectPickBar, subjects is not null || match is not null);
                if (subjects is not null)
                    subjectPickMessage.Text = GraphicsStrings.BackgroundRemoval_PickHint;
                else if (puppet is not null)
                    puppetPlacementMessage.Text = ReferenceEquals(point?.LocalOwner, puppet)
                        ? GraphicsStrings.Puppet_PlacementHint
                        : GraphicsStrings.Puppet_PreparingPlacement;
                else if (point?.Hint is { } hint)
                    puppetPlacementMessage.Text = hint;
                else if (stage is not null)
                    puppetPlacementMessage.Text = stage.EditingStageHint;
                // The brush is drawn where it paints.
                if (brush is not null)
                    framePanel.Cursor = Cursors.None;
                else if (point is not null || puppet is not null || subjects is not null)
                    framePanel.Cursor = Cursors.Cross;
                else if (t.First)
                    framePanel.Cursor = Cursors.Hand;
                else if (t.Second)
                    framePanel.Cursor = Cursors.Cross;
                else
                    framePanel.Cursor = null;
            })
            .DisposeWith(_disposables);
    }

    private void SubscribeTransformOverlay(PlayerViewModel vm)
    {
        // RenderThread.Invoke during playback would stall frame generation, so the overlay updates only while the
        // handles show.
        vm.AreEditingHandlesShown
            .ObserveOnUIDispatcher()
            .Subscribe(visible =>
            {
                transformHandlesOverlay.IsVisible = visible;
                if (visible)
                {
                    UpdateTransformHandles();
                }
                else
                {
                    EndTextEdit();
                    ClearTransformHandleOverlay();
                }
            })
            .DisposeWith(_disposables);
    }

    private void UpdateTransformHandles(bool waitForGeometry = false)
    {
        if (DataContext is not PlayerViewModel vm) return;
        // The overlay is hidden during playback; skip the blocking RenderThread query.
        if (vm.IsPlaybackActive) return;
        if (!vm.AreEditingHandlesShown.Value)
        {
            ClearTransformHandleOverlay();
            return;
        }

        // The handles are for one object. Several have boxes in their place.
        IReadOnlyList<Element> selected = vm.SelectedElements;
        if (selected.Count > 1)
        {
            UpdateSelectionBoxes(vm, selected);
            return;
        }

        if (vm.ResolveOverlayTarget(ResolveOverlayDrawable) is not { } overlayTarget
            || ViewportTransform is not { } viewport)
        {
            ClearTransformHandleOverlay();
            return;
        }

        (Element element, BtlDrawable drawable, Beutl.Engine.IEditingHandleProvider? provider, MediaTime time) = overlayTarget;
        var renderer = vm.EditViewModel.Renderer.Value;
        var scene = vm.EditViewModel.Scene;

        bool allowLayoutFallback = provider is not null;

        if (vm.TryGetPrecomputedOverlayGeometry(drawable, time, allowLayoutFallback, out var precomputed))
        {
            Interlocked.Increment(ref _transformHandleGeneration);
            ApplyTransformHandleGeometry(vm, drawable, element, provider, time, viewport, precomputed);
            return;
        }

        // Clear stale handles immediately if the selection moved to a different drawable so the wrong
        // selection overlay never lingers while waiting for RenderThread.
        if (!ReferenceEquals(transformHandlesOverlay.Drawable, drawable))
        {
            ClearTransformHandleOverlay();
        }

        int generation = Interlocked.Increment(ref _transformHandleGeneration);
        BtlDrawable target = drawable;
        BtlSize availableSize = scene.FrameSize.Value.ToSize(1.0f);
        MediaTime ctxTime = time;

        // On paused cache misses (e.g. clicking a newly selected drawable), try a short UI-sized RenderThread
        // query (capped at 50 ms) so handles update on the first click without risking a multi-second UI freeze
        // if RenderThread is busy. On timeout (or during playback), fall back to coalesced async delivery.
        // A point-pick click passes the full wait because it needs the geometry before it can complete.
        if (!vm.IsPlaybackActive)
        {
            TimeSpan immediateWait = waitForGeometry
                ? RenderThreadWait
                : RenderThreadWait < TimeSpan.FromMilliseconds(50)
                    ? RenderThreadWait
                    : TimeSpan.FromMilliseconds(50);
            try
            {
                (BtlRect localBounds, BtlMatrix userMatrix, BtlPoint pivotLocal)? immediate =
                    RenderThread.Dispatcher.Invoke(
                        () => ComputeOverlayGeometry(renderer, target, availableSize, ctxTime, allowLayoutFallback),
                        immediateWait);
                ApplyTransformHandleGeometry(vm, target, element, provider, ctxTime, viewport, immediate);
                return;
            }
            catch (TimeoutException ex)
            {
                s_logger.LogWarning(ex, "The render thread did not answer an overlay geometry query in time; continuing asynchronously.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(
                    ex,
                    "Unexpected exception while querying transform overlay geometry (drawable={DrawableType}, element='{Element}').",
                    target.GetType().Name, element.Name.Value);
                ClearTransformHandleOverlay();
                return;
            }
        }

        _ = UpdateTransformHandlesAsync(
            generation, vm, renderer, target, element, provider, availableSize, ctxTime, allowLayoutFallback);
    }

    private int _transformHandleGeneration;

    private async Task UpdateTransformHandlesAsync(
        int generation,
        PlayerViewModel vm,
        SceneRenderer renderer,
        BtlDrawable target,
        Element element,
        Beutl.Engine.IEditingHandleProvider? provider,
        BtlSize availableSize,
        MediaTime ctxTime,
        bool allowLayoutFallback)
    {
        (BtlRect localBounds, BtlMatrix userMatrix, BtlPoint pivotLocal)? snap;
        try
        {
            // A newer request supersedes this one while it waits in the queue; skip the work then.
            // The generation only grows, so the delivery-time check below discards the null.
            snap = await RenderThread.Dispatcher.InvokeAsync(
                () => generation == Volatile.Read(ref _transformHandleGeneration)
                    ? ComputeOverlayGeometry(renderer, target, availableSize, ctxTime, allowLayoutFallback)
                    : null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            _logger.LogError(
                ex,
                "Unexpected exception while querying transform overlay geometry (drawable={DrawableType}, element='{Element}').",
                target.GetType().Name, element.Name.Value);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation == Volatile.Read(ref _transformHandleGeneration))
                    ClearTransformHandleOverlay();
            });
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != Volatile.Read(ref _transformHandleGeneration))
                return;
            if (!ReferenceEquals(DataContext, vm) || vm.IsPlaybackActive || !vm.AreEditingHandlesShown.Value)
                return;
            if (ViewportTransform is not { } viewport)
            {
                ClearTransformHandleOverlay();
                return;
            }

            ApplyTransformHandleGeometry(vm, target, element, provider, ctxTime, viewport, snap);
        });
    }

    private void ApplyTransformHandleGeometry(
        PlayerViewModel vm,
        BtlDrawable drawable,
        Element element,
        Beutl.Engine.IEditingHandleProvider? provider,
        MediaTime time,
        PlayerViewportTransform viewport,
        (BtlRect localBounds, BtlMatrix userMatrix, BtlPoint pivotLocal)? snap)
    {
        if (snap is not { } s)
        {
            if (provider is null)
                UpdateSelectionBoxes(vm, [element]);
            else
                ClearTransformHandleOverlay();
            return;
        }

        transformHandlesOverlay.ShowSelectionBoxes([]);
        transformHandlesOverlay.Update(drawable, element, s.localBounds, s.userMatrix, s.pivotLocal, viewport);
        transformHandlesOverlay.LineDirection = FindLineDirection(drawable, new CompositionContext(time));
        BtlMatrix? downstream = provider is FilterEffect effect and IEditingStageProvider
            ? vm.GetEditingGraphTransform(effect, time)
            : BtlMatrix.Identity;
        transformHandlesOverlay.UpdateEditingHandles(provider ?? drawable as IEditingHandleProvider, time, downstream);
        vm.ShowSelection(vm.SelectedElements, drawable);
        UpdateGradient();
    }

    private static Orientation? FindLineDirection(BtlDrawable drawable, CompositionContext context)
        => drawable is Beutl.Graphics.Shapes.TextBlock text && TextBoxes.FindLineLength(text, context) is { } length
            ? ReferenceEquals(length, text.BoxHeight) ? Orientation.Vertical : Orientation.Horizontal
            : null;

    // The render thread's answer, or fallback when it does not come within RenderThreadWait.
    private static T QueryRenderThread<T>(Func<T> query, T fallback)
    {
        try
        {
            return RenderThread.Dispatcher.Invoke(query, RenderThreadWait);
        }
        catch (TimeoutException ex)
        {
            s_logger.LogWarning(ex, "The render thread did not answer a preview query in time.");
            return fallback;
        }
    }

    // Prefer the last hit-tested drawable so the overlay tracks the visual object the user actually
    // clicked on, not just the element's first drawable.
    private BtlDrawable? ResolveOverlayDrawable(Element element)
    {
        BtlDrawable? hitTested = _lastSelected.TryGetTarget(out BtlDrawable? cached) ? cached : null;
        BtlDrawable? drawable = null;
        foreach (BtlDrawable d in element.Objects.OfType<BtlDrawable>())
        {
            drawable ??= d;
            if (ReferenceEquals(d, hitTested))
            {
                drawable = d;
                break;
            }
        }

        return drawable;
    }

    // The box comes from the frame the renderer last drew. Reuses the renderer's already-reconciled Resource
    // when available at ctxTime to avoid redundant Reconcile/Measure passes.
    private (BtlRect localBounds, BtlMatrix userMatrix, BtlPoint pivotLocal)? ComputeOverlayGeometry(
        SceneRenderer renderer, BtlDrawable target, BtlSize availableSize, MediaTime ctxTime, bool allowLayoutFallback)
    {
        if (renderer.IsDisposed) return null;
        if (!PlayerViewModel.TryGetOverlayBounds(renderer, target, allowLayoutFallback, out BtlRect? bounds))
            return null;

        BtlDrawable.Resource? resource = renderer.Time == ctxTime
            ? renderer.TryGetRenderedDrawableResource(target)
            : null;
        if (resource is null)
        {
            var ctx = new CompositionContext(ctxTime) { Fonts = renderer.Compositor.Fonts, Decoders = renderer.Compositor.Decoders };
            if (_transformHandleResource == null || _transformHandleResourceTarget != target)
            {
                _transformHandleResource?.Dispose();
                _transformHandleResource = target.ToResource(ctx);
                _transformHandleResourceTarget = target;
            }
            else
            {
                // versionBumped=true: this is a read-only view for the overlay, so don't bump Version
                // and invalidate downstream consumers.
                bool versionBumped = true;
                _transformHandleResource.Reconcile(target, ctx, ref versionBumped);
            }

            resource = _transformHandleResource;
        }

        return PlayerViewModel.MeasureOverlayGeometry(renderer, target, resource, bounds, availableSize, allowLayoutFallback);
    }

    private void ClearTransformHandleOverlay()
    {
        Interlocked.Increment(ref _transformHandleGeneration);
        transformHandlesOverlay.Clear();
        transformHandlesOverlay.ShowSelectionBoxes([]);
        (DataContext as PlayerViewModel)?.ShowSelection([], null);
        UpdateGradient();
        InvalidateTransformHandleResource();
    }

    private void InvalidateTransformHandleResource()
    {
        // Fire-and-forget: a blocking Invoke would stall the UI thread during playback.
        RenderThread.Dispatcher.Dispatch(() =>
        {
            BtlDrawable.Resource? resource = _transformHandleResource;
            _transformHandleResource = null;
            _transformHandleResourceTarget = null;
            try
            {
                resource?.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(ex, "Failed to dispose the transform-handle resource on the render thread.");
            }
        });
    }

    private IDisposable WirePlayerMarkers(PlayerViewModel viewModel, Scene scene)
    {
        var disposables = new CompositeDisposable();
        var markerSubscriptions = new Dictionary<SceneMarker, IDisposable>();

        void Refresh()
        {
            var snapshot = new PlayerMarkerEntry[scene.Markers.Count];
            for (int i = 0; i < scene.Markers.Count; i++)
            {
                SceneMarker m = scene.Markers[i];
                snapshot[i] = new PlayerMarkerEntry(
                    m.Name.Value ?? string.Empty,
                    viewModel.FormatTime(m.Time.Value),
                    m.Time.Value,
                    m.Color.Value.ToAvaColor());
            }
            Player.Markers = snapshot;
        }

        void Subscribe(SceneMarker marker)
        {
            if (markerSubscriptions.ContainsKey(marker)) return;
            void OnNameChanged(object? s, PropertyValueChangedEventArgs<string> e) => Refresh();
            void OnTimeChanged(object? s, PropertyValueChangedEventArgs<MediaTime> e) => Refresh();
            void OnColorChanged(object? s, PropertyValueChangedEventArgs<Beutl.Media.Color> e) => Refresh();
            marker.Name.ValueChanged += OnNameChanged;
            marker.Time.ValueChanged += OnTimeChanged;
            marker.Color.ValueChanged += OnColorChanged;
            markerSubscriptions[marker] = Disposable.Create(() =>
            {
                marker.Name.ValueChanged -= OnNameChanged;
                marker.Time.ValueChanged -= OnTimeChanged;
                marker.Color.ValueChanged -= OnColorChanged;
            });
        }

        void Unsubscribe(SceneMarker marker)
        {
            if (markerSubscriptions.Remove(marker, out IDisposable? sub))
            {
                sub.Dispose();
            }
        }

        foreach (SceneMarker marker in scene.Markers)
        {
            Subscribe(marker);
        }

        void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null)
            {
                foreach (object? item in e.OldItems)
                {
                    if (item is SceneMarker marker) Unsubscribe(marker);
                }
            }
            if (e.NewItems != null)
            {
                foreach (object? item in e.NewItems)
                {
                    if (item is SceneMarker marker) Subscribe(marker);
                }
            }
            Refresh();
        }

        scene.Markers.CollectionChanged += OnCollectionChanged;
        disposables.Add(Disposable.Create(
            () => scene.Markers.CollectionChanged -= OnCollectionChanged));
        disposables.Add(Disposable.Create(() =>
        {
            foreach (IDisposable sub in markerSubscriptions.Values)
            {
                sub.Dispose();
            }
            markerSubscriptions.Clear();
        }));

        // The list writes the markers' times as the player writes the current time.
        viewModel.FrameRate
            .CombineLatest(viewModel.TimeDisplayFormat)
            .Skip(1)
            .Subscribe(_ => Refresh())
            .DisposeWith(disposables);

        Refresh();
        return disposables;
    }

    private void Player_PreviewInvalidated(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            image.InvalidateVisual();
            UpdateTransformHandles();
            UpdateTextEdit();
        });
    }

    private void ToggleDragModeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton button && DataContext is PlayerViewModel { PathEditor: PathEditorViewModel viewModel })
        {
            PathEditorHelper.ApplyDragMode(viewModel, button.Tag);
        }
    }
}
