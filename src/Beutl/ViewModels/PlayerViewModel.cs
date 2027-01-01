using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Threading;
using Beutl.Audio.Composing;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics3D.Gizmo;
using Beutl.JsonConverters;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public enum PlaybackDirection
{
    Stopped,
    Forward,
    Backward,
}

public enum PreviewZoomAction
{
    ZoomIn,
    ZoomOut,
    Fit,
}

public sealed partial class PlayerViewModel : IAsyncDisposable, IPreviewPlayer, IFullScaleFrameRenderer
{
    private static readonly MediaTime s_second = MediaTime.FromSeconds(1);
    // Bound the native audio/backend wait. Scene composition and rendering are drained separately
    // before Pause completes: abandoning a backend task does not mean it has stopped reading the scene.
    private static readonly TimeSpan s_pauseTimeout = TimeSpan.FromSeconds(5);
    private static readonly float[] s_fastSpeeds = [1.0f, 2.0f, 4.0f, 8.0f, 16.0f, 32.0f];
    private static readonly float[] s_slowSpeeds = [1.0f, 0.5f, 0.25f];
    private readonly ILogger _logger = Log.CreateLogger<PlayerViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly ReactivePropertySlim<bool> _isEnabled;
    private readonly EditViewModel _editViewModel;
    private readonly IEditorClock _editorClock;
    private readonly IEditorSelection _editorSelection;
    private readonly ReadOnlyReactivePropertySlim<bool> _isOnScreen;
    private IDisposable? _currentFrameSubscription;
    private PlaybackTicker? _activeTicker;
    private readonly object _renderRequestLock = new();
    private CancellationTokenSource? _cts;
    private volatile bool _isDisposing;
    private Size _maxFrameSize;
    private Task _playbackTask = Task.CompletedTask;
    private Task _pauseTask = Task.CompletedTask;
    private volatile bool _isPausing;
    private bool _isShuttling;
    private readonly PlaybackSessionGuard _sessionGuard = new();
    private readonly ReactivePropertySlim<string?> _previewRenderError = new();
    private readonly ReactivePropertySlim<string?> _previewRenderWarning = new();
    private readonly ReactivePropertySlim<bool> _isPreviewWorkingScaleClamped = new();
    private long _previewRenderStatusIssuedVersion;
    private long _previewRenderStatusAppliedVersion;
    // Serializes RestoreStoppedPreviewState so PlayInternal's finally and Pause()'s timeout path
    // cannot interleave the dispose/resubscribe and Scene.Edited unhook/hook steps across threads.
    private readonly object _restoreLock = new();

    // Set by Pause(), cleared by Play(). Cancels a loop re-arm when a pause lands in the
    // brief IsPlaying=false window at a loop boundary that gating on IsPlaying would miss.
    private volatile bool _stopRequested;
    // The part that is played instead of the scene, or null.
    private volatile PartPlayback? _part;
    // IsPlaying for what waits for a playback to stop. Its worker subscribes while the UI thread does, and
    // ReactivePropertySlim, which has no lock, loses one of two observers that are added at the same time.
    private readonly BehaviorSubject<bool> _playing = new(false);
    // A snapshot is published when its buffer is queued, ahead of the playhead, so the recent ones are
    // replayed to a visualizer tab opened mid-playback.
    private readonly ReplaySubject<AudioFrameSnapshot> _audioFramePushed = new(bufferSize: 8);

    public PlayerViewModel(EditViewModel editViewModel)
    {
        _editViewModel = editViewModel;
        _editorClock = editViewModel.GetRequiredService<IEditorClock>();
        _editorSelection = editViewModel.GetRequiredService<IEditorSelection>();
        Scene = editViewModel.Scene;
        _isEnabled = editViewModel.IsEnabled;
        IsPlaying.Subscribe(_playing);

        // Reapply panel-derived cache size to every rebuilt FrameCacheManager instance.
        editViewModel.FrameCacheManager
            .Skip(1)
            .Subscribe(ApplyMaxFrameSizeToCacheOptions)
            .DisposeWith(_disposables);

        // Re-render when the (Renderer, FrameCacheManager) pair is rebuilt. Triggering on cache
        // (derived from Renderer) ensures both halves are coherent when the work-item reads them.
        editViewModel.FrameCacheManager
            .Skip(1)
            .Subscribe(_ => QueueRender())
            .DisposeWith(_disposables);

        IsPlaying.Skip(1).Where(playing => !playing)
            .ObserveOnUIDispatcher()
            .Subscribe(playing =>
            {
                _ = Volatile.Read(ref _playbackTask).ContinueWith(
                    completed => Avalonia.Threading.Dispatcher.UIThread.Post(() => RefreshPreviewAfterPlayback(completed)),
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            })
            .DisposeWith(_disposables);

        TrackPlaybackActivity();

        PlayPause = new AsyncReactiveCommand(_isEnabled.AsObservable())
            .WithSubscribe(async () =>
            {
                if (_review is { } review)
                {
                    review.PlayPause();
                }
                else if (_rendering is { } rendering)
                {
                    rendering.PlayReady();
                }
                else if (IsPlaying.Value)
                {
                    await Pause();
                }
                else
                {
                    Play();
                }
            })
            .DisposeWith(_disposables);

        Next = new ReactiveCommand(_isEnabled)
            .WithSubscribe(() =>
            {
                Rational rate = GetFrameRate();
                UpdateCurrentFrame(_editorClock.CurrentTime.Value + MediaTime.FromFrames(1, rate));
            })
            .DisposeWith(_disposables);

        Previous = new ReactiveCommand(_isEnabled)
            .WithSubscribe(() =>
            {
                Rational rate = GetFrameRate();
                UpdateCurrentFrame(_editorClock.CurrentTime.Value - MediaTime.FromFrames(1, rate));
            })
            .DisposeWith(_disposables);

        Start = new ReactiveCommand(_isEnabled)
            .WithSubscribe(() =>
            {
                (MediaTime startTime, MediaTime endTime) = GetFirstAndLastFrames();
                // 現在の時間がスタートと同じ場合、0に移動
                _editorClock.Seek(
                    _editorClock.CurrentTime.Value > endTime
                        ? endTime
                        : _editorClock.CurrentTime.Value > startTime
                            ? startTime
                            : MediaTime.Zero);
            })
            .DisposeWith(_disposables);

        End = new ReactiveCommand(_isEnabled)
            .WithSubscribe(() =>
            {
                Rational rate = GetFrameRate();
                MediaTime frame = MediaTime.FromFrames(1, rate);
                (MediaTime startTime, MediaTime endTime) = GetFirstAndLastFrames();
                _editorClock.Seek(
                    _editorClock.CurrentTime.Value < startTime
                        ? startTime
                        : _editorClock.CurrentTime.Value < endTime
                            ? endTime
                            : Scene.Children.Count > 0
                                ? Scene.Children.Max(i => i.Start.Value + i.Length.Value) - frame
                                : MediaTime.Zero);
            })
            .DisposeWith(_disposables);

        _isOnScreen = editViewModel.EditorService.IsSelectedEditor(editViewModel)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        _isOnScreen.Subscribe(onScreen =>
            {
                if (onScreen && _nestedEditPending && !IsPlaybackActive)
                    QueueRender();
            })
            .DisposeWith(_disposables);

        ReattachSceneEdited();
        // Unlike OnSceneEdited, this stays subscribed during playback and shuttle.
        Scene.Edited += CountComparisonEdit;
        editViewModel.NestedSceneEdited += CountComparisonEdit;

        _isEnabled.Subscribe(async v =>
            {
                if (!v && IsPlaying.Value)
                {
                    await Pause();
                }
            })
            .DisposeWith(_disposables);

        CurrentFrame = _editorClock.CurrentTime
            .ToReactiveProperty()
            .DisposeWith(_disposables);
        _currentFrameSubscription = CurrentFrame.Subscribe(UpdateCurrentFrame);

        FrameRate = Scene.FrameRate.GetObservable()
            .Select(_ => GetFrameRate())
            .DistinctUntilChanged()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Duration = _editorClock.MaximumTime
            .CombineLatest(Scene.Duration.GetObservable(), Scene.Start.GetObservable(),
                CurrentFrame, FrameRate)
            .Select(i =>
            {
                var frame = MediaTime.FromFrames(1, i.Fifth);
                return new MediaTime(Math.Max(
                    Math.Max(i.First.Flicks - frame.Flicks, i.Second.Flicks + i.Third.Flicks - frame.Flicks),
                    i.Fourth.Flicks));
            })
            .ToReadOnlyReactiveProperty()
            .DisposeWith(_disposables);

        TimeDisplayFormat = SettingBinding.Bind(EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig.TimeDisplayFormat, _disposables);

        CurrentTimeText = CurrentFrame
            .CombineLatest(FrameRate, TimeDisplayFormat, TimeDisplayFormatter.Format)
            .ToReadOnlyReactivePropertySlim(string.Empty)
            .DisposeWith(_disposables);

        // Where the scene ends, which the seek slider's maximum passes when a playhead or an element lies further.
        EndTimeText = Scene.Start.GetObservable()
            .CombineLatest(Scene.Duration.GetObservable(), (start, duration) => start + duration)
            .CombineLatest(FrameRate, TimeDisplayFormat, TimeDisplayFormatter.Format)
            .ToReadOnlyReactivePropertySlim(string.Empty)
            .DisposeWith(_disposables);

        PlaybackRateText = PlaybackSpeed
            .CombineLatest(PlaybackDirection, FormatPlaybackRate)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        PathEditor = new PathEditorViewModel(_editViewModel, this)
            .DisposeWith(_disposables);
        InitializeEditingStage();
        InitializeEffectComparison();
        InitializePuppetPinEditor();
        InitializeFrameOnlyView();
        InitializeNoteTool();
        InitializeSelection();
        InitializeRenderAndPlay();
        InitializeIdleRendering(Scene);

        IsCameraMode.Subscribe(isCameraMode =>
            {
                if (isCameraMode)
                {
                    SetLightMarkersVisible(true);
                }
                else
                {
                    ClearAllGizmoTargets();
                }
            })
            .DisposeWith(_disposables);

        SelectedGizmoMode.Subscribe(mode =>
            {
                if (IsCameraMode.Value)
                {
                    UpdateAllGizmoModes(mode);
                }
            })
            .DisposeWith(_disposables);

        ToneMappingMode = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig.ToneMappingMode.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        ToneMappingExposure = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig.ToneMappingExposure.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        DisplayPeakLuminance = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig.DisplayPeakLuminance.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        EditorConfig editorConfig = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;
        InitializeCamera3D(editorConfig);

        IsPreviewGuideEnabled = SettingBinding.Bind(editorConfig.IsPreviewGuideEnabled, _disposables);
        IsOnionSkinEnabled = SettingBinding.Bind(editorConfig.IsOnionSkinEnabled, _disposables);
        IsPreviewCheckerboardEnabled = SettingBinding.Bind(editorConfig.IsPreviewCheckerboardEnabled, _disposables);

        // Re-render when an onion-skin setting changes.
        editorConfig.IsOnionSkinEnabled.GetObservable()
            .CombineLatest(
                editorConfig.OnionSkinPrevCount.GetObservable(),
                editorConfig.OnionSkinNextCount.GetObservable(),
                editorConfig.OnionSkinPrevOpacity.GetObservable(),
                editorConfig.OnionSkinNextOpacity.GetObservable())
            .Skip(1)
            .Subscribe(_ =>
            {
                if (!IsPlaying.Value)
                {
                    QueueRender();
                }
            })
            .DisposeWith(_disposables);

        OpenPreviewSettings = new ReactiveCommand()
            .WithSubscribe(() =>
            {
                if (_editViewModel.FindToolTab<PreviewSettingsTabViewModel>() is { } tab)
                {
                    _editViewModel.OpenToolTab(tab);
                }
                else
                {
                    _editViewModel.OpenToolTab(new PreviewSettingsTabViewModel(_editViewModel));
                }
            })
            .DisposeWith(_disposables);
    }

    // Those of the scene that is edited. None once it has been let go of.
    private IEnumerable<Graphics3D.Scene3D> Scenes3D
        => Scene?.Children.SelectMany(static element => element.Objects).OfType<Graphics3D.Scene3D>() ?? [];

    private void SetLightMarkersVisible(bool visible)
    {
        foreach (Graphics3D.Scene3D scene3D in Scenes3D)
        {
            SetPreviewState(scene3D.ShowLightMarkers, visible);
        }
    }

    private void ClearAllGizmoTargets()
    {
        foreach (Graphics3D.Scene3D scene3D in Scenes3D)
        {
            SetPreviewState(scene3D.GizmoTarget, null);
            SetPreviewState(scene3D.GizmoTargets, null);
            SetPreviewState(scene3D.GizmoLight, null);
            SetPreviewState(scene3D.ShowLightMarkers, false);
            SetPreviewState(scene3D.GizmoMode, GizmoMode.None);
            SetPreviewState(scene3D.PreviewCameraOverride, null);
        }

        ClearAllCamera3DEditorState();
    }

    private void UpdateAllGizmoModes(GizmoMode mode)
    {
        foreach (Graphics3D.Scene3D scene3D in Scenes3D
                     .Where(static s => s.GizmoTarget.Value.HasValue || s.GizmoLight.Value.HasValue))
        {
            SetPreviewState(scene3D.GizmoMode, scene3D.GizmoLight.Value.HasValue ? ActiveGizmoMode : mode);
        }
    }

    // Also hears EditViewModel.NestedSceneEdited, whose sender is the editor.
    private void OnSceneEdited(object? sender, EventArgs e)
    {
        // Edited has no thread guarantee, and HandleSceneEdited reads EditorConfig, whose values are not
        // synchronized, so it runs on the UI thread like QueueRender (a safeguard, not a known caller).
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            HandleSceneEdited(sender, e);
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => HandleSceneEdited(sender, e),
                Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private void HandleSceneEdited(object? sender, EventArgs e)
    {
        // Runs on the UI thread (directly or via the OnSceneEdited post). A Background-priority post
        // can still be pumped after DisposeAsync nulls Scene and unsubscribes, so bail out once the
        // view model is torn down (mirrors the Scene null check on the ShuttleCore post below).
        if (Scene is null)
        {
            return;
        }

        if (IsCameraMode.Value
            && (_selected3DObjects.Count > 0 || _selected3DLight is not null)
            && _gizmoHudSession is null
            && !IsDragging3DGizmo)
        {
            RefreshGizmoHud();
        }

        // IsPlaying and the onion-skin config are read here, at handling time, so the off-thread
        // post observes current state rather than whatever was live when the edit was raised.
        if (e is ElementEditedEventArgs elementEdited
            && !IsEditAffectingPreview(elementEdited.AffectedRange))
        {
            return;
        }

        // While this editor is not on screen, every step of a drag in a nested scene would render it for nobody. It
        // renders once when it is shown again.
        if (ReferenceEquals(sender, _editViewModel) && !_isOnScreen.Value)
        {
            _nestedEditPending = true;
            return;
        }

        QueueRender(coalesceSceneEdits: true);
    }

    // The preview only needs to re-render when an edit touches a currently visible frame.
    // Normally that is just the playhead frame, but while the onion-skin overlay is active the
    // neighboring sample frames are visible too, so an edit confined to one of them must still
    // invalidate the preview. Must run on the UI thread (see OnSceneEdited).
    internal bool IsEditAffectingPreview(IReadOnlyList<TimeRange> affectedRange)
    {
        EditorConfig editorConfig = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;
        Scene? scene = Scene;
        // A comparison shows no onion skin, so edits confined to its sample frames do not change the preview.
        bool onionSkinEnabled = editorConfig.IsOnionSkinEnabled.Value && !IsPlaying.Value && scene is not null
                                && ComparisonTarget is null;

        Rational rate = GetFrameRate();
        return OnionSkinHelper.IsEditAffectingPreview(
            affectedRange,
            _editorClock.CurrentTime.Value.RoundToFrame(rate, MidpointRounding.AwayFromZero),
            onionSkinEnabled,
            editorConfig.OnionSkinPrevCount.Value, editorConfig.OnionSkinPrevOpacity.Value,
            editorConfig.OnionSkinNextCount.Value, editorConfig.OnionSkinNextOpacity.Value,
            rate,
            scene?.Start.Value ?? default, scene?.Duration.Value ?? default);
    }

    public Subject<Unit> AfterRendered { get; } = new();

    public Scene? Scene { get; set; }

    public ReactivePropertySlim<Ref<Bitmap>?> PreviewImage { get; } = new();

    public IReadOnlyReactiveProperty<string?> PreviewRenderError => _previewRenderError;

    public IReadOnlyReactiveProperty<string?> PreviewRenderWarning => _previewRenderWarning;

    public IReadOnlyReactiveProperty<bool> IsPreviewWorkingScaleClamped => _isPreviewWorkingScaleClamped;

    IReadOnlyReactiveProperty<Ref<Bitmap>?> IPreviewPlayer.PreviewImage => PreviewImage;

    IReadOnlyReactiveProperty<Ref<Bitmap>?> IPreviewPlayer.CleanPreviewImage => CleanPreviewImage;

    IDisposable IPreviewPlayer.AcquireCleanPreview() => AcquireCleanPreview();

    void IPreviewPlayer.RefreshNodePreview()
    {
        Interlocked.Exchange(ref _nodePreviewPending, 1);
        QueueRender();
    }

    IObservable<Unit> IPreviewPlayer.AfterRendered => AfterRendered;

    IReadOnlyReactiveProperty<bool> IPreviewPlayer.IsPlaying => IsPlaying;

    IObservable<AudioFrameSnapshot> IPreviewPlayer.AudioFramePushed => _audioFramePushed;

    public ReactivePropertySlim<bool> IsPlaying { get; } = new();

    internal bool IsBufferedPlayback => IsPlaying.Value && !_isShuttling;

    // The task spans loop re-arms and pause drains, where IsPlaying can already be false.
    internal bool IsPlaybackActive => IsPlaying.Value || _isPausing || !Volatile.Read(ref _playbackTask).IsCompleted;

    public ReactivePropertySlim<float> PlaybackSpeed { get; } = new(1.0f);

    public ReactivePropertySlim<PlaybackDirection> PlaybackDirection { get; } = new(ViewModels.PlaybackDirection.Stopped);

    public ReactivePropertySlim<bool> IsLoopEnabled { get; } = new(false);

    // Whether the playback that runs is looped.
    private bool Loops => IsLoopEnabled.Value && _part is null;

    public ReactiveProperty<MediaTime> CurrentFrame { get; }

    // The last frame's time, which is the seek slider's maximum.
    public ReadOnlyReactiveProperty<MediaTime> Duration { get; }

    public ReadOnlyReactivePropertySlim<Rational> FrameRate { get; }

    // How the player, the timeline and the marker lists write times. The time's menu sets it for every editor.
    public ReactiveProperty<TimeDisplayFormat> TimeDisplayFormat { get; }

    public ReadOnlyReactivePropertySlim<string> CurrentTimeText { get; }

    public ReadOnlyReactivePropertySlim<string> EndTimeText { get; }

    // The shuttle's rate, or null while there is nothing to tell: playing at normal speed looks the part.
    public ReadOnlyReactivePropertySlim<string?> PlaybackRateText { get; }

    public ReactiveProperty<bool> IsPreviewGuideEnabled { get; }

    public ReactiveProperty<bool> IsOnionSkinEnabled { get; }

    public ReactiveProperty<bool> IsPreviewCheckerboardEnabled { get; }

    public AsyncReactiveCommand PlayPause { get; }

    public ReactiveCommand Next { get; }

    public ReactiveCommand Previous { get; }

    public ReactiveCommand Start { get; }

    public ReactiveCommand End { get; }

    public ReactivePropertySlim<bool> IsMoveMode { get; } = new(true);

    public ReactivePropertySlim<bool> IsHandMode { get; } = new(false);

    public ReactivePropertySlim<bool> IsCropMode { get; } = new(false);

    public ReactivePropertySlim<bool> IsCameraMode { get; } = new(false);

    public ReactivePropertySlim<GizmoMode> SelectedGizmoMode { get; } = new(GizmoMode.Translate);

    public ReactivePropertySlim<Matrix> FrameMatrix { get; } = new(Matrix.Identity);

    public ReactiveProperty<UIToneMappingOperator> ToneMappingMode { get; }

    public ReactiveProperty<float> ToneMappingExposure { get; }

    public ReactiveProperty<float> DisplayPeakLuminance { get; }

    public ReactiveCommand OpenPreviewSettings { get; }

    public event EventHandler? PreviewInvalidated;

    // View側から設定、物理ピクセル
    public Size MaxFrameSize
    {
        get => _maxFrameSize;
        set
        {
            _maxFrameSize = value;
            UpdatePreviewSurfaceSize();
        }
    }

    private void ApplyMaxFrameSizeToCacheOptions(FrameCacheManager frameCacheManager)
    {
        frameCacheManager.Options = frameCacheManager.Options with
        {
            Size = PreviewFrameCacheSizing.DeriveCacheSize(EditViewModel.PreviewSurfaceSize.Value, frameCacheManager.FrameSize)
        };
    }

    public EditViewModel EditViewModel => _editViewModel;

    public PathEditorViewModel PathEditor { get; }

    public MediaTime? GetPlaybackTime()
    {
        if (!IsPlaying.Value) return null;

        return Volatile.Read(ref _activeTicker)?.CurrentTime ?? _editorClock.CurrentTime.Value;
    }

    public void Play() => Play(part: null);

    async Task<bool> IPreviewPlayer.PlayUntilAsync(MediaTime end)
    {
        var part = new PartPlayback(end);
        Play(part);
        if (_part != part) return false;

        await _playing.Where(static playing => !playing).Take(1).DefaultIfEmpty();
        return part.IsPlayed;
    }

    // loopedRange is what a loop repeats instead of the range that is selected on the timeline.
    private void Play(PartPlayback? part, PlaybackRange? loopedRange = null)
    {
        CancelRendering();
        CancelIdleRendering();
        if (_isDisposing || _isPausing || IsPlaying.Value) return;
        if (!_isEnabled.Value || Scene == null) return;

        // Playback needs the memory more.
        ReleaseIdleRenderer();
        // What plays the scene itself takes the preview back.
        if (part is not { IsReview: true }) _review?.Interrupted();
        UpdatePreviewSurfaceSize();
        UsageTelemetry.Current?.Record("playback.started", feature: "normal");
        PlaybackSpeed.Value = 1.0f;
        PlaybackDirection.Value = ViewModels.PlaybackDirection.Forward;
        // Mark playing before publishing _playbackTask so a Pause() in the startup window
        // (before PlayInternal runs) signals the loop to stop instead of awaiting forever.
        int generation = _sessionGuard.Claim(() =>
        {
            _stopRequested = false;
            _part = part;
            _loopedRange = loopedRange;
            IsPlaying.Value = true;
        });

        PlaybackResolution? resolution = CreatePlaybackResolution();
        _playbackTask = Task.Run(async () =>
        {
            // After the last job of the producer, which runs on the render thread too.
            using IDisposable releaseResolution = Disposable.Create(() => ReleasePlaybackResolution(resolution));
            // ループ再生時は一度の Play() タスク内で再開する。
            // Post で Play() を再帰呼び出しすると _playbackTask が新しいタスクで上書きされ、
            // Pause() の `await _playbackTask;` が想定外のタスクを待ってしまうため避ける。
            bool restart = false;
            do
            {
                using var playbackCts = new CancellationTokenSource();
                using IDisposable cancelPlayback = _playing
                    .Where(static value => !value)
                    .Take(1)
                    .Subscribe(value => _ = CancelPlaybackAsync(playbackCts));
                restart = await PlayInternal(generation, playbackCts.Token, restart, resolution);
                // Stop restarting on a boundary-window pause (_stopRequested set without flipping
                // IsPlaying), or when a Pause() timeout disowned this task and a newer session took
                // over — a stale task must not re-arm and stomp the session that replaced it.
                if (restart && (_isPausing || _stopRequested || !_sessionGuard.Owns(generation)))
                {
                    restart = false;
                }

                if (restart && !await TryApplyOnUIThreadAsync(generation, () => IsPlaying.Value = true))
                {
                    restart = false;
                }
            } while (restart);
        });
        AnnounceStart(generation);
    }

    // Changes the playback state on the UI thread, where the editor's subscribers run, after whatever the
    // playback already posted there. False when the session no longer owns the state or a subscriber threw.
    private async Task<bool> TryApplyOnUIThreadAsync(int generation, Action update)
    {
        return await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            () => TryApplyLogged(generation, update),
            Avalonia.Threading.DispatcherPriority.Normal);
    }

    // On the UI thread an exception that escapes a dispatcher job ends the process, so a subscriber that throws
    // is logged instead, and playback stops: a failed loop restart would otherwise leave IsPlaying set with
    // nothing playing, and Play() would refuse to start again.
    private bool TryApplyLogged(int generation, Action update)
    {
        try
        {
            return _sessionGuard.TryApply(generation, update);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception occurred while changing the playback state. ({SceneId})",
                _editViewModel.SceneId);
            try
            {
                _sessionGuard.TryApply(generation, () => IsPlaying.Value = false);
            }
            catch (Exception stopEx)
            {
                _logger.LogError(stopEx, "An exception occurred while stopping the playback. ({SceneId})",
                    _editViewModel.SceneId);
            }

            return false;
        }
    }

    private PlaybackRange? GetLoopedRange(Scene scene, Rational rate) => _loopedRange ?? GetSelectedRange(scene, rate);

    private PlaybackRange? GetSelectedRange(Scene scene, Rational rate)
    {
        if (EditViewModel.FindToolTab<TimelineTabViewModel>()?.FrameSelection.Value is not FrameSelectionRange selection)
            return null;

        PlaybackRange sceneRange = PlaybackRange.From(scene.Start.Value, scene.Start.Value, scene.Duration.Value, rate);
        int first = Math.Max(sceneRange.StartFrame, (int)selection.Start.ToFrame(rate, MidpointRounding.AwayFromZero));
        int end = Math.Min(sceneRange.EndFrame, (int)selection.End.ToFrame(rate, MidpointRounding.AwayFromZero));
        return first < end ? new PlaybackRange(first, end) : null;
    }

    private async Task<bool> PlayInternal(int generation, CancellationToken playbackToken, bool restarting, PlaybackResolution? resolution)
    {
        // Pause closes admission before its UI drain runs. A queued playback worker must be
        // able to stop at that point without waiting for the UI to capture the selection.
        bool canStart = false;
        if (!TryApplyLogged(generation, () =>
        {
            canStart = !IsPlaybackStartupCanceled(playbackToken);
            if (!canStart) IsPlaying.Value = false;
        }) || !canStart)
        {
            return false;
        }

        Scene scene = null!;
        FrameCacheManager frameCacheManager = null!;
        Rational rate = default;
        int sampleRate = 0;
        PlaybackRange range = default;
        LoopPlayback? loop = null;
        MediaTime startTime = default;
        bool ready = false;
        // Startup can resume after a timeout or disposal. Capture editor state while the session
        // still owns it; no native calls or composition run inside this short ownership lock.
        if (!await TryApplyOnUIThreadAsync(generation, () =>
        {
            if (IsPlaybackStartupCanceled(playbackToken) || !_isEnabled.Value || Scene is not { } currentScene)
            {
                IsPlaying.Value = false;
                return;
            }

            scene = _sceneCopy?.Scene ?? currentScene;
            BufferStatusViewModel bufferStatus = EditViewModel.BufferStatus;
            frameCacheManager = ShownFrameCache;
            sampleRate = ShownComposer.SampleRate;
            rate = GetFrameRate();
            startTime = _editorClock.CurrentTime.Value;
            // Computed once for the producer and the ticker, rounded as the paused preview rounds the playhead.
            range = PlaybackRange.From(startTime, scene.Start.Value, GetPlaybackEnd(scene) - scene.Start.Value, rate);
            if (Loops)
            {
                PlaybackRange? selected = GetLoopedRange(scene, rate);
                if (selected is { } selection)
                {
                    MediaTime firstTime = MediaTime.FromFrames(selection.StartFrame, rate);
                    MediaTime endTime = MediaTime.FromFrames(selection.EndFrame, rate);
                    if (restarting || startTime < firstTime || startTime >= endTime)
                        startTime = firstTime;
                    int first = (int)startTime.ToFrame(rate, MidpointRounding.AwayFromZero);
                    range = new PlaybackRange(Math.Clamp(first, selection.StartFrame, selection.EndFrame - 1), selection.EndFrame);
                }

                if (range.StartFrame < range.EndFrame)
                    loop = CreateLoopPlayback(scene, range, rate, sampleRate, startTime, selected.HasValue, generation);
            }
            else if (_part is { HasMore: true } part && range.StartFrame < range.EndFrame)
            {
                loop = part.CreateLoop(range, rate, sampleRate, startTime);
            }
            DetachSceneEdited(currentScene);
            _currentFrameSubscription?.Dispose();
            _currentFrameSubscription = null;
            bufferStatus.StartTime.Value = startTime;
            bufferStatus.EndTime.Value = startTime;
            frameCacheManager.Options = frameCacheManager.Options with
            {
                DeletionStrategy = FrameCacheDeletionStrategy.BackwardBlock
            };
            frameCacheManager.CurrentFrame = range.StartFrame;
            Interlocked.Increment(ref _previewPlaybackId);
            ready = true;
        }) || !ready)
        {
            return false;
        }

        TimeSpan tick = TimeSpan.FromSeconds(1d / rate.ToDouble());
        PlaybackTicker? ticker = null;
        try
        {
            BufferedPlayer playerImpl = null!;
            if (!_sessionGuard.TryApply(generation, () =>
                    playerImpl = new BufferedPlayer(
                        EditViewModel, IsPlaying, rate, playbackToken, loop,
                        // A part behind the end of the scene has no frame to wait for.
                        signalsFirstFrame: _part != null && range.StartFrame < range.EndFrame, playing: _playing,
                        resolution: resolution)))
                return false;
            using var playerLifetime = playerImpl;
            if (!_sessionGuard.TryApply(generation, () => playerImpl.Start(range)))
                return false;
            _logger.LogInformation("Start the playback. ({SceneId}, {Rate}, {StartFrame}, {EndFrame})",
                _editViewModel.SceneId, rate, range.StartFrame, range.EndFrame);

            bool firstFrameShown = false;
            if (loop != null || _part != null)
            {
                // A cold render may take longer than a frame. Show the initial frame before the
                // audio clock starts so the selected range begins with its picture and sound together,
                // and a part is not over before anything of it is seen.
                try
                {
                    await playerImpl.FirstFrameReady.WaitAsync(playbackToken);
                }
                catch (OperationCanceledException) when (playbackToken.IsCancellationRequested)
                {
                    return false;
                }

                if (loop != null && playerImpl.TryDequeue(0, out BufferedPlayer.Frame first))
                {
                    using (first)
                    {
                        firstFrameShown = await TryApplyOnUIThreadAsync(generation, () =>
                            PresentPlaybackFrame(first, startTime, rate, generation));
                    }

                    if (!firstFrameShown) return false;
                }
            }

            var clock = new AudioPlaybackClock();
            Task audioTask = PlayAudio(scene, clock, startTime, sampleRate, generation, playbackToken, loop);

            // 音声バッファの準備に1フレーム以上かかると、映像だけが先に進んでしまい、
            // その後音声がアンカーされた瞬間に「映像が先行した状態」で止まってしまう。
            // 音声側が再生を開始（または音声なしと判明して終了）するまで待ってから
            // ウォールクロックの基準点を取得する。
            await clock.StartedTask;

            ticker = new PlaybackTicker(
                this, generation, playerImpl, clock, rate, range.StartFrame, range.EndFrame, startTime,
                DateTime.UtcNow, loop, firstFrameShown);
            // A session a Pause() timeout abandoned during startup must not replace the clock of the one after it.
            _sessionGuard.TryApply(generation, () => Volatile.Write(ref _activeTicker, ticker));

            TimeSpan interval = loop == null ? tick : TimeSpan.FromTicks(Math.Max(1, tick.Ticks / 2));
            await using var timer = new Timer(ticker.OnTick, null, loop == null ? tick : TimeSpan.Zero, interval);

            await Task.WhenAll(ticker.Completion, audioTask);

            // Committing the recorded cache blocks is a shared write, so gate it on ownership like the
            // finally/rewind paths below: a task disowned by a Pause() timeout that unblocks after a
            // newer session started must not stomp that session's frame-cache bookkeeping.
            _sessionGuard.TryApply(generation, frameCacheManager.UpdateBlocks);
        }
        finally
        {
            // A session that took over after a Pause() timeout has its own ticker.
            if (ticker != null)
                Interlocked.CompareExchange(ref _activeTicker, null, ticker);

            // Restore the stopped state only while this task owns the session; otherwise the new owner or
            // Pause()'s timeout path does. On the UI thread, after retiring the ticker, so nothing it posted
            // lands after the stopped state, the rewind or a restart.
            PlaybackTicker? finishedTicker = ticker;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                finishedTicker?.Retire();
                TryApplyLogged(generation, RestoreStoppedPreviewState);
            }, Avalonia.Threading.DispatcherPriority.Normal);

            _logger.LogInformation("End the playback. ({SceneId})", _editViewModel.SceneId);
        }

        // ループ再生が自然に終端へ達したら先頭に戻して再開を要求する。Pause() のタイムアウトで所有を
        // 失ったタスクは、停止したエディタや後のセッションの再生位置を戻さない。
        if (_sessionGuard.Owns(generation) && Loops && ticker is { ReachedNaturalEnd: true }
            && Scene is { } loopScene)
        {
            return await TryApplyOnUIThreadAsync(generation, () =>
            {
                MediaTime rewind = GetLoopedRange(loopScene, rate) is { } selection
                    ? MediaTime.FromFrames(selection.StartFrame, rate)
                    : loopScene.Start.Value;
                _editorClock.Seek(rewind);
            });
        }

        return false;
    }

    // Where the playback that runs ends: with the scene, or with the part.
    private MediaTime GetPlaybackEnd(Scene scene)
    {
        MediaTime end = scene.Start.Value + scene.Duration.Value;
        return _part is { } part && part.End < end ? part.End : end;
    }

    private bool IsPlaybackStartupCanceled(CancellationToken playbackToken)
        => playbackToken.IsCancellationRequested || _isPausing || _stopRequested || _isDisposing;

    private void PresentPlaybackFrame(BufferedPlayer.Frame frame, MediaTime outputTime, Rational rate, int generation)
    {
        UpdateImage(frame.Bitmap, frame.CleanBitmap, outputTime, _previewPlaybackId, comparison: frame.Comparison);
        LoweredPlaybackStep.Value = frame.LoweredTo;
        UpdatePreviewRenderStatus(error: null, frame.Diagnostics, () => _sessionGuard.Owns(generation));

        if (Scene != null)
        {
            _editorClock.Seek(MediaTime.FromFrames(frame.Time, rate));
            ShownFrameCache.CurrentFrame = frame.Time;
            _part?.Show(frame.Position);
        }
    }

    // A run that ends before the scene does. With more parts it goes on with those, as a loop goes on with its next pass.
    private sealed class PartPlayback(MediaTime end, IReadOnlyList<TimeRange>? parts = null, Action<int>? shown = null)
    {
        private volatile bool _isPlayed;
        // Where each part ends, counted in frames from the start of the run.
        private int[] _ends = [];
        private int _next = 1;

        public bool IsReview => shown is not null;

        public bool HasMore => parts is { Count: > 1 };

        public MediaTime End { get; } = end;

        // Whether it was played to its end.
        public bool IsPlayed => _isPlayed;

        public void MarkPlayed() => _isPlayed = true;

        public LoopPlayback CreateLoop(PlaybackRange first, Rational rate, int sampleRate, MediaTime startTime)
        {
            PlaybackRange[] ranges =
            [
                first,
                .. parts!.Skip(1).Select(part => PlaybackRange.From(part.Start, part.Start, part.Duration, rate))
                    // One that is shorter than a frame keeps its place in the order.
                    .Select(range => range with { EndFrame = Math.Max(range.StartFrame + 1, range.EndFrame) }),
            ];
            int end = 0;
            _ends = [.. ranges.Select(range => end += range.EndFrame - range.StartFrame)];
            // The audio plans them, one after the other.
            return new LoopPlayback(first, rate, sampleRate, () => _next < ranges.Length ? ranges[_next++] : null, startTime);
        }

        public void Show(int position) => shown?.Invoke(Math.Max(0, Array.FindIndex(_ends, end => position < end)));
    }

    private LoopPlayback CreateLoopPlayback(Scene scene, PlaybackRange first, Rational rate, int sampleRate,
        MediaTime startTime, bool selectedPass, int generation)
    {
        return new LoopPlayback(first, rate, sampleRate, () => Dispatcher.UIThread.Invoke(() =>
        {
            if (!Loops || _stopRequested || !_sessionGuard.Owns(generation))
                return (PlaybackRange?)null;

            PlaybackRange? selection = GetLoopedRange(scene, rate);
            // Without a selection on either side, use the existing whole-scene restart.
            // Joining either side of a selected wrap keeps the audio device running.
            if (!selectedPass && !selection.HasValue) return null;
            selectedPass = selection.HasValue;
            PlaybackRange next = selection ?? PlaybackRange.From(scene.Start.Value, scene.Start.Value, scene.Duration.Value, rate);
            return next.StartFrame < next.EndFrame ? next : null;
        }), startTime);
    }

    private void RefreshPreviewAfterPlayback(Task completed)
    {
        if (_isDisposing || IsPlaybackActive || !ReferenceEquals(completed, Volatile.Read(ref _playbackTask)))
            return;

        UpdatePreviewSurfaceSize();
        // IsPlaying changes before the playback task ends, while editing stage renders are still suppressed.
        if (_editingStageEffect.Value is not null)
            QueueRender();
    }

    // Return the editor to a consistent stopped state: clear IsPlaying, reset the playback-only
    // buffer/frame-cache state, and re-attach the preview subscriptions a playback task detached on
    // entry. Idempotent (dispose-then-resubscribe, remove-then-add) so it stays correct even when
    // PlayInternal's finally and Pause()'s timeout path both run it around an abandoned task.
    private void RestoreStoppedPreviewState()
    {
        lock (_restoreLock)
        {
            try
            {
                IsPlaying.Value = false;
            }
            finally
            {
                // Runs even when an IsPlaying subscriber throws, so the preview follows the playhead and edits again.
                LoweredPlaybackStep.Value = null;
                BufferStatusViewModel bufferStatus = EditViewModel.BufferStatus;
                bufferStatus.StartTime.Value = MediaTime.Zero;
                bufferStatus.EndTime.Value = MediaTime.Zero;
                FrameCacheManager frameCacheManager = ShownFrameCache;
                frameCacheManager.Options = frameCacheManager.Options with
                {
                    DeletionStrategy = FrameCacheDeletionStrategy.Old
                };

                _currentFrameSubscription?.Dispose();
                _currentFrameSubscription = CurrentFrame.Subscribe(UpdateCurrentFrame);
                ReattachSceneEdited();
            }
        }
    }

    // Remove-then-add so the handler stays subscribed exactly once.
    private void ReattachSceneEdited()
    {
        if (Scene != null)
        {
            DetachSceneEdited(Scene);
            Scene.Edited += OnSceneEdited;
            _editViewModel.NestedSceneEdited += OnSceneEdited;
        }
    }

    private void DetachSceneEdited(Scene scene)
    {
        scene.Edited -= OnSceneEdited;
        _editViewModel.NestedSceneEdited -= OnSceneEdited;
    }

    public Rational GetFrameRate() => Scene.GetFrameRate();

    // Writes a time as the player writes the current time.
    public string FormatTime(MediaTime time) => TimeDisplayFormatter.Format(time, FrameRate.Value, TimeDisplayFormat.Value);

    // The scene's first and last frames, where a start or end within a tick of a frame counts as that frame.
    private (MediaTime First, MediaTime Last) GetFirstAndLastFrames()
    {
        Rational rate = GetFrameRate();
        Scene scene = Scene!;
        MediaTime end = MediaTimeJsonConverter.SnapToFrame(scene.Start.Value + scene.Duration.Value, rate);
        return (MediaTimeJsonConverter.SnapToFrame(scene.Start.Value, rate), end - MediaTime.FromFrames(1, rate));
    }

    public void ToggleLoop()
    {
        IsLoopEnabled.Value = !IsLoopEnabled.Value;
    }

    public Task Pause()
    {
        lock (_renderRequestLock)
        {
            // Publish one complete drain before it can start, even for concurrent or reentrant
            // callers. UI dispatch also keeps its completion serialized with history mutations.
            if (!_pauseTask.IsCompleted)
                return _pauseTask;
            _isPausing = true;
            return _pauseTask = Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                PauseCore, Avalonia.Threading.DispatcherPriority.Normal);
        }
    }

    private async Task PauseCore()
    {
        CancellationTokenSource? renderCts;
        lock (_renderRequestLock)
        {
            renderCts = _cts;
            _cts = null;
        }

        try
        {
            CancelRendering();
            _stopRequested = true;
            _isShuttling = false;
            // Retire before waiting, so late/queued callbacks cannot enter behind a drain barrier.
            _sessionGuard.Disown();
            // A playback task this abandons on a timeout would otherwise answer for whatever plays next.
            Volatile.Write(ref _activeTicker, null);
            renderCts?.Cancel();
            if (IsPlaying.Value)
                _logger.LogInformation("Pause the playback. ({SceneId})", _editViewModel.SceneId);
            IsPlaying.Value = false;
            PlaybackSpeed.Value = 1.0f;
            PlaybackDirection.Value = ViewModels.PlaybackDirection.Stopped;

            Task playbackTask = _playbackTask;
            try
            {
                await WaitForPlaybackStopAsync(playbackTask, s_pauseTimeout, _logger, _editViewModel.SceneId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Playback task faulted before pause. ({SceneId})", _editViewModel.SceneId);
            }
            _playbackTask = Task.CompletedTask;

            // Native device work runs outside these dispatchers and may be abandoned. Scene work
            // cannot: a slow Compose/EvaluateGraphics must finish before history or disposal can
            // mutate its inputs. Awaiting these barriers keeps the UI dispatcher responsive.
            await Task.WhenAll(
                ComposeThread.Dispatcher.InvokeAsync(static () => { }),
                RenderThread.Dispatcher.InvokeAsync(static () => { }));
            RestoreStoppedPreviewState();
        }
        finally
        {
            renderCts?.Dispose();
            lock (_renderRequestLock)
            {
                _isPausing = false;
            }

            // The playback task and the compose and render threads have drained, or the pause failed.
            EndPlaybackActivityIfStopped();
        }

        // Run after the caller's synchronous history mutation. During the drain, preview handoffs
        // were suppressed so they could not enqueue scene work behind the barriers.
        if (!_isDisposing)
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                UpdatePreviewSurfaceSize();
                QueueRender();
            }, Avalonia.Threading.DispatcherPriority.Background);
    }

    // Waits at most timeout: true when the playback task finished (its fault is rethrown), false when a task
    // blocked in a native audio call is left running, logged and observed, so it cannot hold the history gate.
    internal static async Task<bool> WaitForPlaybackStopAsync(
        Task playbackTask, TimeSpan timeout, ILogger logger, string sceneId)
    {
        Task finished = await Task.WhenAny(playbackTask, Task.Delay(timeout)).ConfigureAwait(false);
        if (finished == playbackTask)
        {
            // Completed within the timeout — propagate any fault so the caller can observe it.
            await playbackTask.ConfigureAwait(false);
            return true;
        }

        logger.LogError(
            "Playback task did not stop within {Timeout} on pause; abandoning native playback and draining scene work. ({SceneId})",
            timeout, sceneId);
        // Observe a late fault so abandoning the task does not raise an unobserved-exception event.
        _ = playbackTask.ContinueWith(
            static (t, s) => ((ILogger)s!).LogError(
                t.Exception, "Abandoned playback task faulted after a pause timeout."),
            logger,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return false;
    }

    internal event EventHandler? Disposing;

    public async ValueTask DisposeAsync()
    {
        _logger.LogInformation("Disposing PlayerViewModel. ({SceneId})", _editViewModel.SceneId);
        CancellationTokenSource? renderCts;
        lock (_renderRequestLock)
        {
            _isDisposing = true;
            renderCts = _cts;
            _cts = null;
        }

        // Cancel preview renders before Pause() can yield, under the lock QueueRender takes, so a new source is
        // never disposed under the request holding its token. Pause then drains the compose and render
        // dispatchers, so the render thread cannot call OnNext on the subjects disposed below.
        renderCts?.Cancel();
        EndEffectComparison();
        _review?.Interrupted();
        StopPuppetPinPlacement();
        LeavePickingSubjects();
        FinishBrush();
        CancelColorMatch();
        SetSelectedPuppetPin(null);
        Disposing?.Invoke(this, EventArgs.Empty);
        UpdateCleanPreviewConsumers(0);
        await Pause();
        await EndIdleRenderingAsync();
        EndPlaybackActivity();
        renderCts?.Dispose();
        DetachSceneEdited(Scene!);
        Scene!.Edited -= CountComparisonEdit;
        _editViewModel.NestedSceneEdited -= CountComparisonEdit;
        _disposables.Dispose();
        _currentFrameSubscription?.Dispose();
        AfterRendered.Dispose();
        // Complete so an abandoned audio task can finish without throwing.
        _audioFramePushed.OnCompleted();
        BeginEditTimecodeRequested.Dispose();
        PreviewZoomRequested.Dispose();
        PreviewInvalidated = null;
        Scene = null!;
        PreviewImage.Value?.Dispose();
        PreviewImage.Value = null!;
        _logger.LogInformation("Disposed PlayerViewModel. ({SceneId})", _editViewModel.SceneId);
    }
}
