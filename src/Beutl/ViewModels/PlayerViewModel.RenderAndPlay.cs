using System.Diagnostics;
using Avalonia.Threading;
using Beutl.Editor.Models;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// Renders a range into the frame cache and then plays it, so that a heavy part plays without skipping frames.
public partial class PlayerViewModel
{
    // A rendering that is over sooner shows only in the ruler.
    private static readonly TimeSpan s_renderingStatusDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_renderingStatusInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_renderedBlocksInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan s_memoryLimitStatusTime = TimeSpan.FromSeconds(5);
    // How often it goes over the range at most, for the case that something drops frames as fast as they are rendered.
    private const int MaxRenderingPasses = 3;

    // From the first frame that is rendered until the range plays. Changed on the UI thread.
    private volatile RangeRendering? _rendering;
    // What a loop repeats instead of the range that is selected on the timeline, or null. Used on the UI thread.
    private PlaybackRange? _loopedRange;
    private IDisposable? _memoryLimitStatus;

    // Remaining is null until a frame has been rendered. With Limit, the frames from there on did not fit in memory.
    internal sealed record RenderingStatus(int Done, int Total, TimeSpan? Remaining, MediaTime? Limit = null);

    // What the preview tells about it, or null.
    internal ReactivePropertySlim<RenderingStatus?> Rendering { get; } = new();

    internal bool IsRendering => _rendering is not null;

    public ReactiveCommand RenderAndPlay { get; private set; } = null!;

    private bool CanRenderAndPlay => !_isDisposing && _isEnabled.Value && Scene is not null;

    private void InitializeRenderAndPlay()
    {
        RenderAndPlay = new ReactiveCommand(_isEnabled)
            .WithSubscribe(() => _ = RunRenderAndPlayAsync())
            .DisposeWith(_disposables);
        Disposable.Create(ClearRenderingStatus).DisposeWith(_disposables);
    }

    void Beutl.Editor.Services.IPreviewPlayer.RenderAndPlay()
    {
        if (RenderAndPlay.CanExecute()) RenderAndPlay.Execute();
    }

    private async Task RunRenderAndPlayAsync()
    {
        try
        {
            await RenderAndPlayAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to render and play. ({SceneId})", _editViewModel.SceneId);
        }
    }

    internal async Task RenderAndPlayAsync()
    {
        if (!CanRenderAndPlay || IsRendering) return;
        if (IsPlaybackActive) await Pause();
        // Something else can have begun while the playback drained.
        if (!CanRenderAndPlay || IsRendering || IsPlaybackActive || Scene is not { } scene) return;

        // As playback of the scene itself, it takes the preview back.
        _review?.Interrupted();
        Rational rate = GetFrameRate();
        PlaybackRange range = GetRangeToRender(scene, rate);
        if (range.StartFrame >= range.EndFrame) return;

        ClearRenderingStatus();
        CancelIdleRendering();
        FinishMatteTools();
        // Decides how large the kept frames are, and drops those of another size.
        UpdatePreviewSurfaceSize();
        MediaTime start = MediaTime.FromFrames(range.StartFrame, rate);
        _editorClock.Seek(start);
        var rendering = new RangeRendering(range, EditViewModel.FrameCacheManager.Value);
        _rendering = rendering;
        try
        {
            await RenderRangeAsync(rendering, scene, rate);
            if (rendering.State == RangeRenderingState.Canceled) return;

            // With nothing ready it plays as it does without rendering.
            PlaybackRange ready = range with { EndFrame = rendering.Next > range.StartFrame ? rendering.Next : range.EndFrame };
            if (rendering.IsFull && ready.EndFrame < range.EndFrame)
                ShowMemoryLimit(rendering, MediaTime.FromFrames(ready.EndFrame, rate));
            await PlayRenderedAsync(rendering, ready, start, rate);
        }
        finally
        {
            EndRendering(rendering);
        }
    }

    // The range that is selected on the timeline, or the time of the selected elements, or what is left of the scene.
    private PlaybackRange GetRangeToRender(Scene scene, Rational rate)
    {
        if (GetSelectedRange(scene, rate) is { } selected) return selected;

        PlaybackRange whole = PlaybackRange.From(scene.Start.Value, scene.Start.Value, scene.Duration.Value, rate);
        Element[] elements = [.. _editorSelection.SelectedElements.Where(scene.Children.Contains)];
        if (elements.Length > 0)
        {
            int first = Math.Max(whole.StartFrame, (int)elements.Min(static e => e.Start.Value).ToFrame(rate, MidpointRounding.AwayFromZero));
            int end = Math.Min(whole.EndFrame, (int)elements.Max(static e => e.Range.End).ToFrame(rate, MidpointRounding.AwayFromZero));
            if (first < end) return new PlaybackRange(first, end);
        }

        PlaybackRange rest = PlaybackRange.From(_editorClock.CurrentTime.Value, scene.Start.Value, scene.Duration.Value, rate);
        return rest.StartFrame < rest.EndFrame ? rest : whole;
    }

    private async Task RenderRangeAsync(RangeRendering rendering, Scene scene, Rational rate)
    {
        // A comparison plays pairs of frames, which the frame cache does not have.
        if (ComparisonTarget is not null) return;

        try
        {
            using (_editViewModel.Workspace.Activity.Begin(SessionActivityKind.Playback))
            using (CancelWhenInterrupted(rendering, scene))
            using (ReportProgress(rendering))
            {
                await RenderMissingFramesAsync(rendering, rate);
            }
        }
        catch (Exception ex)
        {
            bool isWanted = rendering.State != RangeRenderingState.Canceled;
            rendering.Cancel();
            _logger.LogError(ex, "An exception occurred while drawing frame {Frame}.", rendering.Next);
            if (_isDisposing || !isWanted) return;

            // As playback that comes to such a frame.
            _editorClock.Seek(MediaTime.FromFrames(rendering.Next, rate));
            UpdatePreviewRenderStatus(MessageStrings.FrameDrawingException, default, () => !_isDisposing);
        }
        finally
        {
            Rendering.Value = null;
            if (!rendering.Cache.IsDisposed) rendering.Cache.UpdateBlocks();
        }
    }

    private async Task RenderMissingFramesAsync(RangeRendering rendering, Rational rate)
    {
        (int start, int end) = rendering.Range;
        FrameCacheManager cache = rendering.Cache;
        // Frames of other places go first when something needs room, and then those at the end of the range.
        cache.Refresh(start, end);
        // Frames that were ready can go meanwhile, such as those of a clip whose proxy is there now.
        for (int pass = 0; pass < MaxRenderingPasses; pass++)
        {
            rendering.Missing = cache.CountMissing(start, end);
            if (rendering.Missing == 0) return;
            rendering.Next = start;
            await RenderMissingFramesOnceAsync(rendering, rate);
            if (rendering.IsFull || rendering.State != RangeRenderingState.Running) return;
        }
    }

    private async Task RenderMissingFramesOnceAsync(RangeRendering rendering, Rational rate)
    {
        (int start, int end) = rendering.Range;
        FrameCacheManager cache = rendering.Cache;
        long frameBytes = 0;
        var sinceUpdate = Stopwatch.StartNew();
        for (; rendering.Next < end; rendering.Next++)
        {
            int frame = rendering.Next;
            if (cache.Contains(frame))
            {
                // What the next one takes, which must not push out one of these.
                frameBytes = Math.Max(frameBytes, cache.GetByteCount(frame));
                continue;
            }

            if (!cache.HasRoomFor(start, frame, frameBytes))
            {
                rendering.IsFull = true;
                return;
            }

            if (!await cache.WaitForStoreAsync(rendering.Ended)) return;

            // Each frame is a job of its own, so that what the preview asks for waits for one frame at most.
            RenderedFrame? drawn = await RenderThread.Dispatcher.InvokeAsync(() => DrawFrame(rendering, frame, rate));
            if (drawn is null || rendering.State != RangeRenderingState.Running)
            {
                drawn?.Bitmap.Dispose();
                return;
            }

            await Task.Run(() =>
            {
                using (drawn.Bitmap)
                    cache.Keep(frame, drawn.Bitmap, drawn.Diagnostics, drawn.Invalidations);
            });
            if (rendering.State != RangeRenderingState.Running) return;

            _editViewModel.RememberFrames();
            long bytes = cache.GetByteCount(frame);
            if (bytes == 0 && cache.Invalidations == drawn.Invalidations && !cache.Contains(frame))
            {
                rendering.IsFull = true;
                return;
            }

            frameBytes = Math.Max(frameBytes, bytes);
            // Progress between passes is approximate. The next pass also counts any evictions.
            if (rendering.Missing > 0) rendering.Missing--;
            rendering.Drawn++;
            if (sinceUpdate.Elapsed >= s_renderedBlocksInterval)
            {
                cache.UpdateBlocks();
                sinceUpdate.Restart();
            }
        }
    }

    // Runs on the render thread. Null when the frame is no longer wanted.
    private RenderedFrame? DrawFrame(RangeRendering rendering, int frame, Rational rate)
    {
        (SceneRenderer renderer, FrameCacheManager cache) = GetShown();
        if (rendering.State != RangeRenderingState.Running
            || renderer.IsDisposed
            || cache.IsDisposed
            || !ReferenceEquals(cache, rendering.Cache))
        {
            return null;
        }

        try
        {
            int invalidations = cache.Invalidations;
            int htmlPrefetchAhead = Math.Clamp(rendering.Range.EndFrame - frame - 1, 0, 3);
            PreviewRenderDiagnostics diagnostics = renderer.RenderWithDiagnostics(renderer.Compositor.EvaluateGraphics(
                MediaTime.FromFrames(frame, rate), frameRate: null, cancellationToken: default, htmlPrefetchAhead: htmlPrefetchAhead));
            return new RenderedFrame(Ref<Bitmap>.Create(renderer.Snapshot()), diagnostics, invalidations);
        }
        catch (ObjectDisposedException) when (renderer.IsDisposed || cache.IsDisposed)
        {
            return null;
        }
    }

    // A change of what is rendered, of the playhead or of the preview tells that something else is wanted by now.
    private IDisposable CancelWhenInterrupted(RangeRendering rendering, Scene scene)
    {
        void OnEdited(object? sender, EventArgs e) => rendering.Cancel();

        scene.Edited += OnEdited;
        _editViewModel.NestedSceneEdited += OnEdited;
        return new CompositeDisposable(
            Disposable.Create(() =>
            {
                scene.Edited -= OnEdited;
                _editViewModel.NestedSceneEdited -= OnEdited;
            }),
            _editorClock.CurrentTime.Skip(1).Subscribe(_ => rendering.Cancel()),
            _isOnScreen.Skip(1).Subscribe(_ => rendering.Cancel()),
            EditViewModel.FrameCacheManager.Skip(1).Subscribe(_ => rendering.Cancel()),
            _playing.Where(static playing => playing).Subscribe(_ => rendering.Cancel()));
    }

    private IDisposable ReportProgress(RangeRendering rendering)
    {
        var elapsed = Stopwatch.StartNew();
        var timer = new DispatcherTimer(s_renderingStatusInterval, DispatcherPriority.Normal, (_, _) =>
        {
            if (elapsed.Elapsed < s_renderingStatusDelay || rendering.State != RangeRenderingState.Running) return;

            int total = rendering.Range.EndFrame - rendering.Range.StartFrame;
            TimeSpan? remaining = rendering.Drawn == 0 ? null : elapsed.Elapsed / rendering.Drawn * rendering.Missing;
            Rendering.Value = new RenderingStatus(total - rendering.Missing, total, remaining);
        });
        timer.Start();
        return Disposable.Create(timer.Stop);
    }

    private void ShowMemoryLimit(RangeRendering rendering, MediaTime limit)
    {
        int total = rendering.Range.EndFrame - rendering.Range.StartFrame;
        rendering.Missing = rendering.Cache.CountMissing(rendering.Range.StartFrame, rendering.Range.EndFrame);
        Rendering.Value = new RenderingStatus(total - rendering.Missing, total, null, limit);
        _memoryLimitStatus = DispatcherTimer.RunOnce(ClearRenderingStatus, s_memoryLimitStatusTime);
    }

    private void ClearRenderingStatus()
    {
        _memoryLimitStatus?.Dispose();
        _memoryLimitStatus = null;
        Rendering.Value = null;
    }

    // Returns to the start afterwards, unless it loops or is stopped on the way.
    private async Task PlayRenderedAsync(RangeRendering rendering, PlaybackRange range, MediaTime start, Rational rate)
    {
        PartPlayback? part = IsLoopEnabled.Value ? null : new PartPlayback(MediaTime.FromFrames(range.EndFrame, rate));
        Play(part, loopedRange: part is null ? range : null);
        // Until here the size of the preview must not drop the frames.
        EndRendering(rendering);
        if (part is null || _part != part) return;

        Task playback = Volatile.Read(ref _playbackTask);
        await Task.WhenAny(playback);
        if (part.IsPlayed && ReferenceEquals(playback, Volatile.Read(ref _playbackTask)) && !_isDisposing && !IsPlaybackActive)
            _editorClock.Seek(start);
    }

    private void EndRendering(RangeRendering rendering)
    {
        if (!ReferenceEquals(_rendering, rendering)) return;

        _rendering = null;
        if (_isDisposing || IsPlaybackActive) return;

        UpdatePreviewSurfaceSize();
        // The renderer has the last frame that was rendered, which the handles would be placed by.
        QueueRender();
    }

    private void CancelRendering() => _rendering?.Cancel();

    // Whether there was something to cancel.
    internal bool TryCancelRendering()
    {
        if (_rendering is not { State: not RangeRenderingState.Canceled } rendering) return false;

        rendering.Cancel();
        return true;
    }

    private enum RangeRenderingState
    {
        Running,
        // What is ready plays without waiting for the rest.
        PlaysReady,
        Canceled
    }

    private sealed record RenderedFrame(Ref<Bitmap> Bitmap, PreviewRenderDiagnostics Diagnostics, int Invalidations);

    // Changed on the UI thread, except for State.
    private sealed class RangeRendering(PlaybackRange range, FrameCacheManager cache)
    {
        private readonly CancellationTokenSource _ended = new();
        private int _state;

        // Canceled when no further frame is wanted.
        public CancellationToken Ended => _ended.Token;

        public PlaybackRange Range { get; } = range;

        public FrameCacheManager Cache { get; } = cache;

        public RangeRenderingState State => (RangeRenderingState)Volatile.Read(ref _state);

        // The first frame that is not ready. All frames of the range before it are.
        public int Next { get; set; } = range.StartFrame;

        // How many frames of the range are not ready.
        public int Missing { get; set; } = range.EndFrame - range.StartFrame;

        public int Drawn { get; set; }

        // The other frames do not fit in the memory of the frame cache.
        public bool IsFull { get; set; }

        public void PlayReady()
        {
            Interlocked.CompareExchange(ref _state, (int)RangeRenderingState.PlaysReady, (int)RangeRenderingState.Running);
            _ended.Cancel();
        }

        public void Cancel()
        {
            Interlocked.Exchange(ref _state, (int)RangeRenderingState.Canceled);
            _ended.Cancel();
        }
    }
}
