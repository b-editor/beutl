using System.Reactive.Subjects;
using System.Threading.Channels;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Models;

public sealed class FrameProviderImpl : IFrameProvider, IDisposable
{
    // The buffer size before the read-ahead budget, still the most frames an export renders ahead by default.
    private const int MaxBufferedFrames = 100;

    // Keep up to 2 async GPU readbacks in flight so the GPU renders frame N+1 while frame N transfers over PCIe.
    private const int MaxInFlightReadbacks = 2;

    private readonly ILogger _logger = Log.CreateLogger<FrameProviderImpl>();
    private readonly Scene _scene;
    private readonly Rational _rate;
    private readonly SceneRenderer _renderer;
    private readonly Subject<MediaTime> _progress;
    private readonly Action<Scene>? _onFrameRendered;
    private readonly BitmapColorSpace? _sdrOutputColorSpace;
    private readonly TimeRange _range;
    private readonly long _frameCount;
    private readonly Channel<Bitmap> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _producerTask;
    private readonly RetainedRenderTargetCheckpoint _retentionCheckpoint;
    private long _nextFrame;
    private bool _disposed;

    public FrameProviderImpl(Scene scene, Rational rate, SceneRenderer renderer, Subject<MediaTime> progress)
        : this(scene, rate, renderer, progress, RetainedRenderTargetCheckpoint.DefaultReleaseInterval) { }

    internal FrameProviderImpl(
        Scene scene,
        Rational rate,
        SceneRenderer renderer,
        Subject<MediaTime> progress,
        int retainedRenderTargetReleaseInterval = RetainedRenderTargetCheckpoint.DefaultReleaseInterval,
        Action<Scene>? onFrameRendered = null,
        BitmapColorSpace? sdrOutputColorSpace = null
    )
    {
        _scene = scene;
        _rate = rate;
        _renderer = renderer;
        _progress = progress;
        _onFrameRendered = onFrameRendered;
        _sdrOutputColorSpace = sdrOutputColorSpace;
        // Fixed at the start, so a range edited during the export cannot move or end the frames early.
        _range = ExportRange.From(scene);
        _frameCount = ExportRange.FrameCount(scene, _range, rate);
        _retentionCheckpoint = new RetainedRenderTargetCheckpoint(retainedRenderTargetReleaseInterval);

        // A buffered frame is an RgbaF16 snapshot (or 4-byte Bgra8888 for SDR GPU conversion) at the frame size.
        long frameBytes = sdrOutputColorSpace is not null
            ? (long)renderer.FrameSize.Width * renderer.FrameSize.Height * 4
            : ReadAheadBudget.SnapshotBytes(renderer.FrameSize);
        int bufferSize = Preferences.Default.Get(
            "Output.FrameBufferSize",
            ReadAheadBudget.FrameCount(frameBytes, MaxBufferedFrames)
        );
        _channel = Channel.CreateBounded<Bitmap>(
            new BoundedChannelOptions(bufferSize)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            }
        );

        _producerTask = Task.Run(RenderFramesAsync, _cts.Token);
    }

    public long FrameCount => _frameCount;

    public Rational FrameRate => _rate;

    private (Task<Bitmap> ReadbackTask, bool ShouldReleaseRetained) RenderCore(
        MediaTime time,
        int htmlPrefetchAhead,
        CancellationToken cancellationToken
    )
    {
        var frame = _renderer.Compositor.EvaluateGraphics(
            _range.Start + time,
            _rate,
            cancellationToken,
            htmlPrefetchAhead
        );
        _renderer.Render(frame);
        Task<Bitmap> snapshotTask = _renderer.SnapshotExportFrameAsync(_sdrOutputColorSpace);
        try
        {
            // Read diagnostics while the renderer still owns the pictures that report them.
            _onFrameRendered?.Invoke(_scene);
            bool shouldReleaseRetained = _retentionCheckpoint.Advance();
            return (snapshotTask, shouldReleaseRetained);
        }
        catch
        {
            ObserveAndDispose(snapshotTask);
            throw;
        }
    }

    private MediaTime FrameToTime(long frame) => MediaTime.FromFrames(frame, _rate);

    // The number of frames in duration, rounded to the nearest frame. A scene length written by hand can fall
    // just short of its frame count, so truncating here would drop the last frame
    internal static long ToFrameCount(MediaTime duration, Rational rate)
    {
        bool positiveRate =
            rate.Numerator != 0
            && rate.Denominator != 0
            && long.IsNegative(rate.Numerator) == long.IsNegative(rate.Denominator);
        if (duration <= MediaTime.Zero || !positiveRate)
            return 0;

        return duration.ToFrame(rate, MidpointRounding.AwayFromZero);
    }

    private async ValueTask<(Task<Bitmap> ReadbackTask, bool ShouldReleaseRetained)> RenderFrameCore(
        long frame,
        CancellationToken cancellationToken
    )
    {
        var time = FrameToTime(frame);
        int htmlPrefetchAhead = (int)Math.Clamp(_frameCount - 1 - frame, 0, 4);

        if (RenderThread.Dispatcher.CheckAccess())
        {
            return RenderCore(time, htmlPrefetchAhead, cancellationToken);
        }
        else
        {
            return await RenderThread.Dispatcher.InvokeAsync(
                () => RenderCore(time, htmlPrefetchAhead, cancellationToken),
                ct: cancellationToken
            );
        }
    }

    private async Task RenderFramesAsync()
    {
        var inFlight = new Queue<Task<Bitmap>>(MaxInFlightReadbacks);
        try
        {
            for (long frame = 0; frame < _frameCount && !_cts.Token.IsCancellationRequested; frame++)
            {
                (Task<Bitmap> readbackTask, bool shouldReleaseRetained) = await RenderFrameCore(frame, _cts.Token);
                inFlight.Enqueue(readbackTask);

                if (shouldReleaseRetained)
                {
                    // Drain all pending readbacks, release retained targets BEFORE publishing the checkpoint frame
                    // so callers observing retention after reading the checkpoint frame see the purged state.
                    var checkpointFrames = new List<Bitmap>(inFlight.Count);
                    try
                    {
                        while (inFlight.Count > 0)
                        {
                            // Keep the task queued until WaitAsync succeeds so finally still awaits and disposes it on cancellation.
                            Bitmap completed = await inFlight.Peek().WaitAsync(_cts.Token);
                            _ = inFlight.Dequeue();
                            checkpointFrames.Add(completed);
                        }

                        await RenderThread.Dispatcher.InvokeAsync(
                            () => _renderer.ReleaseRetainedRenderTargets(),
                            ct: _cts.Token
                        );

                        for (int i = 0; i < checkpointFrames.Count; i++)
                        {
                            Bitmap completed = checkpointFrames[i];
                            checkpointFrames[i] = null!;
                            await WriteFrameAsync(_channel.Writer, completed, _cts.Token);
                        }
                    }
                    catch
                    {
                        foreach (Bitmap? pending in checkpointFrames)
                        {
                            pending?.Dispose();
                        }

                        throw;
                    }

                    continue;
                }

                if (inFlight.Count >= MaxInFlightReadbacks)
                {
                    Bitmap completed = await inFlight.Peek().WaitAsync(_cts.Token);
                    _ = inFlight.Dequeue();
                    await WriteFrameAsync(_channel.Writer, completed, _cts.Token);
                }
            }

            while (inFlight.Count > 0 && !_cts.Token.IsCancellationRequested)
            {
                Bitmap completed = await inFlight.Peek().WaitAsync(_cts.Token);
                _ = inFlight.Dequeue();
                await WriteFrameAsync(_channel.Writer, completed, _cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while rendering frames.");
            _channel.Writer.TryComplete(ex);
            return;
        }
        finally
        {
            // Ensure every remaining in-flight readback completes and disposes its bitmap before RenderFramesAsync exits
            // (so Renderer.Dispose never races with an active GPU readback and no Bitmap leaks).
            while (inFlight.Count > 0)
            {
                Task<Bitmap> pending = inFlight.Dequeue();
                try
                {
                    Bitmap leftover = await pending;
                    leftover.Dispose();
                }
                catch { }
            }
        }

        _logger.LogDebug("Frame rendering completed.");
        _channel.Writer.TryComplete();
    }

    private static void ObserveAndDispose(Task<Bitmap> task)
    {
        _ = task.ContinueWith(
            static t =>
            {
                if (t.IsCompletedSuccessfully)
                    t.Result.Dispose();
                else
                    _ = t.Exception;
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    // Ownership passes to the channel only after the write succeeds. Cancellation can arrive while
    // a completed GPU readback is waiting for an encoder to drain the bounded channel.
    internal static async ValueTask WriteFrameAsync(
        ChannelWriter<Bitmap> writer,
        Bitmap bitmap,
        CancellationToken token
    )
    {
        try
        {
            await writer.WriteAsync(bitmap, token);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public async ValueTask<Bitmap?> ReadNextFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_nextFrame >= _frameCount)
            return null;

        _progress.OnNext(FrameToTime(_nextFrame));

        // WaitToReadAsync rethrows the producer's own error, which the export reports.
        while (await _channel.Reader.WaitToReadAsync(_cts.Token))
        {
            if (_channel.Reader.TryRead(out Bitmap? bitmap))
            {
                _nextFrame++;
                return bitmap;
            }
        }

        throw new InvalidOperationException($"Rendering stopped before frame {_nextFrame}.");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cts.Cancel();

        if (!_producerTask.IsCompleted)
        {
            try
            {
                _producerTask.Wait();
            }
            catch { }
        }

        while (_channel.Reader.TryRead(out Bitmap? bitmap))
        {
            bitmap.Dispose();
        }

        _cts.Dispose();
    }
}
