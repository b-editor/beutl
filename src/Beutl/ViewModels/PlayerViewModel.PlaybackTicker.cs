using Avalonia.Threading;
using Beutl.Media;
using Beutl.Models;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

public partial class PlayerViewModel
{
    // For tests: the active audio pass and how many passes the loop keeps, or null when no loop is playing.
    internal (PlaybackRange Range, int AudioPassPosition, long AudioPassSample, long AudioPassEndSample, int RetainedPassCount)?
        GetLoopPlaybackState()
        => Volatile.Read(ref _activeTicker)?.GetLoopPlaybackState();

    internal IDisposable ObserveLoopPlaybackPasses(Action<LoopPlayback.Pass> observer)
        => Volatile.Read(ref _activeTicker)?.ObserveLoopPlaybackPasses(observer)
            ?? throw new InvalidOperationException("Loop playback is not active.");

    // Drives one playback run from the frame timer until playback stops, the renderer fails or the scene ends.
    // Ticks run on the thread pool and post, without waiting, what the editor follows (shown frame, clock and
    // IsPlaying) to the UI thread, as in the shuttle loop, since subscribers read collections the UI thread edits.
    private sealed class PlaybackTicker
    {
        private readonly PlayerViewModel _owner;
        private readonly int _generation;
        private readonly BufferedPlayer _playerImpl;
        private readonly AudioPlaybackClock _clock;
        private readonly Rational _rate;
        private readonly LoopPlayback? _loop;
        private readonly PartPlayback? _part;
        private readonly int _startFrame;
        private readonly int _endFrame;
        private readonly MediaTime _startTime;
        private readonly DateTime _startDateTime;
        // Completed from the timer and the UI thread; PlayInternal must not continue inline on either.
        private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _nextExpectedFrame;
        private int _processing;
        private bool _renderFailureHandled;
        // The newest frame waiting for the UI thread, and whether a post that shows it is queued.
        private PendingFrame? _pendingFrame;
        private int _framePostQueued;
        // Set on the UI thread once the run has ended; whatever the run posts after that changes nothing.
        private bool _retired;

        public PlaybackTicker(
            PlayerViewModel owner,
            int generation,
            BufferedPlayer playerImpl,
            AudioPlaybackClock clock,
            Rational rate,
            int startFrame,
            int endFrame,
            MediaTime startTime,
            DateTime startDateTime,
            LoopPlayback? loop,
            bool firstFrameShown)
        {
            _owner = owner;
            _generation = generation;
            _playerImpl = playerImpl;
            _clock = clock;
            _rate = rate;
            _loop = loop;
            _part = owner._part;
            _startFrame = startFrame;
            _endFrame = endFrame;
            _startTime = startTime;
            _startDateTime = startDateTime;
            _nextExpectedFrame = loop == null ? startFrame + 1 : firstFrameShown ? 1 : 0;
        }

        public Task Completion => _tcs.Task;

        // Where playback is now: from the audio once it has started, and otherwise from the wall clock.
        private MediaTime ClockTime
            => _clock.GetTime() ?? _startTime + MediaTime.FromTimeSpan(DateTime.UtcNow - _startDateTime);

        public MediaTime CurrentTime
        {
            get
            {
                MediaTime time = ClockTime;
                return _loop?.GetSceneTime(time - _startTime) ?? time;
            }
        }

        // Set when the run stopped at the end of the scene with looping enabled.
        public bool ReachedNaturalEnd { get; private set; }

        // Called on the UI thread after the run completed, behind everything it posted, so that nothing a tick still
        // in progress posts can land after the stopped state or the loop's rewind.
        public void Retire()
        {
            Dispatcher.UIThread.VerifyAccess();
            _retired = true;
        }

        public (PlaybackRange Range, int AudioPassPosition, long AudioPassSample, long AudioPassEndSample,
            int RetainedPassCount)? GetLoopPlaybackState()
        {
            if (_loop == null) return null;

            ComputeExpectFrame(out LoopPlayback.Pass pass);
            return (pass.Range, pass.Position, pass.Sample, pass.EndSample, _loop.RetainedPassCount);
        }

        public IDisposable ObserveLoopPlaybackPasses(Action<LoopPlayback.Pass> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            if (_loop == null) throw new InvalidOperationException("Loop playback is not active.");

            _loop.PassAdded += observer;
            return System.Reactive.Disposables.Disposable.Create(() => _loop.PassAdded -= observer);
        }

        private int ComputeExpectFrame(out LoopPlayback.Pass pass)
        {
            MediaTime elapsed = ClockTime - _startTime;
            if (elapsed < MediaTime.Zero) elapsed = MediaTime.Zero;
            if (_loop != null) return _loop.GetPosition(elapsed, out pass);

            pass = default;
            return (int)elapsed.ToFrame(_rate, MidpointRounding.ToNegativeInfinity) + _startFrame;
        }

        private bool StopForRenderFailure()
        {
            BufferedPlayer.RenderFailure? failure = _playerImpl.Failure;
            if (failure is null)
                return false;

            if (_renderFailureHandled)
                return true;

            _renderFailureHandled = true;
            Post(() => _owner.ApplyPlaybackRenderFailure(
                failure,
                _rate,
                () => _owner._sessionGuard.Owns(_generation)));
            _tcs.TrySetResult(true);
            return true;
        }

        public void OnTick(object? state)
        {
            if (Interlocked.Exchange(ref _processing, 1) != 0) return;
            try
            {
                // A completed run posts nothing more, so Retire comes after all it posted.
                if (_tcs.Task.IsCompleted)
                    return;

                // Do not let a timer callback touch state after disposal.
                if (_owner._isDisposing)
                {
                    _tcs.TrySetResult(true);
                    return;
                }

                // Stop once a Pause() timeout has disowned this task and a newer session has claimed; the
                // check in PlayInternal's finally comes too late, as the timer fires until PlayInternal returns.
                if (!_owner._sessionGuard.Owns(_generation))
                {
                    _tcs.TrySetResult(true);
                    return;
                }

                // The producer publishes its terminal render exception before ProducerStopped.
                // Stop before consuming any older frames still buffered ahead of the playhead,
                // otherwise a pre-failure frame could hide the error that ended playback.
                if (StopForRenderFailure())
                {
                    return;
                }

                int expectFrame = ComputeExpectFrame(out LoopPlayback.Pass audioPass);
                bool reachedEnd = _loop == null
                    ? expectFrame >= _endFrame
                    : _loop.EndPosition is int end && expectFrame >= end && _nextExpectedFrame >= end;
                if (_owner._stopRequested || !_owner.IsPlaying.Value || reachedEnd)
                {
                    bool clearIsPlaying = false;
                    _owner._sessionGuard.TryApply(_generation, () =>
                    {
                        // ループ用に endFrame で打ち切る場合、音声側にも停止を伝える。
                        // ただし停止要求中はループの自然終端とみなさず、再開させない。
                        if (!_owner._stopRequested && _owner.Loops && reachedEnd
                            && (_loop == null || _loop.ReachedNaturalEnd))
                        {
                            ReachedNaturalEnd = true;
                            clearIsPlaying = true;
                        }
                        else if (_owner._stopRequested || _loop != null || _part != null)
                        {
                            // A pause that raced the loop re-arm leaves IsPlaying=true; clear it so the
                            // audio task stops here instead of running to the scene's natural end. A part stops
                            // here too, instead of at the end of the last audio buffer.
                            clearIsPlaying = true;
                        }

                        if (reachedEnd && !_owner._stopRequested) _part?.MarkPlayed();
                    });

                    if (clearIsPlaying)
                        Post(() => _owner.IsPlaying.Value = false);

                    _tcs.TrySetResult(true);
                    return;
                }

                if (_loop != null && _nextExpectedFrame < audioPass.Position)
                {
                    _nextExpectedFrame = audioPass.Position;
                    _playerImpl.SkipCompletedPasses(audioPass.Position);
                }

                if (expectFrame < _nextExpectedFrame
                    || Volatile.Read(ref _pendingFrame) is { Boundary: true } pending && pending.Frame.Position >= audioPass.Position)
                {
                    return;
                }

                if (_loop?.TryGetPass(_nextExpectedFrame, out LoopPlayback.Pass pass) == true)
                {
                    // Give the first frame its own tick and stop a catch-up tick at the last
                    // frame, so neither endpoint is skipped while catching up within a pass.
                    expectFrame = _nextExpectedFrame == pass.Position
                        ? _nextExpectedFrame
                        : Math.Min(expectFrame, pass.EndPosition - 1);
                }

                int maxPosition = _loop == null ? int.MaxValue : expectFrame;
                bool dequeued = false;
                while (_playerImpl.TryDequeue(maxPosition, out BufferedPlayer.Frame frame))
                {
                    dequeued = true;
                    if (!_owner._sessionGuard.Owns(_generation))
                    {
                        frame.Dispose();
                        _tcs.TrySetResult(true);
                        return;
                    }

                    if (_loop != null && frame.Position < audioPass.PreviousPosition)
                    {
                        frame.Dispose();
                        continue;
                    }
                    Show(frame);

                    // タイマーが正確じゃないから、だんだんとフレームがずれてくる
                    // そのため、フレームを消費しすぎたら、そのフレーム番号とexpectFrameが一致するまでスキップする
                    // 逆に、フレームを消費しすぎない場合は、そのまま次のフレームを取得する
                    _nextExpectedFrame = Math.Max(_nextExpectedFrame, frame.Position + 1);
                    if (expectFrame <= frame.Position)
                    {
                        break;
                    }
                }

                // Close the race where the producer faults while this timer callback is
                // dequeuing the last successfully rendered frame.
                if (StopForRenderFailure())
                {
                    return;
                }

                if (!dequeued && _playerImpl.ProducerStopped)
                {
                    // ProducerStopped is published after Failure. Re-read Failure only after
                    // observing the terminal flag so a fault published in the preceding gap
                    // cannot be mistaken for a normal producer stop.
                    if (StopForRenderFailure())
                    {
                        return;
                    }

                    if (!_owner._stopRequested) _part?.MarkPlayed();
                    Post(() => _owner.IsPlaying.Value = false);
                    _tcs.TrySetResult(true);
                    return;
                }

                _playerImpl.Skipped(ComputeExpectFrame(out _) + 1);
            }
            catch (Exception ex)
            {
                // An exception that escapes a timer callback ends the process.
                Stop(ex);
            }
            finally
            {
                Interlocked.Exchange(ref _processing, 0);
            }
        }

        // A frame that the UI thread has not shown yet is replaced by a newer one, so a busy UI thread shows the
        // newest frame next instead of falling behind the clock while it holds every frame posted meanwhile.
        // Takes ownership of the dequeued frame until it is displayed or superseded.
        private void Show(BufferedPlayer.Frame frame)
        {
            MediaTime time = MediaTime.FromFrames(frame.Time, _rate);
            MediaTime outputTime = time;
            bool boundary = false;
            if (_loop != null)
            {
                if (!_loop.TryGetPass(frame.Position, out LoopPlayback.Pass pass))
                {
                    frame.Dispose();
                    return;
                }

                outputTime = _startTime + _loop.GetOutputTime(pass, frame.Time);
                boundary = frame.Position == pass.Position || frame.Position == pass.EndPosition - 1;
            }

            Interlocked.Exchange(ref _pendingFrame, new PendingFrame(frame, outputTime, boundary))?.Frame.Dispose();
            if (Interlocked.Exchange(ref _framePostQueued, 1) == 0)
                Dispatcher.UIThread.Post(ShowPendingFrame, DispatcherPriority.Normal);
        }

        private void ShowPendingFrame()
        {
            // Cleared before taking the frame, so a frame stored after the take queues another post.
            Volatile.Write(ref _framePostQueued, 0);
            if (Interlocked.Exchange(ref _pendingFrame, null) is not { } pending)
                return;

            using BufferedPlayer.Frame frame = pending.Frame;
            try
            {
                if (_retired)
                    return;

                _owner._sessionGuard.TryApply(_generation, () =>
                {
                    if (_loop != null)
                    {
                        // An already rendered frame may cross one cut while it waits for the UI.
                        ComputeExpectFrame(out LoopPlayback.Pass audioPass);
                        if (frame.Position < audioPass.PreviousPosition) return;
                    }

                    _owner.PresentPlaybackFrame(frame, pending.OutputTime, _rate, _generation);
                });
            }
            catch (Exception ex)
            {
                // An exception that escapes a UI dispatcher job ends the process too.
                Stop(ex);
            }
        }

        // Applies a change of the session's state on the UI thread, after the frames posted before it.
        private void Post(Action update)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_retired)
                    return;

                try
                {
                    _owner._sessionGuard.TryApply(_generation, update);
                }
                catch (Exception ex)
                {
                    Stop(ex);
                }
            }, DispatcherPriority.Normal);
        }

        // Ends playback after a failure in a tick or in a subscriber of the state it changes, instead of the process.
        private void Stop(Exception ex)
        {
            _owner._logger.LogError(ex, "An exception occurred during playback; stopping the playback. ({SceneId})",
                _owner._editViewModel.SceneId);
            // A failure in the loop end's own IsPlaying change must not count as a natural end, or PlayInternal
            // would rewind and start the next pass. PlayInternal reads this after Retire, which comes after us.
            ReachedNaturalEnd = false;
            // Posted before completing, so that it comes before Retire.
            Dispatcher.UIThread.Post(() =>
            {
                if (_retired)
                    return;

                try
                {
                    _owner._sessionGuard.TryApply(_generation, () => _owner.IsPlaying.Value = false);
                }
                catch (Exception stopEx)
                {
                    _owner._logger.LogError(stopEx, "An exception occurred while stopping the playback. ({SceneId})",
                        _owner._editViewModel.SceneId);
                }
            }, DispatcherPriority.Normal);
            _tcs.TrySetResult(true);
        }

        // Interlocked.Exchange requires a reference type; the frame retains both bitmap owners.
        private sealed record PendingFrame(BufferedPlayer.Frame Frame, MediaTime OutputTime, bool Boundary);
    }
}
