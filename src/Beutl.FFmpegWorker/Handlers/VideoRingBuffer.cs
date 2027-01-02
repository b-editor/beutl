using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegWorker.Decoding;
using Beutl.Media;

namespace Beutl.FFmpegWorker.Handlers;

internal struct RingBufferReadResult
{
    public bool Success;
    public long SlotDataOffset;
    public int Width;
    public int Height;
    public int BytesPerPixel;
    public string? NewSharedMemoryName;
    public long NewSlotSize;
    public int NewSlotCount;
    public float[]? TransferFn;
    public float[]? ToXyzD50;
}

internal sealed class VideoRingBuffer : IDisposable
{
    private readonly int _slotCount;
    private long _slotSize;
    private readonly int[] _slotFrameNumbers;
    private readonly SlotMetadata[] _slots;
    private int _nextWriteSlot;
    private int _lastServedSlot = -1;
    private int _lastRequestedFrame = -1;
    private int _prefetchStep;
    private bool _allowKeyframe;
    private bool _hasUnannouncedResize;

    // 色空間キャッシュ
    private BitmapColorSpace? _lastColorSpace;
    private float[]? _lastTransferFn;
    private float[]? _lastToXyzD50;

    // プリフェッチ制御
    private CancellationTokenSource? _prefetchCts;
    private Task? _prefetchTask;
    private readonly ManualResetEventSlim _prefetchSignal = new(false);

    // 外部依存
    private readonly FFmpegReader _reader;
    private readonly int _readerId;
    private readonly SemaphoreSlim _readerLock;
    private readonly Func<int> _nextShmGeneration;

    public SharedMemoryBuffer VideoBuffer { get; private set; }

    // Test-only hook (null and inert in production): overrides SharedMemoryBuffer.Create on resize.
    internal Func<string, long, SharedMemoryBuffer>? CreateSharedMemoryForTest { get; set; }

    public VideoRingBuffer(
        int slotCount, long slotSize, SharedMemoryBuffer videoBuffer,
        FFmpegReader reader, int readerId,
        SemaphoreSlim readerLock, Func<int> nextShmGeneration)
    {
        _slotCount = slotCount;
        _slotSize = slotSize;
        VideoBuffer = videoBuffer;
        _reader = reader;
        _readerId = readerId;
        _readerLock = readerLock;
        _nextShmGeneration = nextShmGeneration;
        _slotFrameNumbers = new int[slotCount];
        _slots = new SlotMetadata[slotCount];
        Array.Fill(_slotFrameNumbers, -1);
    }

    // フレームを読み取る。ReaderLockを内部で取得・解放する。
    public RingBufferReadResult ReadFrame(int frame, bool allowKeyframe = false)
    {
        _readerLock.Wait();
        try
        {
            if (_allowKeyframe != allowKeyframe)
            {
                InvalidateAllSlots();
                _allowKeyframe = allowKeyframe;
            }

            _prefetchStep = FFmpegSeekDecision.GetPrefetchStep(_lastRequestedFrame, frame, _prefetchStep);
            _lastRequestedFrame = frame;
            int hitSlot = FindSlot(frame);
            if (hitSlot >= 0)
                return HandleCacheHit(hitSlot);

            return HandleCacheMiss(frame);
        }
        finally
        {
            _readerLock.Release();
        }
    }

    public void InvalidateAllSlots()
    {
        for (int i = 0; i < _slotFrameNumbers.Length; i++)
        {
            _slotFrameNumbers[i] = -1;
            _slots[i] = default;
        }

        _nextWriteSlot = 0;
        _lastServedSlot = -1;
    }

    // ReaderLockを保持せずにプリフェッチを停止する。
    public void StopPrefetch()
    {
        if (_prefetchCts != null)
        {
            _prefetchCts.Cancel();
            try { _prefetchTask?.Wait(); }
            catch (AggregateException) { }
            _prefetchCts.Dispose();
            _prefetchCts = null;
            _prefetchTask = null;
        }
    }

    public void Dispose()
    {
        StopPrefetch();
        _prefetchSignal.Dispose();
        VideoBuffer.Dispose();
    }

    private int FindSlot(int frame)
    {
        for (int i = 0; i < _slotFrameNumbers.Length; i++)
        {
            if (_slotFrameNumbers[i] == frame)
                return i;
        }

        return -1;
    }

    private RingBufferReadResult HandleCacheHit(int hitSlot)
    {
        ref var slotMeta = ref _slots[hitSlot];
        _lastServedSlot = hitSlot;

        // 色空間情報
        bool colorSpaceChanged = UpdateColorSpaceCache(slotMeta.ColorSpace);

        // プリフェッチ再開シグナル
        if (_prefetchTask == null)
            StartPrefetch();
        else
            _prefetchSignal.Set();

        var result = new RingBufferReadResult
        {
            Success = true,
            SlotDataOffset = hitSlot * _slotSize,
            Width = slotMeta.Width,
            Height = slotMeta.Height,
            BytesPerPixel = slotMeta.BytesPerPixel,
            TransferFn = colorSpaceChanged ? _lastTransferFn : null,
            ToXyzD50 = colorSpaceChanged ? _lastToXyzD50 : null,
        };
        AttachPendingResize(ref result);
        return result;
    }

    private RingBufferReadResult HandleCacheMiss(int frame)
    {
        // プリフェッチ停止
        StopPrefetchUnderLock();

        // ロック一時解放中にプリフェッチがこのフレームをデコードした可能性があるため再確認
        int hitSlot = FindSlot(frame);
        if (hitSlot >= 0)
            return HandleCacheHit(hitSlot);

        // 共有メモリに直接デコード
        var frameInfo = DecodeToSlot(frame, out int writeSlot, out long offset);
        if (frameInfo == null)
        {
            StartPrefetch();
            var failed = new RingBufferReadResult { Success = false };
            AttachPendingResize(ref failed);
            return failed;
        }

        var fi = frameInfo.Value;

        // 色空間情報
        bool colorSpaceChanged = UpdateColorSpaceCache(fi.ColorSpace);

        // スロットメタデータ更新
        CommitSlot(writeSlot, frame, fi);
        _lastServedSlot = writeSlot;

        // プリフェッチ開始
        StartPrefetch();

        var result = new RingBufferReadResult
        {
            Success = true,
            SlotDataOffset = offset,
            Width = fi.Width,
            Height = fi.Height,
            BytesPerPixel = fi.BytesPerPixel,
            TransferFn = colorSpaceChanged ? _lastTransferFn : null,
            ToXyzD50 = colorSpaceChanged ? _lastToXyzD50 : null,
        };
        AttachPendingResize(ref result);
        return result;
    }

    // Call with ReaderLock held.
    private void AttachPendingResize(ref RingBufferReadResult result)
    {
        if (!_hasUnannouncedResize)
            return;

        result.NewSharedMemoryName = VideoBuffer.Name;
        result.NewSlotSize = _slotSize;
        result.NewSlotCount = _slotCount;
        _hasUnannouncedResize = false;
    }

    // Call with ReaderLock held.
    private bool UpdateColorSpaceCache(BitmapColorSpace colorSpace)
    {
        bool colorSpaceChanged = _lastColorSpace != colorSpace;
        _lastColorSpace = colorSpace;
        if (colorSpaceChanged)
        {
            (_lastTransferFn, _lastToXyzD50) = IpcColorSpace.ToArrays(colorSpace);
        }

        return colorSpaceChanged;
    }

    // Call with ReaderLock held.
    private void CommitSlot(int slot, int frame, VideoFrameInfo info)
    {
        _slots[slot] = SlotMetadata.FromFrameInfo(info);
        _slotFrameNumbers[slot] = frame;
        _nextWriteSlot = (slot + 1) % _slotCount;
    }

    // ReaderLock保持下で呼ぶこと。
    private unsafe VideoFrameInfo? DecodeToSlot(
        int frame, out int writeSlot, out long offset)
    {
        writeSlot = _nextWriteSlot;
        offset = writeSlot * _slotSize;

        byte* ptr = VideoBuffer.AcquirePointer();
        try
        {
            var destination = new Span<byte>(ptr + offset, checked((int)_slotSize));

            if (_reader.ReadVideo(frame, destination, out var frameInfo, _allowKeyframe))
                return frameInfo;

            // バッファが小さい場合リサイズして再試行
            if (frameInfo.DataLength > _slotSize)
            {
                long newSlotSize = checked((long)frameInfo.DataLength + 64);
                int newSlotLength = checked((int)newSlotSize);
                long totalSize = checked(newSlotSize * _slotCount);
                int gen = _nextShmGeneration();
                string candidateShmName = $"beutl-ffmpeg-video-{Environment.ProcessId}-{_readerId}-{gen}-{Guid.NewGuid():N}";
                SharedMemoryBuffer newBuffer = CreateSharedMemoryForTest is { } createForTest
                    ? createForTest(candidateShmName, totalSize)
                    : SharedMemoryBuffer.Create(candidateShmName, totalSize);

                SharedMemoryBuffer oldBuffer = VideoBuffer;
                oldBuffer.ReleasePointer();
                ptr = null;
                VideoBuffer = newBuffer;
                _slotSize = newSlotSize;
                _hasUnannouncedResize = true;
                oldBuffer.Dispose();
                InvalidateAllSlots();

                writeSlot = 0;
                offset = 0;

                ptr = VideoBuffer.AcquirePointer();
                destination = new Span<byte>(ptr + offset, newSlotLength);

                if (_reader.ReadVideo(frame, destination, out frameInfo, _allowKeyframe))
                    return frameInfo;
            }

            return null;
        }
        finally
        {
            if (ptr != null)
                VideoBuffer.ReleasePointer();
        }
    }

    // ReaderLock保持下で呼ぶこと。ロックを一時解放してプリフェッチスレッドの終了を待つ。
    private void StopPrefetchUnderLock()
    {
        if (_prefetchCts != null)
        {
            _prefetchCts.Cancel();

            // ロックを一時解放してプリフェッチスレッドの終了を待つ
            _readerLock.Release();
            try { _prefetchTask?.Wait(); }
            catch (AggregateException) { }
            _readerLock.Wait();

            _prefetchCts.Dispose();
            _prefetchCts = null;
            _prefetchTask = null;
        }
    }

    // ReaderLock保持下で呼ぶこと。
    private void StartPrefetch()
    {
        if (_slotCount == 1 || _prefetchStep == 0)
            return;

        _prefetchCts = new CancellationTokenSource();
        var ct = _prefetchCts.Token;
        _prefetchSignal.Reset();

        long totalFrames = _reader.HasVideo ? _reader.VideoInfo.NumFrames : 0;

        _prefetchTask = Task.Run(() =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    bool decodedAhead = false;
                    _readerLock.Wait(ct);
                    try
                    {
                        if (ct.IsCancellationRequested) break;
                        // Read the request, stride and slots together, after acquiring the lock:
                        // a foreground seek/rate change may have arrived while we were waiting.
                        int maxAhead = _slotCount - 1;
                        int cachedAhead = CountCachedAhead(_lastRequestedFrame, maxAhead, _prefetchStep);
                        if (cachedAhead < maxAhead && FFmpegSeekDecision.HasPrefetchTarget(
                                _lastRequestedFrame, cachedAhead, totalFrames, out int nextFrame, _prefetchStep))
                        {
                            decodedAhead = TryPrefetchUnderLock(nextFrame);
                        }
                    }
                    finally
                    {
                        _readerLock.Release();
                    }

                    if (!decodedAhead)
                    {
                        // Full, paused, EOF or an undecodable frame: wait for another request.
                        _prefetchSignal.Wait(ct);
                        _prefetchSignal.Reset();
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                WorkerLog.Error("Prefetch error", ex);
            }
        }, ct);
    }

    private int CountCachedAhead(int baseFrame, int maxAhead, int step)
    {
        int cachedAhead = 0;
        for (int i = 1; i <= maxAhead; i++)
        {
            long frame = (long)baseFrame + (long)i * step;
            if (step > 0 && frame <= int.MaxValue && FindSlot((int)frame) >= 0)
                cachedAhead++;
            else
                break;
        }

        return cachedAhead;
    }

    // Call with ReaderLock held.
    private unsafe bool TryPrefetchUnderLock(int nextFrame)
    {
        // LastServedSlotを上書きしないようにする
        int writeSlot = _nextWriteSlot;
        if (writeSlot == _lastServedSlot)
        {
            writeSlot = (writeSlot + 1) % _slotCount;
        }

        long slotOffset = writeSlot * _slotSize;
        byte* pfPtr = VideoBuffer.AcquirePointer();
        try
        {
            var destination = new Span<byte>(pfPtr + slotOffset, (int)_slotSize);

            if (_reader.ReadVideo(nextFrame, destination, out var pfInfo))
            {
                CommitSlot(writeSlot, nextFrame, pfInfo);
                return true;
            }
        }
        finally
        {
            VideoBuffer.ReleasePointer();
        }

        return false;
    }

    internal struct SlotMetadata
    {
        public int Width;
        public int Height;
        public int BytesPerPixel;
        public BitmapColorSpace ColorSpace;

        public static SlotMetadata FromFrameInfo(VideoFrameInfo fi)
        {
            return new SlotMetadata
            {
                Width = fi.Width,
                Height = fi.Height,
                BytesPerPixel = fi.BytesPerPixel,
                ColorSpace = fi.ColorSpace
            };
        }
    }
}
