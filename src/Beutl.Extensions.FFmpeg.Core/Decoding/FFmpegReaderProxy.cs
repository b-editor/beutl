using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Beutl.Audio;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg.Decoding;

public sealed class FFmpegReaderProxy : MediaReader, IIdleSuspendableReader
{
    private readonly ILogger _logger = Log.CreateLogger<FFmpegReaderProxy>();
    private readonly OpenFileResponse _openResponse;
    private readonly Func<(IpcConnection Connection, OpenFileResponse Response)>? _reopen;
    private readonly FFmpegReaderIdleTracker? _idleTracker;
    // Serializes reads with suspension and disposal, which replace the worker reader and its buffers.
    private readonly Lock _gate = new();
    private IpcConnection _connection;
    private int _readerId;
    private string? _videoShmName;
    private string? _audioShmName;
    private long _audioBufferSize;
    private SharedMemoryBuffer? _videoBuffer;
    private SharedMemoryBuffer? _audioBuffer;
    private BitmapColorSpace? _colorSpace;
    private int _ringSlotCount;
    private long _ringSlotSize;
    private volatile bool _suspended;
    private volatile bool _closeRequested;
    private volatile bool _closed;
    private bool _streamsChanged;
    private bool _reopenFailing;
    private Task? _pendingClose;
    private long _memoryBytes;
    private long _lastAccessTicks = Environment.TickCount64;

    internal FFmpegReaderProxy(
        IpcConnection connection,
        int readerId,
        OpenFileResponse openResponse,
        Func<(IpcConnection Connection, OpenFileResponse Response)>? reopen = null,
        FFmpegReaderIdleTracker? idleTracker = null)
    {
        _connection = connection;
        _readerId = readerId;
        _openResponse = openResponse;
        _reopen = reopen;
        _videoShmName = openResponse.VideoSharedMemoryName;
        _audioShmName = openResponse.AudioSharedMemoryName;
        _audioBufferSize = openResponse.AudioBufferSize;
        _memoryBytes = openResponse.VideoRingBufferSlotSize * openResponse.VideoRingBufferSlotCount;

        if (openResponse.HasVideo)
        {
            VideoInfo = ToVideoInfo(openResponse);

            // リングバッファ情報
            _ringSlotCount = openResponse.VideoRingBufferSlotCount;
            _ringSlotSize = openResponse.VideoRingBufferSlotSize;
        }

        if (openResponse.HasAudio)
        {
            var ai = openResponse;
            AudioInfo = new AudioStreamInfo(
                ai.AudioCodecName ?? "Unknown",
                new Rational(ai.AudioDurationNum, ai.AudioDurationDen),
                ai.AudioSampleRate,
                ai.AudioNumChannels)
            {
                ChannelLayout = new AudioChannelLayout(ai.AudioNumChannels, (AudioSpeakers)ai.AudioSpeakerMask)
            };
        }

        // Only video readers hold a decoder and ring buffer worth releasing while idle.
        if (openResponse.HasVideo && reopen != null && idleTracker != null)
        {
            _idleTracker = idleTracker;
            idleTracker.Track(this);
        }
    }

    public override VideoStreamInfo VideoInfo => field ?? throw new Exception("The stream does not exist.");

    public override AudioStreamInfo AudioInfo => field ?? throw new Exception("The stream does not exist.");

    public override bool HasVideo => _openResponse.HasVideo;

    public override bool HasAudio => _openResponse.HasAudio;

    internal override bool HasAudioStream => _openResponse.HasAudio || _openResponse.HasAudioStream;

    internal bool IsSuspended => _suspended;

    internal int ReaderId => _readerId;

    // How long a read waits for the worker to close a suspended reader before logging that it is still waiting.
    internal TimeSpan CloseWarningDelay { get; init; } = TimeSpan.FromSeconds(5);

    // How long a request waits for the worker before the worker counts as gone, like one that exited.
    internal TimeSpan RequestTimeout { get; init; } = FFmpegWorkerRequests.DefaultTimeout;

    long IIdleSuspendableReader.LastAccessTicks => Volatile.Read(ref _lastAccessTicks);

    long IIdleSuspendableReader.MemoryBytes => Volatile.Read(ref _memoryBytes);

    bool IIdleSuspendableReader.IsSuspended => _suspended;

    bool IIdleSuspendableReader.TrySuspend(long expectedLastAccessTicks)
    {
        if (_reopen == null || !_gate.TryEnter())
            return false;

        try
        {
            if (_closeRequested || _closed || _suspended
                || Volatile.Read(ref _lastAccessTicks) != expectedLastAccessTicks)
            {
                return false;
            }

            _pendingClose = CloseWorkerReader(_connection, _readerId);
            _videoBuffer?.Dispose();
            _videoBuffer = null;
            _audioBuffer?.Dispose();
            _audioBuffer = null;
            _suspended = true;
            _logger.LogDebug("Suspended idle FFmpeg reader {ReaderId}", _readerId);
            return true;
        }
        finally
        {
            _gate.Exit();
            CloseIfRequested();
        }
    }

    public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        => ReadVideoThumbnail(frame, allowKeyframe: false, out image);

    public override bool ReadVideoThumbnail(int frame, bool allowKeyframe, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        try
        {
            lock (_gate)
            {
                try
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        if (!TryResume())
                        {
                            image = null;
                            return false;
                        }

                        try
                        {
                            return ReadVideoCore(frame, allowKeyframe, out image);
                        }
                        catch (WorkerLostException lost)
                        {
                            OnWorkerLost(lost.Cause, attempt);
                        }
                    }
                }
                finally
                {
                    MarkAccessed();
                }
            }
        }
        finally
        {
            CloseIfRequested();
        }
    }

    internal override long? FindVideoEnd(int frame, long limit, CancellationToken cancellationToken)
    {
        if (!HasVideo || !_openResponse.CanFindVideoEnd || limit <= 0)
            return null;

        try
        {
            lock (_gate)
            {
                try
                {
                    bool restarted = false;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ReadVideoResponse response;
                        for (int attempt = 1; ; attempt++)
                        {
                            if (!TryResume())
                                return null;

                            try
                            {
                                response = Request<ReadVideoRequest, ReadVideoResponse>(
                                    MessageType.ReadVideo, MessageType.ReadVideoResult,
                                    new ReadVideoRequest { ReaderId = _readerId, Frame = frame, FindVideoEndLimit = limit });
                                break;
                            }
                            catch (WorkerLostException lost)
                            {
                                OnWorkerLost(lost.Cause, attempt);
                            }
                        }

                        // A seek that landed where nothing decodes says nothing about the stream, so start over
                        // from its beginning.
                        if (response.VideoEnd is null && frame > 0 && !restarted)
                        {
                            restarted = true;
                            frame = 0;
                            continue;
                        }

                        if (!response.VideoEndPending || response.VideoEnd is not { } next)
                            return response.VideoEnd;
                        if (next >= limit || next > int.MaxValue)
                            return limit;
                        if (next <= frame)
                            return null;

                        frame = (int)next;
                    }
                }
                finally
                {
                    MarkAccessed();
                }
            }
        }
        finally
        {
            CloseIfRequested();
        }
    }

    private unsafe bool ReadVideoCore(int frame, bool allowKeyframe, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        var request = new ReadVideoRequest { ReaderId = _readerId, Frame = frame, AllowKeyframe = allowKeyframe };
        var response = Request<ReadVideoRequest, ReadVideoResponse>(
            MessageType.ReadVideo, MessageType.ReadVideoResult, request);

        // Apply ring-buffer resize metadata even if decoding failed after a resize, so subsequent
        // responses with SharedMemoryName == null do not read against the stale smaller buffer.
        UpdateVideoRingBufferMetadata(response);
        if (response.SharedMemoryName != null)
            EnsureVideoBuffer(response.SharedMemoryName);

        if (!response.Success)
        {
            image = null;
            return false;
        }

        // Ensure the initial ring buffer is mapped when no resize occurred.
        EnsureVideoBuffer(null);

        // 色空間情報は差分送信: Worker側から送られた場合のみキャッシュを更新
        if (response.TransferFn != null && response.ToXyzD50 != null)
        {
            _colorSpace = BuildColorSpaceFromArrays(response.TransferFn, response.ToXyzD50);
        }
        var colorSpace = _colorSpace ?? BitmapColorSpace.Srgb;

        long readOffset = response.SlotDataOffset;
        if (response.Width <= 0 || response.Height <= 0 || response.BytesPerPixel is not (4 or 8) || readOffset < 0)
        {
            throw new InvalidOperationException(
                $"Video response has invalid geometry or offset: " +
                $"{response.Width}x{response.Height}, {response.BytesPerPixel} bytes/pixel, offset {readOffset}.");
        }

        long rowBytesLong = (long)response.Width * response.BytesPerPixel;
        if (rowBytesLong > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"Video response row stride exceeds maximum supported size: {response.Width} * {response.BytesPerPixel}.");
        }

        int rowBytes = (int)rowBytesLong;
        long frameBytes;
        long endOffset;
        try
        {
            frameBytes = checked((long)response.Height * rowBytes);
            endOffset = checked(readOffset + frameBytes);
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException(
                $"Video response frame bounds overflow: offset {readOffset}, {response.Width}x{response.Height}, {response.BytesPerPixel} bytes/pixel.",
                ex);
        }

        var buffer = _videoBuffer!;
        if (endOffset > buffer.Capacity)
        {
            throw new InvalidOperationException(
                $"Video response frame exceeds shared memory capacity: " +
                $"offset {readOffset} + {frameBytes} bytes > {buffer.Capacity} bytes.");
        }

        bool isHdr = response.BytesPerPixel == 8;
        var colorType = isHdr ? BitmapColorType.Rgba16161616 : BitmapColorType.Bgra8888;

        // ゼロコピー: 共有メモリを直接ポインタで参照するBitmapを作成
        byte* ptr = buffer.AcquirePointer();
        try
        {
            var bmp = new Bitmap(
                (IntPtr)(ptr + readOffset), response.Width, response.Height, rowBytes,
                colorType, BitmapAlphaType.Unpremul, colorSpace);

            image = Ref<Bitmap>.Create(bmp, onRelease: buffer.ReleasePointer);
            return true;
        }
        catch
        {
            buffer.ReleasePointer();
            throw;
        }
    }

    private void UpdateVideoRingBufferMetadata(ReadVideoResponse response)
    {
        if (!response.RingBufferSlotSize.HasValue && !response.RingBufferSlotCount.HasValue)
            return;

        long slotSize = response.RingBufferSlotSize ?? _ringSlotSize;
        int slotCount = response.RingBufferSlotCount ?? _ringSlotCount;
        if (slotSize <= 0 || slotCount <= 0)
        {
            throw new InvalidOperationException(
                $"Invalid video ring buffer geometry in response: slotSize={slotSize}, slotCount={slotCount}.");
        }

        long totalBytes;
        try
        {
            totalBytes = checked(slotSize * slotCount);
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException(
                $"Video ring buffer geometry overflows capacity: slotSize={slotSize}, slotCount={slotCount}.", ex);
        }

        _ringSlotSize = slotSize;
        _ringSlotCount = slotCount;
        Volatile.Write(ref _memoryBytes, totalBytes);
    }

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        if (!HasAudio)
        {
            sound = null;
            return false;
        }

        try
        {
            lock (_gate)
            {
                try
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        if (!TryResume())
                        {
                            sound = null;
                            return false;
                        }

                        int sampleRate = AudioInfo.SampleRate;
                        try
                        {
                            // SampleRate(1秒分)を超える場合はリクエストを分割
                            if (length > sampleRate)
                            {
                                return ReadAudioChunked(start, length, sampleRate, out sound);
                            }

                            return ReadAudioCore(start, length, out sound);
                        }
                        catch (WorkerLostException lost)
                        {
                            OnWorkerLost(lost.Cause, attempt);
                        }
                    }
                }
                finally
                {
                    MarkAccessed();
                }
            }
        }
        finally
        {
            CloseIfRequested();
        }
    }

    private unsafe bool ReadAudioCore(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        var request = new ReadAudioRequest { ReaderId = _readerId, Start = start, Length = length };
        var response = Request<ReadAudioRequest, ReadAudioResponse>(
            MessageType.ReadAudio, MessageType.ReadAudioResult, request);

        if (!response.Success)
        {
            sound = null;
            return false;
        }

        int channels = AudioInfo.ChannelLayout.ChannelCount;
        long expectedLength = (long)response.NumSamples * channels * sizeof(float);
        if (response.NumChannels != channels || response.NumSamples < 0 || response.NumSamples > length
            || response.DataLength != expectedLength)
        {
            throw new InvalidOperationException(
                $"Audio response does not match the requested {channels}-channel float buffer: " +
                $"{response.NumChannels} channels, {response.NumSamples} samples, {response.DataLength} bytes.");
        }

        // EOF needs no shared-memory mapping (a zero-length mapping is not valid on every platform).
        if (response.NumSamples == 0)
        {
            sound = new AudioBuffer(response.SampleRate, channels, 0);
            return true;
        }

        EnsureAudioBuffer(response.DataLength);

        // Copied out, because the worker reuses the shared memory for the next read.
        var buffer = _audioBuffer!;
        byte* ptr = buffer.AcquirePointer();
        try
        {
            var audio = new AudioBuffer(response.SampleRate, channels, response.NumSamples);
            AudioConversion.Deinterleave(new ReadOnlySpan<float>(ptr, checked(response.NumSamples * channels)), audio);
            sound = audio;
            return true;
        }
        finally
        {
            buffer.ReleasePointer();
        }
    }

    private bool ReadAudioChunked(int start, int length, int chunkSize, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        int channels = AudioInfo.ChannelLayout.ChannelCount;
        var scratch = new AudioBuffer(AudioInfo.SampleRate, channels, length);
        try
        {
            int offset = 0;
            while (offset < length)
            {
                int currentChunk = Math.Min(chunkSize, length - offset);

                if (!ReadAudioCore(start + offset, currentChunk, out AudioBuffer? chunk))
                {
                    // A genuine failure (IPC error / disposed) aborts the whole request.
                    scratch.Dispose();
                    sound = null;
                    return false;
                }

                using (chunk)
                {
                    // SampleCount == 0 is the ReadAudio end-of-stream signal: stop without advancing
                    // offset and report exactly the frames decoded so far.
                    if (chunk.SampleCount == 0)
                        break;

                    chunk.CopyTo(scratch, offset);
                    offset += chunk.SampleCount;
                }
            }

            if (offset == length)
            {
                sound = scratch;
            }
            else
            {
                // Trim the trailing over-allocation so callers see the real decoded length
                // (SampleCount == offset), not a zero-filled tail.
                var trimmed = new AudioBuffer(AudioInfo.SampleRate, channels, offset);
                scratch.CopyTo(trimmed, 0, offset);
                scratch.Dispose();
                sound = trimmed;
            }
            return true;
        }
        catch
        {
            scratch.Dispose();
            throw;
        }
    }

    // Never waits for the gate: disposal runs on UI and render paths, and a read holding the gate can wait
    // on the worker for as long as a decode takes. A read or sweep holding it closes the reader on release.
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closeRequested = true;
            _idleTracker?.Untrack(this);
            CloseIfRequested();
        }

        base.Dispose(disposing);
    }

    // Called after every release of the gate. Dispose sets _closeRequested before trying the gate, so if
    // its TryEnter fails, the holder at that moment observes the request here once it lets go.
    private void CloseIfRequested()
    {
        if (!_closeRequested || _closed || !_gate.TryEnter())
            return;

        try
        {
            if (_closed)
                return;

            _closed = true;
            if (!_suspended)
                CloseWorkerReader(_connection, _readerId);

            _videoBuffer?.Dispose();
            _videoBuffer = null;
            _audioBuffer?.Dispose();
            _audioBuffer = null;

            // Again under the gate, after any resume that registered the reader while Dispose ran.
            _idleTracker?.Untrack(this);
        }
        finally
        {
            _gate.Exit();
        }
    }

    private void MarkAccessed()
    {
        Volatile.Write(ref _lastAccessTicks, Environment.TickCount64);
    }

    // Returns false when the reader cannot produce media: it was disposed, a suspended reader cannot be
    // reopened, or the file was replaced while suspended (callers keep VideoInfo/AudioInfo from the first
    // open, so frames of a file with other stream properties would be read at the wrong positions).
    private bool TryResume()
    {
        if (_closeRequested || _closed || _streamsChanged)
            return false;

        if (!_suspended)
            return true;

        // A read right after the sweep would otherwise open the new decoder while the worker still holds
        // the old one, the very allocation suspension exists to avoid under memory pressure.
        // Returning false instead would drop this frame (an export saves it without the clip). The close
        // finishes once the worker's in-flight decode does, or fails with the connection or after RequestTimeout.
        if (_pendingClose is { } close)
        {
            if (!close.Wait(CloseWarningDelay))
            {
                _logger.LogWarning("Waiting for the worker to close FFmpeg reader {ReaderId} before reopening it", _readerId);
                close.Wait();
            }

            _pendingClose = null;
        }

        IpcConnection connection;
        OpenFileResponse response;
        try
        {
            (connection, response) = _reopen!();
        }
        catch (Exception ex)
        {
            // Stay suspended so a later read retries (e.g. once a moved file is back); a read runs every
            // frame, so only the first failure in a row is logged.
            if (!_reopenFailing)
                _logger.LogWarning(ex, "Failed to reopen suspended FFmpeg reader {ReaderId}", _readerId);

            _reopenFailing = true;
            return false;
        }

        _reopenFailing = false;
        if (!HasSameStreams(_openResponse, response))
        {
            CloseWorkerReader(connection, response.ReaderId);
            _streamsChanged = true;
            _logger.LogWarning(
                "The media file of FFmpeg reader {ReaderId} changed its streams while the reader was suspended; it no longer returns media",
                _readerId);
            return false;
        }

        _connection = connection;
        _readerId = response.ReaderId;
        _videoShmName = response.VideoSharedMemoryName;
        _audioShmName = response.AudioSharedMemoryName;
        _audioBufferSize = response.AudioBufferSize;
        if (response.HasVideo)
        {
            _ringSlotCount = response.VideoRingBufferSlotCount;
            _ringSlotSize = response.VideoRingBufferSlotSize;
            Volatile.Write(ref _memoryBytes, _ringSlotSize * _ringSlotCount);
        }

        // The tracker drops suspended readers, so clear the flag before registering again.
        _suspended = false;
        _idleTracker?.Track(this);
        _logger.LogDebug("Resumed FFmpeg reader as {ReaderId}", _readerId);
        return true;
    }

    internal static bool HasSameStreams(OpenFileResponse original, OpenFileResponse reopened)
    {
        if (original.HasVideo != reopened.HasVideo || original.HasAudio != reopened.HasAudio)
            return false;

        // The proxy's VideoInfo is what readers see, so a field added to it is compared without another line here.
        if (original.HasVideo && ToVideoInfo(original) != ToVideoInfo(reopened))
            return false;

        return !original.HasAudio
            || (original.AudioCodecName == reopened.AudioCodecName
                && original.AudioSampleRate == reopened.AudioSampleRate
                && original.AudioNumChannels == reopened.AudioNumChannels
                && original.AudioSpeakerMask == reopened.AudioSpeakerMask
                && original.AudioDurationNum == reopened.AudioDurationNum
                && original.AudioDurationDen == reopened.AudioDurationDen);
    }

    private static VideoStreamInfo ToVideoInfo(OpenFileResponse response) => new(
        response.VideoCodecName ?? "Unknown",
        response.VideoNumFrames,
        new PixelSize(response.VideoWidth, response.VideoHeight),
        new Rational(response.FrameRateNum, response.FrameRateDen))
    {
        Duration = new Rational(response.DurationNum, response.DurationDen),
        ColorTags = response.VideoColorTags,
        HasIccProfile = response.VideoHasIccProfile,
        DetectedFieldOrder = response.DetectedFieldOrder,
        DeinterlaceStatus = response.DeinterlaceStatus,
    };

    // The returned task never faults; the worker answers only after disposing the reader.
    private Task CloseWorkerReader(IpcConnection connection, int readerId)
        => FFmpegWorkerRequests.CloseReader(connection, readerId, RequestTimeout);

    private TResponse Request<TRequest, TResponse>(MessageType requestType, MessageType responseType, TRequest payload)
    {
        try
        {
            return FFmpegWorkerRequests.Send<TRequest, TResponse>(
                _connection, requestType, responseType, payload, RequestTimeout);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException
            or TimeoutException)
        {
            throw new WorkerLostException(ex);
        }
    }

    // Called under the gate when a read found the worker gone. The host starts a new worker on the next open, but
    // a reader keeps the connection it was opened on, so suspend this one for TryResume to reopen it there, and
    // read once more. A reader that cannot be reopened, or that loses the worker again on the second attempt,
    // fails the read as before; once suspended, it reopens on its next read.
    private void OnWorkerLost(Exception cause, int attempt)
    {
        if (_reopen == null)
            ExceptionDispatchInfo.Throw(cause);

        _logger.LogWarning(cause, "Lost the FFmpeg worker of reader {ReaderId}; reopening the reader", _readerId);

        // A worker that exited took the reader along, but one that stopped answering may close it once its read
        // in progress finishes. The reopen does not wait for that close, which may never come.
        if (cause is TimeoutException)
            CloseWorkerReader(_connection, _readerId);

        _videoBuffer?.Dispose();
        _videoBuffer = null;
        _audioBuffer?.Dispose();
        _audioBuffer = null;
        _suspended = true;
        // TryResume tracks the reader again once it reopens.
        _idleTracker?.Untrack(this);

        if (attempt > 1)
            ExceptionDispatchInfo.Throw(cause);
    }

    private void EnsureVideoBuffer(string? newShmName)
    {
        bool nameChanged = newShmName != null && !string.Equals(newShmName, _videoShmName, StringComparison.Ordinal);
        if (nameChanged)
            _videoShmName = newShmName;

        // A video reader always has a ring buffer, so the whole ring is mapped.
        if (_ringSlotSize <= 0 || _ringSlotCount <= 0)
        {
            throw new InvalidOperationException(
                $"Invalid video ring buffer geometry: slotSize={_ringSlotSize}, slotCount={_ringSlotCount}.");
        }

        long requiredCapacity;
        try
        {
            requiredCapacity = checked(_ringSlotSize * _ringSlotCount);
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException(
                $"Video ring buffer geometry overflows capacity: slotSize={_ringSlotSize}, slotCount={_ringSlotCount}.", ex);
        }

        if (!nameChanged && _videoBuffer != null && _videoBuffer.Capacity >= requiredCapacity)
            return;

        _videoBuffer?.Dispose();
        _videoBuffer = null;
        string shmName = _videoShmName
            ?? throw new InvalidOperationException("Video shared memory name not provided");
        _videoBuffer = SharedMemoryBuffer.Open(shmName, requiredCapacity);
        // The worker mapped the buffer when it created it, so both ends hold it now; a worker killed from here on leaves
        // nothing behind. Each name is opened once: a larger ring buffer gets a new name, and a resumed reader new ones.
        _videoBuffer.UnlinkBacking();
    }

    private void EnsureAudioBuffer(int requiredSize)
    {
        if (_audioBuffer != null && _audioBuffer.Capacity >= requiredSize)
            return;

        _audioBuffer?.Dispose();
        _audioBuffer = null;
        string shmName = _audioShmName
            ?? throw new InvalidOperationException("Audio shared memory name not provided");
        // A worker that gives its buffer's size has it mapped whole, and no later read needs to open it by name again.
        // Only then is its name removed, since an older worker's buffer is opened again to read more than before.
        bool mappedWhole = _audioBufferSize >= requiredSize;
        _audioBuffer = SharedMemoryBuffer.Open(shmName, mappedWhole ? _audioBufferSize : requiredSize);
        if (mappedWhole)
            _audioBuffer.UnlinkBacking();
    }

    private static BitmapColorSpace BuildColorSpaceFromArrays(float[] transferFn, float[] toXyzD50)
    {
        if (transferFn.Length < 7 || toXyzD50.Length < 9)
            return BitmapColorSpace.Srgb;

        var fn = new BitmapColorSpaceTransferFn
        {
            G = transferFn[0],
            A = transferFn[1],
            B = transferFn[2],
            C = transferFn[3],
            D = transferFn[4],
            E = transferFn[5],
            F = transferFn[6]
        };
        var xyz = BitmapColorSpaceXyz.Create(toXyzD50);

        return BitmapColorSpace.CreateRgb(fn, xyz);
    }

    // The worker serving this reader is gone: it exited, which faults the connection (an IOException, or an
    // ObjectDisposedException or a cancellation once the host disposed it), or it did not answer in time.
    private sealed class WorkerLostException(Exception cause) : Exception(cause.Message, cause)
    {
        public Exception Cause => InnerException!;
    }
}
