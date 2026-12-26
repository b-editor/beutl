using Beutl.Graphics.Backend;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

/// <summary>
/// Holds GPU-backed render-target resources between their last managed reference going away and the
/// backend finishing the commands that still read them.
/// </summary>
/// <remarks>
/// A GPU <see cref="RenderTarget"/> wraps an <see cref="ITexture2D"/> that Beutl owns and Skia only
/// borrows, so recording a draw from one target into another leaves the source image referenced by
/// work Skia has not submitted yet. Destroying the source in that window hands the driver a freed
/// image. Deferring the destruction until a context-wide flush has submitted and synchronized closes
/// the window without paying for a flush after every draw.
/// </remarks>
internal static class GpuResourceReclaimQueue
{
    /// <summary>Drains early once deferred resources outgrow this, so a render that never reads back stays bounded.</summary>
    private const long PendingByteBudget = 256L * 1024 * 1024;

    private static readonly Queue<(long Sequence, IDisposable Resource, long ApproximateBytes)> s_pending = [];
    private static long s_nextSequence;
    private static long s_pendingBytes;
    private static bool s_draining;

    /// <summary>The number of resources waiting for the backend, for diagnostics and tests.</summary>
    internal static int PendingCount => s_pending.Count;

    /// <summary>
    /// Captures the exclusive sequence watermark of every resource deferred so far on the render thread.
    /// Pass to <see cref="DrainUpTo"/> once the GPU submission covering those draws completes.
    /// </summary>
    internal static long CaptureWatermark() => RenderThread.Dispatcher.CheckAccess() ? s_nextSequence : 0;

    /// <summary>
    /// Takes ownership of <paramref name="resource"/> until the next drain.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the queue cannot take it — the caller destroys it itself.
    /// </returns>
    public static bool TryDefer(IDisposable resource, long approximateBytes)
    {
        if (s_draining || !RenderThread.Dispatcher.CheckAccess() || GraphicsContextFactory.SharedContext is null)
        {
            return false;
        }

        long bytes = Math.Max(0, approximateBytes);
        s_pending.Enqueue((++s_nextSequence, resource, bytes));
        s_pendingBytes += bytes;

        if (s_pendingBytes > PendingByteBudget)
        {
            FlushAndDrain();
        }

        return true;
    }

    /// <summary>
    /// Destroys every resource deferred at or before <paramref name="watermark"/>. The caller guarantees
    /// that the GPU has completed all submissions recorded up to when <see cref="CaptureWatermark"/> ran.
    /// </summary>
    internal static void DrainUpTo(long watermark)
    {
        if (watermark <= 0 || !RenderThread.Dispatcher.CheckAccess())
            return;

        DrainCore(watermark);
    }

    /// <summary>
    /// Destroys everything queued so far. The caller guarantees a context-wide flush that submitted
    /// and CPU-synchronized every recorded command has completed.
    /// </summary>
    /// <remarks>
    /// Graphics teardown drains unflushed but before the release, which is safer than flushed after it: a live pool
    /// retires each destroy behind its submission, while one whose context is gone runs every destroy at once.
    /// </remarks>
    public static void DrainAfterContextSync()
    {
        if (RenderThread.Dispatcher.CheckAccess())
        {
            Drain();
        }
    }

    /// <summary>
    /// Submits and synchronizes the shared context, then destroys everything queued so far.
    /// </summary>
    /// <param name="samplingContext">
    /// The context whose own flush the caller wants to skip, or <see langword="null"/> when the caller only
    /// wants the queue drained and is not about to sample anything.
    /// </param>
    /// <returns>
    /// <see langword="true"/> only when the context-wide flush covered <paramref name="samplingContext"/>
    /// itself. The queue is drained either way; a caller told <see langword="false"/> still has to submit
    /// its own surface, because only the shared context is flushed here and a target from a caller-supplied
    /// factory can live on another one — skipping its flush would let a snapshot read work never submitted.
    /// </returns>
    public static bool FlushAndDrain(GRRecordingContext? samplingContext = null)
    {
        if (s_pending.Count == 0 || s_draining || !RenderThread.Dispatcher.CheckAccess())
        {
            return false;
        }

        bool flushedSamplingContext = false;
        if (GraphicsContextFactory.SharedContext is { } context)
        {
            GRContext shared = context.SkiaContext;
            shared.Flush(true, true);
            flushedSamplingContext = samplingContext is null || ReferenceEquals(shared, samplingContext);
        }

        Drain();
        return flushedSamplingContext;
    }

    private static void Drain() => DrainCore(long.MaxValue);

    private static void DrainCore(long maxSequenceInclusive)
    {
        if (s_pending.Count == 0 || s_draining)
            return;

        s_draining = true;
        try
        {
            // Destroy in queue order so a surface is released before the texture it wraps.
            while (s_pending.Count > 0 && s_pending.Peek().Sequence <= maxSequenceInclusive)
            {
                (_, IDisposable resource, long approximateBytes) = s_pending.Dequeue();
                s_pendingBytes = Math.Max(0, s_pendingBytes - approximateBytes);
                try
                {
                    resource.Dispose();
                }
                catch (Exception ex)
                {
                    try
                    {
                        Log.CreateLogger(typeof(GpuResourceReclaimQueue))
                            .LogError(ex, "Deferred GPU resource release failed; continuing cleanup.");
                    }
                    catch { }
                }
            }

            if (s_pending.Count == 0)
                s_pendingBytes = 0;
        }
        finally
        {
            s_draining = false;
        }
    }
}
