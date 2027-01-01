using System.Diagnostics;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using Dispatcher = Avalonia.Threading.Dispatcher;

namespace Beutl.ViewModels;

// Renders the parts that playback skipped frames of while the user does nothing, so that they play without skipping the next time.
// It has a renderer of its own: the one of the preview answers what is where in the frame that is shown.
public partial class PlayerViewModel
{
    // The renderer stays for a while, as the user may only have looked at something in between.
    private static readonly TimeSpan s_idleRendererLifetime = TimeSpan.FromSeconds(10);
    // When it looks again while something that matters more goes on, such as a drag.
    private static readonly TimeSpan s_retryTime = TimeSpan.FromMilliseconds(200);
    // How often what was rendered may go again without the user doing anything, for content that changes whenever it is drawn.
    private const int MaxIdleRenderings = 3;
    // A part that takes less of its own length to render than this plays without help.
    private const double LightShare = 0.5;

    private readonly DispatcherTimer _restTimer = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _idleRendererTimer = new(DispatcherPriority.Background) { Interval = s_idleRendererLifetime };
    // Changed on the UI thread.
    private IdleRendering? _idleRendering;
    private SceneRenderer? _idleRenderer;
    private Task _idleTask = Task.CompletedTask;
    private int _idleRenderingsLeft = MaxIdleRenderings;

    internal SkippedFrames SkippedFrames { get; } = new();

    // How long nothing has to happen before it begins.
    internal TimeSpan RestTime { get; set; } = TimeSpan.FromSeconds(1);

    internal bool IsIdleRendering => _idleRendering is not null;

    // Whether it waits for the user to do nothing for a while.
    internal bool IsResting => _restTimer.IsEnabled;

    // The rendering that is under way or ended last.
    internal Task IdleTask => _idleTask;

    private void InitializeIdleRendering(Scene scene)
    {
        _restTimer.Tick += OnRested;
        _idleRendererTimer.Tick += (_, _) => ReleaseIdleRenderer();
        UserInput.Happened += OnUserInput;
        scene.Edited += OnEdited;
        _editViewModel.NestedSceneEdited += OnEdited;
        Disposable.Create(() =>
        {
            UserInput.Happened -= OnUserInput;
            scene.Edited -= OnEdited;
            _editViewModel.NestedSceneEdited -= OnEdited;
        }).DisposeWith(_disposables);
        EditorConfig.RenderSkippedParts.GetObservable().Skip(1).Subscribe(_ => Rest()).DisposeWith(_disposables);
        IsPlaying.Skip(1).Where(static playing => !playing).Subscribe(_ => Rest()).DisposeWith(_disposables);
        // An export that an agent or another computer starts comes without any input.
        Observable.Merge(
                _editViewModel.EditorService.RunningOutputs.Skip(1).Select(static _ => true), _isEnabled.Skip(1), _isOnScreen.Skip(1))
            .Subscribe(_ => Rest()).DisposeWith(_disposables);

        void OnEdited(object? sender, EventArgs e) => Rest();
        void OnUserInput()
        {
            _idleRenderingsLeft = MaxIdleRenderings;
            Rest();
        }
    }

    private EditorConfig EditorConfig => _editViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;

    private bool HasUseForIdleRendering
        => !_isDisposing && _isEnabled.Value && _isOnScreen.Value && Scene is not null && !SkippedFrames.IsEmpty
            && _review is null && _sceneCopy is null && ComparisonTarget is null && EditorConfig.RenderSkippedParts.Value;

    // Whatever the user or the scene does ends the rendering, which goes on once nothing has happened for a while.
    internal void Rest()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Rest);
            return;
        }

        CancelIdleRendering();
        _restTimer.Stop();
        if (!_isDisposing) _editViewModel.StoreFramesLater();
        if (!HasUseForIdleRendering) return;

        _restTimer.Interval = RestTime;
        _restTimer.Start();
    }

    private void CancelIdleRendering()
    {
        _idleRendering?.Cancel();
        _idleRendering = null;
    }

    private void OnRested(object? sender, EventArgs e)
    {
        _restTimer.Stop();
        if (!HasUseForIdleRendering || _idleRendering is not null || _idleRenderingsLeft <= 0) return;

        // The one that was canceled is still on its last frame, or something that matters more goes on.
        if (!_idleTask.IsCompleted || IsPlaybackActive || IsRendering || UserInput.IsPointerDown || !_editViewModel.EditorService.RunningOutputs.Value.IsEmpty)
        {
            _restTimer.Interval = s_retryTime;
            _restTimer.Start();
            return;
        }

        var rendering = new IdleRendering(_editViewModel.FrameCacheManager.Value);
        _idleRendering = rendering;
        _idleTask = RunIdleRenderingAsync(rendering, Scene!, GetFrameRate());
    }

    private async Task RunIdleRenderingAsync(IdleRendering rendering, Scene scene, Rational rate)
    {
        try
        {
            await RenderSkippedPartsAsync(rendering, scene, rate);
        }
        catch (OperationCanceledException) when (rendering.IsCanceled)
        {
        }
        catch (Exception ex)
        {
            // The same frame would fail again.
            SkippedFrames.Forget(rendering.Frame);
            _logger.LogError(ex, "An exception occurred while drawing frame {Frame} ahead. ({SceneId})", rendering.Frame, _editViewModel.SceneId);
        }
        finally
        {
            if (ReferenceEquals(_idleRendering, rendering)) _idleRendering = null;
            if (rendering.Drawn > 0)
            {
                _idleRenderingsLeft--;
                if (!rendering.Cache.IsDisposed) rendering.Cache.UpdateBlocks();
            }

            _idleRendererTimer.Stop();
            if (_idleRenderer is not null) _idleRendererTimer.Start();
        }
    }

    private async Task RenderSkippedPartsAsync(IdleRendering rendering, Scene scene, Rational rate)
    {
        FrameCacheManager cache = rendering.Cache;
        PlaybackRange whole = PlaybackRange.From(scene.Start.Value, scene.Start.Value, scene.Duration.Value, rate);
        int playhead = (int)_editorClock.CurrentTime.Value.ToFrame(rate, MidpointRounding.AwayFromZero);
        long frameBytes = 0;
        var sinceUpdate = Stopwatch.StartNew();
        // What the user will probably play next comes first.
        foreach ((int start, int end) in SkippedFrames.GetRanges().OrderBy(range => range.End <= playhead).ThenBy(static range => range.Start))
        {
            (int first, int last) = (Math.Max(start, whole.StartFrame), Math.Min(end, whole.EndFrame));
            TimeSpan pieceTime = default;
            int pieceDrawn = 0;
            for (int frame = first; frame < last; frame++)
            {
                (int pieceStart, int pieceEnd) = SkippedFrames.GetPiece(frame);
                if (frame == pieceStart) (pieceTime, pieceDrawn) = (default, 0);

                if (cache.Contains(frame))
                {
                    frameBytes = Math.Max(frameBytes, cache.GetByteCount(frame));
                    continue;
                }

                if (!cache.HasRoomToKeep(frameBytes)) return;

                if (!await cache.WaitForStoreAsync(rendering.Token)) return;

                rendering.Frame = frame;
                SceneRenderer renderer = GetIdleRenderer(scene);
                int htmlPrefetchAhead = Math.Clamp(last - frame - 1, 0, 3);
                (RenderedFrame Frame, TimeSpan Time)? drawn = await RenderThread.Dispatcher.InvokeAsync(
                    () => DrawIdleFrame(rendering, renderer, frame, rate, htmlPrefetchAhead), DispatchPriority.Low);
                if (drawn is not { } made) return;

                await Task.Run(() =>
                {
                    using (made.Frame.Bitmap)
                        cache.Keep(frame, made.Frame.Bitmap, made.Frame.Diagnostics, made.Frame.Invalidations);
                });
                if (rendering.IsCanceled) return;

                _editViewModel.RememberFrames();
                frameBytes = Math.Max(frameBytes, cache.GetByteCount(frame));
                rendering.Drawn++;
                pieceTime += made.Time;
                if (++pieceDrawn == pieceEnd - pieceStart
                    && pieceTime < MediaTime.FromFrames(pieceDrawn, rate).ToTimeSpan() * LightShare)
                {
                    SkippedFrames.Forget(frame);
                }

                if (sinceUpdate.Elapsed >= s_renderedBlocksInterval)
                {
                    cache.UpdateBlocks();
                    sinceUpdate.Restart();
                }
            }
        }
    }

    // Runs on the render thread. Null when the frame is no longer wanted.
    private static (RenderedFrame Frame, TimeSpan Time)? DrawIdleFrame(
        IdleRendering rendering, SceneRenderer renderer, int frame, Rational rate, int htmlPrefetchAhead)
    {
        if (rendering.IsCanceled || renderer.IsDisposed || rendering.Cache.IsDisposed) return null;

        long started = Stopwatch.GetTimestamp();
        int invalidations = rendering.Cache.Invalidations;
        PreviewRenderDiagnostics diagnostics = renderer.RenderWithDiagnostics(renderer.Compositor.EvaluateGraphics(
            MediaTime.FromFrames(frame, rate), frameRate: null, cancellationToken: rendering.Token, htmlPrefetchAhead: htmlPrefetchAhead));
        var drawn = new RenderedFrame(Ref<Bitmap>.Create(renderer.Snapshot()), diagnostics, invalidations);
        return (drawn, Stopwatch.GetElapsedTime(started));
    }

    // As large as the frames of the preview, whose cache they go to.
    private SceneRenderer GetIdleRenderer(Scene scene)
    {
        _idleRendererTimer.Stop();
        SceneRenderer shown = _editViewModel.Renderer.Value;
        if (_idleRenderer is { } kept && (kept.OutputScale != shown.OutputScale || kept.FrameSize != shown.FrameSize))
            ReleaseIdleRenderer();

        return _idleRenderer ??= _editViewModel.CreatePreviewRenderer(scene, shown.OutputScale, disableResourceShare: true);
    }

    private void ReleaseIdleRenderer()
    {
        _idleRendererTimer.Stop();
        if (_idleRenderer is not { } renderer) return;

        _idleRenderer = null;
        RenderThread.Dispatcher.Dispatch(renderer.Dispose);
    }

    // On the UI thread, before the scene and the cache go.
    private async Task EndIdleRenderingAsync()
    {
        CancelIdleRendering();
        _restTimer.Stop();
        await _idleTask;
        ReleaseIdleRenderer();
    }

    private sealed class IdleRendering(FrameCacheManager cache)
    {
        private readonly CancellationTokenSource _cts = new();

        public FrameCacheManager Cache { get; } = cache;

        public CancellationToken Token => _cts.Token;

        public bool IsCanceled => _cts.IsCancellationRequested;

        public int Frame { get; set; }

        public int Drawn { get; set; }

        public void Cancel() => _cts.Cancel();
    }
}
