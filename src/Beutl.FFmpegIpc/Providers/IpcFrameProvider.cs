using System.Collections.Concurrent;
using Beutl.Extensibility;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Media;

namespace Beutl.FFmpegIpc.Providers;

internal sealed class IpcFrameProvider : IFrameProvider
{
    private readonly IpcConnection _connection;
    private readonly SharedMemoryBuffer[] _videoBuffers;
    private readonly int _sourceWidth;
    private readonly int _sourceHeight;
    private readonly PrefetchSlot<long, IpcMessage> _prefetch = new();
    private readonly int[] _slotLeaseActive = new int[2];
    private int _bufferIndex;
    private long _nextFrame;
    private volatile bool _disposed;

    public IpcFrameProvider(
        IpcConnection connection,
        SharedMemoryBuffer[] videoBuffers,
        long frameCount,
        Rational frameRate,
        int sourceWidth,
        int sourceHeight
    )
    {
        _connection = connection;
        _videoBuffers = videoBuffers;
        _sourceWidth = sourceWidth;
        _sourceHeight = sourceHeight;
        FrameCount = frameCount;
        FrameRate = frameRate;
    }

    public long FrameCount { get; }
    public Rational FrameRate { get; }

    // Test-only probe: no production code reads it.
    public long FramesRendered => _nextFrame;

    public async ValueTask<Bitmap?> ReadNextFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long frame = _nextFrame;
        if (frame >= FrameCount)
            return null;

        IpcMessage response;
        // Reads are in order, so an armed prefetch is always for this frame.
        Task<IpcMessage>? prefetched = _prefetch.TryConsumeMatching(frame, out int readBufferIndex);
        if (prefetched != null)
        {
            response = await prefetched;
        }
        else
        {
            readBufferIndex = _bufferIndex;
            // BuildBitmap never leases both slots simultaneously, so if the alternating slot is still
            // held by an earlier undisposed frame, the opposite slot is guaranteed writable.
            if (Volatile.Read(ref _slotLeaseActive[readBufferIndex]) != 0)
            {
                readBufferIndex = 1 - readBufferIndex;
            }

            var request = IpcMessage.Create(
                _connection.NextId(),
                MessageType.RequestFrame,
                new RequestFrameMessage { FrameIndex = frame, BufferIndex = readBufferIndex }
            );
            response = await _connection.SendAndReceiveAsync(request);
        }

        // SendAndReceiveAsync surfaces a closed connection as IOException, an error response as
        // FFmpegWorkerException, and a host CancelEncode as OperationCanceledException, so the response here
        // is always a live ProvideFrame for this request.
        var frameInfo = response.RequirePayload<ProvideFrameMessage>(MessageType.ProvideFrame);

        // Validate the current frame before arming the prefetch so a mismatched DataLength can't leave
        // an unobserved _prefetchTask in flight nor mask the failure behind an extra RequestFrame.
        Bitmap bmp = BuildBitmap(frameInfo, readBufferIndex);

        // Prefetch the next frame into the opposite slot (double buffering), provided the caller has already
        // released any zero-copy bitmap lease on that slot.
        long nextFrame = frame + 1;
        if (nextFrame < FrameCount)
        {
            int prefetchBufferIndex = 1 - readBufferIndex;
            if (Volatile.Read(ref _slotLeaseActive[prefetchBufferIndex]) == 0)
            {
                var nextRequest = IpcMessage.Create(
                    _connection.NextId(),
                    MessageType.RequestFrame,
                    new RequestFrameMessage { FrameIndex = nextFrame, BufferIndex = prefetchBufferIndex }
                );
                _prefetch.Arm(nextFrame, prefetchBufferIndex, _connection.SendAndReceiveAsync(nextRequest).AsTask());
            }
        }

        _bufferIndex = 1 - readBufferIndex;
        _nextFrame = nextFrame;
        return bmp;
    }

    private Bitmap BuildBitmap(ProvideFrameMessage frameInfo, int bufferIndex)
    {
        // SharedMemoryBuffer.Read checks only the shared buffer, so reject a frame that would overrun the bitmap.
        if (frameInfo.Width <= 0 || frameInfo.Height <= 0)
            throw new InvalidOperationException(
                $"Frame has non-positive dimensions {frameInfo.Width}x{frameInfo.Height}."
            );

        // The encoder copies each frame into a MediaFrame fixed at the source size, which a larger frame would overrun.
        if (frameInfo.Width != _sourceWidth || frameInfo.Height != _sourceHeight)
            throw new InvalidOperationException(
                $"Frame dimensions {frameInfo.Width}x{frameInfo.Height} do not match the negotiated source "
                    + $"size {_sourceWidth}x{_sourceHeight}."
            );

        (BitmapColorType colorType, BitmapColorSpace colorSpace, int bytesPerPixel) = GetFrameFormat(frameInfo);
        long expected = (long)frameInfo.Width * frameInfo.Height * bytesPerPixel;
        if (frameInfo.DataLength != expected)
            throw new InvalidOperationException(
                $"Frame DataLength {frameInfo.DataLength} does not match the {frameInfo.Width}x{frameInfo.Height} "
                    + $"{colorType} buffer size {expected}."
            );

        // Reject a frame larger than the shared buffer before allocating a native bitmap that Read would reject.
        if (expected > _videoBuffers[bufferIndex].Capacity)
            throw new InvalidOperationException(
                $"Frame size {expected} exceeds the shared buffer capacity {_videoBuffers[bufferIndex].Capacity}."
            );

        var alphaType = frameInfo.Premul ? BitmapAlphaType.Premul : BitmapAlphaType.Unpremul;
        int rowBytes = checked(frameInfo.Width * bytesPerPixel);
        SharedMemoryBuffer sharedBuffer = _videoBuffers[bufferIndex];

        // Wrap shared memory zero-copy via InstallPixels when this double-buffer slot is free AND the other
        // slot is not also held, guaranteeing at least one slot remains writable if a caller retains a frame.
        if (
            Volatile.Read(ref _slotLeaseActive[1 - bufferIndex]) == 0
            && Interlocked.CompareExchange(ref _slotLeaseActive[bufferIndex], 1, 0) == 0
        )
        {
            unsafe
            {
                if (sharedBuffer.TryAcquireLease(out byte* ptr))
                {
                    try
                    {
                        return Bitmap.WrapExternalMemory(
                            (IntPtr)ptr,
                            frameInfo.Width,
                            frameInfo.Height,
                            rowBytes,
                            colorType,
                            alphaType,
                            colorSpace,
                            () =>
                            {
                                try
                                {
                                    sharedBuffer.ReleaseLease();
                                }
                                finally
                                {
                                    Volatile.Write(ref _slotLeaseActive[bufferIndex], 0);
                                }
                            }
                        );
                    }
                    catch
                    {
                        sharedBuffer.ReleaseLease();
                        Volatile.Write(ref _slotLeaseActive[bufferIndex], 0);
                        throw;
                    }
                }
            }

            Volatile.Write(ref _slotLeaseActive[bufferIndex], 0);
        }

        var bmp = Bitmap.CreateUninitialized(frameInfo.Width, frameInfo.Height, colorType, alphaType, colorSpace);
        if (bmp.ByteCount != expected)
        {
            bmp.Dispose();
            throw new InvalidOperationException(
                $"Allocated bitmap byte count {bmp.ByteCount} does not match expected frame size {expected}."
            );
        }

        try
        {
            // Read into the bitmap's own span, and dispose the bitmap if Read throws so it doesn't leak.
            sharedBuffer.Read(bmp.GetPixelSpan());
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    private static (BitmapColorType ColorType, BitmapColorSpace ColorSpace, int BytesPerPixel) GetFrameFormat(
        ProvideFrameMessage frameInfo
    )
    {
        // The host always sends the frame's color type, which the guards and the bitmap are built from.
        if (frameInfo.ColorType < 0 || !Enum.IsDefined((BitmapColorType)frameInfo.ColorType))
            throw new InvalidOperationException($"Frame has no valid color type ({frameInfo.ColorType}).");

        var colorType = (BitmapColorType)frameInfo.ColorType;
        BitmapColorSpace colorSpace = frameInfo is { TransferFn: { } transferFn, ToXyzD50: { } toXyzD50 }
            ? IpcColorSpace.FromArrays(transferFn, toXyzD50)
            : ColorSpaceFor(colorType);
        return (colorType, colorSpace, BytesPerPixelOf(colorType));
    }

    private static readonly ConcurrentDictionary<BitmapColorType, int> s_bytesPerPixelCache = new();

    private static int BytesPerPixelOf(BitmapColorType colorType) =>
        s_bytesPerPixelCache.GetOrAdd(colorType, static ct =>
        {
            using var probe = new Bitmap(1, 1, ct, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
            return probe.BytesPerPixel;
        });

    // A frame whose message names no color space.
    private static BitmapColorSpace ColorSpaceFor(BitmapColorType colorType)
    {
        // Beutl's render-target frames are linear float; integer formats (SDR and 16-bit integer
        // HDR alike) are sRGB-encoded.
        return
            colorType
                is BitmapColorType.RgbaF16
                    or BitmapColorType.RgbaF16Clamped
                    or BitmapColorType.RgbaF32
                    or BitmapColorType.AlphaF16
                    or BitmapColorType.RgF16
                    or BitmapColorType.RgbF16F16F16x
                    or BitmapColorType.RF16
            ? BitmapColorSpace.LinearSrgb
            : BitmapColorSpace.Srgb;
    }

    // Test-only probe: lets a Dispose test wait until the in-flight prefetch has actually faulted before
    // dropping it, so the faulted-task path is exercised deterministically without a sleep.
    internal bool IsPrefetchFaultedForTest() => _prefetch.IsFaulted;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // Don't wait on a prefetch whose connection may be closing; only observe its fault. Unlike a sample
        // prefetch, a successful frame prefetch holds nothing to release.
        _prefetch
            .Detach()
            ?.ContinueWith(
                static t =>
                {
                    _ = t.Exception;
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
    }
}
