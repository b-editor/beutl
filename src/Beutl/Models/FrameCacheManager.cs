using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;
using Reactive.Bindings;

namespace Beutl.Models;

public sealed partial class FrameCacheManager : IDisposable
{
    private const int MaxPendingBackgroundAdds = 4;
    // How many of the latest invalidations a frame is checked against. A frame evaluated before more of them is dropped.
    internal const int RecentInvalidationCount = 64;

    private readonly SortedDictionary<int, CacheEntry> _entries = [];
    private readonly SortedSet<(bool IsKept, long Sequence, int Frame)> _evictionOrder = [];
    private readonly object _lock = new();
    private readonly Lock _pendingAddsLock = new();
    private readonly Queue<PendingCacheAdd> _pendingAdds = new(MaxPendingBackgroundAdds);
    private bool _backgroundWorkerRunning;
    private readonly ReadOnlyReactivePropertySlim<long> _maxSize;
    private readonly FrameCacheBudget? _budget;
    private long _size;
    private long _totalSize;
    private FrameCacheOptions _options;
    // How often frames were dropped because what they show has changed, and not to make room.
    private int _invalidations;
    // The latest invalidations, each in the slot of its count modulo the length.
    private readonly Invalidation[] _recentInvalidations = new Invalidation[RecentInvalidationCount];
    private long _blocksVersion;

    public event Action<ImmutableArray<CacheBlock>>? BlocksUpdated;

    internal event Action<BlocksUpdate>? BlocksUpdatedWithVersion;

    internal readonly record struct BlocksUpdate(ImmutableArray<CacheBlock> Blocks, long Version);

    /// <summary>Creates a frame cache for frames of <paramref name="frameSize"/>.</summary>
    /// <param name="maxSize">Cache budget in bytes. Must publish a value on subscribe.</param>
    /// <param name="budget">
    /// The process-wide budget this cache belongs to, or <see langword="null"/> for a cache with a
    /// budget of its own.
    /// </param>
    public FrameCacheManager(
        PixelSize frameSize,
        FrameCacheOptions options,
        IObservable<long> maxSize,
        FrameCacheBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(maxSize);
        FrameSize = frameSize;
        _options = options;
        _budget = budget;
        _maxSize = maxSize.ToReadOnlyReactivePropertySlim();
        budget?.Register(this);
    }

    /// <summary>
    /// Cache-entry format. Assigning options that change the stored representation drops every entry;
    /// mixing the two makes playback alternate between resolutions.
    /// </summary>
    public FrameCacheOptions Options
    {
        get => _options;
        set
        {
            // One lock: releasing it between the assignment and the invalidation lets a concurrent
            // TryGet return an entry encoded with the options it just replaced. The files are
            // dropped under the lock, but notifications are raised after releasing it.
            bool cleared = false;
            long version = 0;
            lock (_lock)
            {
                FrameCacheOptions old = _options;
                _options = value;

                if (!old.ProducesSameCacheData(value))
                {
                    ClearEntriesLocked();
                    version = ++_blocksVersion;
                    cleared = true;
                }
            }

            if (cleared)
            {
                NotifyBudgetChanged();
                PublishBlocks(CalculateBlocks(), version);
            }
        }
    }

    // 再生中のフレーム
    public int CurrentFrame { get; set; }

    // Whether frames are kept as they are shown. Those that Keep was asked for are kept, and given, either way.
    public bool IsEnabled { get; set; }

    public PixelSize FrameSize { get; }

    // The size of the frames that are rendered, before they are made smaller for the cache.
    internal PixelSize DeviceSize { get; init; }

    // What the scene has beyond this cache, or null for one whose frames are only in memory.
    internal SceneFrames? Frames { get; init; }

    internal long TotalByteCount
    {
        get
        {
            lock (_lock)
                return _totalSize;
        }
    }

    internal int Invalidations
    {
        get
        {
            lock (_lock)
                return _invalidations;
        }
    }

    public void Add(int frame, Ref<Bitmap> bitmap)
        => Add(frame, bitmap, default);

    // invalidations is what Invalidations gave before the frame was evaluated. When an invalidation since then dropped
    // this frame, it may show what that one replaced and is not added. Invalidations of other frames do not keep it out,
    // here or while it is encoded.
    internal void Add(int frame, Ref<Bitmap> bitmap, PreviewRenderDiagnostics diagnostics, int? invalidations = null)
        => Add(frame, bitmap, diagnostics, invalidations, always: false);

    // Adds a frame that was rendered to be played later, also while frames are not kept as they are shown.
    internal void Keep(int frame, Ref<Bitmap> bitmap, PreviewRenderDiagnostics diagnostics, int invalidations)
        => Add(frame, bitmap, diagnostics, invalidations, always: true);

    private void Add(int frame, Ref<Bitmap> bitmap, PreviewRenderDiagnostics diagnostics, int? invalidations, bool always)
    {
        if (!(IsEnabled || always) || _isDisposed) return;

        FrameCacheOptions options;
        int expectedInvalidations;
        lock (_lock)
        {
            if (_isDisposed || !(IsEnabled || always)) return;
            if (invalidations.HasValue && IsInvalidatedSince(frame, invalidations.Value)) return;
            expectedInvalidations = invalidations ?? _invalidations;
            options = _options;
        }

        // Run CPU format conversion and YUV compression outside _lock so TryGet/Clear/Delete never block on it.
        CachePayload payload = CacheEntry.Encode(bitmap, options);
        CachePayload? replacedPayload = null;
        bool notifyBudget = false;
        bool shouldAutoDelete = false;
        lock (_lock)
        {
            if (_isDisposed
                || !(IsEnabled || always)
                || !_options.ProducesSameCacheData(options)
                || IsInvalidatedSince(frame, expectedInvalidations))
            {
                replacedPayload = payload;
            }
            else if (_entries.TryGetValue(frame, out CacheEntry? old))
            {
                long oldBytes = old.ByteCount;
                if (old.IsLocked)
                {
                    // Locked pins an entry against eviction and deletion; it does not freeze the
                    // picture. Locked entries are excluded from _size (see Lock).
                    replacedPayload = old.ReplacePayload(payload, diagnostics);
                    old.IsKept |= always;
                }
                else
                {
                    _size -= oldBytes;
                    _evictionOrder.Remove(OrderOf(frame, old));
                    replacedPayload = old.ReplacePayload(payload, diagnostics);
                    old.IsKept |= always;
                    _size += old.ByteCount;
                    _evictionOrder.Add(OrderOf(frame, old));
                }

                long newBytes = old.ByteCount;
                _totalSize += newBytes - oldBytes;
                notifyBudget = _budget is not null;
                shouldAutoDelete = _budget is null && _size > _maxSize.Value;
            }
            else
            {
                var entry = new CacheEntry(payload, diagnostics) { IsKept = always };
                _size += entry.ByteCount;
                _totalSize += entry.ByteCount;
                _entries.Add(frame, entry);
                _evictionOrder.Add(OrderOf(frame, entry));
                notifyBudget = _budget is not null;
                shouldAutoDelete = _budget is null && _size > _maxSize.Value;
            }
        }

        replacedPayload?.Release();

        if (notifyBudget)
        {
            _budget!.NotifyChanged(this);
        }
        else if (shouldAutoDelete)
        {
            Task.Run(AutoDelete);
        }
    }

    /// <summary>
    /// Enqueues cache compression onto a bounded background worker so the caller (e.g. RenderThread during playback)
    /// does not block on CPU format conversion or YUV encoding. Takes ownership of <paramref name="bitmap"/>.
    /// </summary>
    internal void EnqueueAdd(int frame, Ref<Bitmap> bitmap, PreviewRenderDiagnostics diagnostics, int? invalidations = null)
    {
        if (!IsEnabled || _isDisposed)
        {
            bitmap.Dispose();
            return;
        }

        PendingCacheAdd? dropped = null;
        bool startWorker = false;
        lock (_pendingAddsLock)
        {
            if (_isDisposed)
            {
                dropped = new PendingCacheAdd(frame, bitmap, diagnostics, invalidations);
            }
            else
            {
                if (_pendingAdds.Count >= MaxPendingBackgroundAdds)
                    dropped = _pendingAdds.Dequeue();

                _pendingAdds.Enqueue(new PendingCacheAdd(frame, bitmap, diagnostics, invalidations));
                if (!_backgroundWorkerRunning)
                {
                    _backgroundWorkerRunning = true;
                    startWorker = true;
                }
            }
        }

        dropped?.Bitmap.Dispose();
        if (startWorker)
        {
            _ = Task.Run(DrainPendingAdds);
        }
    }

    private void DrainPendingAdds()
    {
        const int PublishBatchSize = 15;
        int sinceLastPublish = 0;

        while (true)
        {
            PendingCacheAdd item = default;
            bool hasItem = false;
            lock (_pendingAddsLock)
            {
                if (_isDisposed || _pendingAdds.Count == 0)
                {
                    while (_pendingAdds.Count > 0)
                        _pendingAdds.Dequeue().Bitmap.Dispose();
                    _backgroundWorkerRunning = false;
                }
                else
                {
                    item = _pendingAdds.Dequeue();
                    hasItem = true;
                }
            }

            if (!hasItem)
            {
                if (sinceLastPublish > 0 && !_isDisposed)
                {
                    UpdateBlocks();
                }

                return;
            }

            try
            {
                if (!_isDisposed && IsEnabled)
                {
                    Add(item.Frame, item.Bitmap, item.Diagnostics, item.Invalidations);
                    sinceLastPublish++;
                    if (sinceLastPublish >= PublishBatchSize)
                    {
                        sinceLastPublish = 0;
                        UpdateBlocks();
                    }
                }
            }
            catch
            {
                // Best-effort background caching; never crash the thread pool on a dropped/disposed frame.
            }
            finally
            {
                item.Bitmap.Dispose();
            }
        }
    }

    private readonly record struct PendingCacheAdd(
        int Frame,
        Ref<Bitmap> Bitmap,
        PreviewRenderDiagnostics Diagnostics,
        int? Invalidations);

    public bool TryGet(int frame, [MaybeNullWhen(false)] out Ref<Bitmap> bitmap)
        => TryGetWithDiagnostics(frame, out bitmap, out _);

    internal bool TryGetWithDiagnostics(
        int frame, [MaybeNullWhen(false)] out Ref<Bitmap> bitmap, out PreviewRenderDiagnostics diagnostics)
    {
        diagnostics = default;
        if (_isDisposed)
        {
            bitmap = null;
            return false;
        }

        CachePayload? payload = null;
        lock (_lock)
        {
            if (_entries.TryGetValue(frame, out CacheEntry? e))
            {
                (bool, long, int) oldOrder = OrderOf(frame, e);
                payload = e.AcquirePayload();
                if (payload is not null)
                {
                    diagnostics = e.Diagnostics;
                    if (!e.IsLocked)
                    {
                        _evictionOrder.Remove(oldOrder);
                        _evictionOrder.Add(OrderOf(frame, e));
                    }
                }
            }
        }

        payload ??= ReadStored(frame, out diagnostics);
        if (payload is null)
        {
            bitmap = null;
            return false;
        }

        try
        {
            // Decode BGRA/YUV outside _lock so concurrent cache readers and writers do not serialize.
            bitmap = Ref<Bitmap>.Create(payload.DecodeBitmap());
            return true;
        }
        finally
        {
            payload.Release();
        }
    }

    // From the disk, or from what an undone edit had replaced. The memory has it again afterwards. The caller releases it.
    private CachePayload? ReadStored(int frame, out PreviewRenderDiagnostics diagnostics)
    {
        diagnostics = default;
        if (Frames is null) return null;

        SceneFrames.Shape shape;
        int invalidations;
        lock (_lock)
            (shape, invalidations) = (GetShape(), _invalidations);
        if (!Frames.TryRead(frame, shape, out CachePayload? payload, out diagnostics, out ulong version)) return null;

        bool isAdded = false;
        lock (_lock)
        {
            if (!Frames.IsCurrent(frame, version) || IsInvalidatedSince(frame, invalidations))
            {
                payload.Release();
                return null;
            }

            if (!_isDisposed && !_entries.ContainsKey(frame) && payload.TryAddRef())
            {
                var entry = new CacheEntry(payload, diagnostics) { IsKept = true };
                StoreUnderLock(frame, entry);
                _size += entry.ByteCount;
                _totalSize += entry.ByteCount;
                _entries.Add(frame, entry);
                _evictionOrder.Add(OrderOf(frame, entry));
                isAdded = true;
            }
        }

        if (isAdded) NotifyBudgetChanged();
        return payload;
    }

    private SceneFrames.Shape GetShape()
    {
        FrameCacheOptions options = _options;
        PixelSize size = options.GetSize(DeviceSize);
        return new SceneFrames.Shape(Math.Min(size.Width, DeviceSize.Width), Math.Min(size.Height, DeviceSize.Height),
            options.PreserveLinearLight ? CacheFormat.LinearRgbaF16
                : options.ColorType == FrameCacheColorType.YUV ? CacheFormat.I420 : CacheFormat.Bgra8888);
    }

    // Whether the frame can be shown without rendering it.
    internal bool Contains(int frame)
    {
        lock (_lock)
            return ContainsUnderLock(frame, GetShape());
    }

    private bool ContainsUnderLock(int frame, in SceneFrames.Shape shape)
        => _entries.TryGetValue(frame, out CacheEntry? entry) && !entry.IsStale || Frames?.Contains(frame, shape) == true;

    internal int CountMissing(int start, int end)
    {
        lock (_lock)
        {
            if (Frames is null)
                return end - start - GetRange(_entries, start, end).Count(static item => !item.Value.IsStale);

            SceneFrames.Shape shape = GetShape();
            int missing = 0;
            for (int frame = start; frame < end; frame++)
            {
                if (!ContainsUnderLock(frame, shape)) missing++;
            }

            return missing;
        }
    }

    // Makes the kept frames of the range the last ones that go when something needs room, and of these the first one goes last.
    internal void Refresh(int start, int end)
    {
        lock (_lock)
        {
            foreach ((int frame, CacheEntry entry) in GetRange(_entries, start, end).Reverse())
            {
                if (entry.IsLocked)
                    continue;

                _evictionOrder.Remove(OrderOf(frame, entry));
                entry.Refresh();
                _evictionOrder.Add(OrderOf(frame, entry));
            }
        }
    }

    // Whether the frame, which takes so many bytes, fits without dropping one of those from start up to it. All others go for it,
    // but not the locked ones.
    internal bool HasRoomFor(int start, int frame, long bytes)
        => (_budget?.HasRoomFor(this, start, frame, bytes) ?? CalculateByteCountBeside(start, frame) + bytes <= _maxSize.Value)
            || Frames?.HasRoomFor(start, frame, bytes, GetShape()) == true;

    // Whether a frame of so many bytes fits beside the locked ones and all that were rendered to be played later.
    internal bool HasRoomToKeep(long bytes)
        => (_budget?.HasRoomToKeep(bytes) ?? CalculateKeptByteCount() + bytes <= _maxSize.Value)
            || Frames?.HasRoomFor(int.MinValue, int.MaxValue, bytes, GetShape()) == true;

    // What memory has no room for goes to the disk, which has to keep up. False once nothing waits for it any more.
    internal async Task<bool> WaitForStoreAsync(CancellationToken token)
    {
        if (Frames is { Store: { } store } && store.PendingBytes > store.MaxPendingBytes)
            await store.FlushAsync().WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return !token.IsCancellationRequested;
    }

    // Puts the frames that were rendered to be played later on the disk. They stay in memory too.
    internal void StoreKept()
    {
        lock (_lock)
        {
            foreach ((int frame, CacheEntry entry) in _entries)
                StoreUnderLock(frame, entry);
        }
    }

    private void StoreUnderLock(int frame, CacheEntry entry)
    {
        if (Frames is null || entry is not { IsKept: true, Payload: { } payload }) return;

        int generation = Frames.Store.Generation;
        if (entry.StoredIn != generation && Frames.Write(frame, payload, entry.Diagnostics)) entry.StoredIn = generation;
    }

    internal long CalculateKeptByteCount()
    {
        lock (_lock)
            return _entries.Values.Where(static entry => entry.IsLocked || entry.IsKept).Sum(static entry => (long)entry.ByteCount);
    }

    internal long CalculateLockedByteCount()
    {
        lock (_lock)
            return _totalSize - _size;
    }

    // What the locked frames and those from start up to the frame take, without what the frame itself has now.
    internal long CalculateByteCountBeside(int start, int frame)
    {
        lock (_lock)
        {
            long replaced = _entries.TryGetValue(frame, out CacheEntry? entry) && entry.IsLocked ? entry.ByteCount : 0;
            return _totalSize - _size - replaced
                + GetRange(_entries, start, frame).Where(static item => !item.Value.IsLocked).Sum(static item => (long)item.Value.ByteCount);
        }
    }

    public bool DeleteRange(int start, int end) => DeleteRange(start, end, invalidateLocked: false);

    private bool DeleteRange(int start, int end, bool invalidateLocked)
    {
        long removedBytes = 0;
        bool removedAny;
        lock (_lock)
        {
            removedAny = DeleteRangeLocked(start, end, invalidateLocked, out removedBytes);
        }

        if (removedBytes != 0)
            NotifyBudgetChanged();
        return removedAny;
    }

    // Under _lock.
    private bool DeleteRangeLocked(int start, int end, bool invalidateLocked, out long removedBytes)
    {
        removedBytes = 0;
        var items = GetRange(_entries, start, end).ToArray();
        bool removedAny = false;
        foreach ((int key, CacheEntry e) in items)
        {
            if (e.IsLocked)
            {
                // Keep the pin (and its timeline block), but do not use an invalidated picture.
                // Add replaces this payload in place without dropping the lock.
                if (invalidateLocked)
                    e.IsStale = true;
                continue;
            }

            removedBytes += RemoveEntryLocked(key, e);
            removedAny = true;
        }

        return removedAny;
    }

    // Under _lock. Removes an entry that is not locked and returns the bytes it held.
    private long RemoveEntryLocked(int frame, CacheEntry entry)
    {
        long bytes = entry.ByteCount;
        _entries.Remove(frame);
        _evictionOrder.Remove(OrderOf(frame, entry));
        _size -= bytes;
        _totalSize -= bytes;
        entry.Dispose();
        return bytes;
    }

    public void Lock(int start, int end)
    {
        lock (_lock)
        {
            foreach (KeyValuePair<int, CacheEntry> item in GetRange(_entries, start, end))
            {
                if (!item.Value.IsLocked)
                {
                    _size -= item.Value.ByteCount;
                    _evictionOrder.Remove(OrderOf(item.Key, item.Value));
                }

                item.Value.IsLocked = true;
            }
        }
    }

    public void Unlock(int start, int end)
    {
        bool unlockedAny = false;
        lock (_lock)
        {
            foreach (KeyValuePair<int, CacheEntry> item in GetRange(_entries, start, end))
            {
                if (item.Value.IsLocked)
                {
                    _size += item.Value.ByteCount;
                    _evictionOrder.Add(OrderOf(item.Key, item.Value));
                    unlockedAny = true;
                }

                item.Value.IsLocked = false;
            }
        }

        if (unlockedAny)
            NotifyBudgetChanged();
    }

    public long CalculateByteCount(int start, int end)
    {
        lock (_lock)
        {
            return GetRange(_entries, start, end).Sum(t => (long)t.Value.ByteCount);
        }
    }

    internal long GetByteCount(int frame)
    {
        lock (_lock)
            return _entries.TryGetValue(frame, out CacheEntry? entry) ? entry.ByteCount : 0;
    }

    public void DeleteAndUpdateBlocks(IEnumerable<(int Start, int End)> timeRanges)
        => DeleteAndUpdateBlocks(timeRanges, invalidateLocked: false);

    // For what another scene shows in this one, which has a history of its own.
    internal void InvalidateAndUpdateBlocks(IEnumerable<(int Start, int End)> timeRanges)
    {
        Frames?.ForgetStates();
        DeleteAndUpdateBlocks(timeRanges, invalidateLocked: true);
    }

    private void DeleteAndUpdateBlocks(IEnumerable<(int Start, int End)> timeRanges, bool invalidateLocked)
    {
        ImmutableArray<CacheBlock>? blocks = null;
        long version = 0;
        long removedBytes = 0;
        lock (_lock)
        {
            (int Start, int End)[] ranges = [.. timeRanges];
            RecordInvalidation(ranges);
            bool removedAnyCache = Frames is not null;
            Frames?.Change(ranges, ranges.SelectMany(range => GetRange(_entries, range.Start, range.End))
                .Where(static item => item.Value is { IsKept: true, Payload: not null })
                .Select(static item => (item.Key, item.Value.Payload!, item.Value.Diagnostics)));

            foreach ((int Start, int End) in ranges)
            {
                removedAnyCache |= DeleteRangeLocked(Start, End, invalidateLocked, out long removed);
                removedBytes += removed;
            }

            if (removedAnyCache)
            {
                blocks = CalculateBlocksCore(int.MinValue, int.MaxValue);
                version = ++_blocksVersion;
            }
        }

        if (removedBytes != 0)
            NotifyBudgetChanged();
        if (blocks is { } updated)
            PublishBlocks(updated, version);
    }

    // Under _lock. ranges is null when every frame was dropped.
    private void RecordInvalidation((int Start, int End)[]? ranges)
    {
        _invalidations++;
        _recentInvalidations[_invalidations % RecentInvalidationCount] = new Invalidation(_invalidations, ranges);
    }

    // Under _lock. Whether a frame evaluated when Invalidations gave the given count may show what an invalidation since
    // then replaced: one that dropped every frame or a range holding this one, or one too old to tell.
    private bool IsInvalidatedSince(int frame, int invalidations)
    {
        if (invalidations > _invalidations)
            return true;

        for (int count = invalidations + 1; count <= _invalidations; count++)
        {
            // A later invalidation takes the slot of one that is too old to tell.
            Invalidation invalidation = _recentInvalidations[count % RecentInvalidationCount];
            if (invalidation.Count != count || invalidation.Ranges is not { } ranges)
                return true;

            foreach ((int start, int end) in ranges)
            {
                // Half-open, as DeleteRange deletes them.
                if (start <= frame && frame < end)
                    return true;
            }
        }

        return false;
    }

    // Ranges is null when every frame was dropped.
    private readonly record struct Invalidation(int Count, (int Start, int End)[]? Ranges);

    private volatile bool _isDisposed;

    public bool IsDisposed => _isDisposed;

    public void Dispose()
    {
        _isDisposed = true;
        lock (_pendingAddsLock)
        {
            while (_pendingAdds.Count > 0)
                _pendingAdds.Dequeue().Bitmap.Dispose();
        }

        _budget?.Unregister(this);
        Clear();
        _maxSize.Dispose();
    }

    // Gives the memory back. The frames that were rendered to be played later stay on the disk.
    public void Clear() => Clear(storesKept: true);

    private void Clear(bool storesKept)
    {
        ImmutableArray<CacheBlock> blocks;
        long version;
        lock (_lock)
        {
            ClearEntriesLocked(storesKept);
            blocks = _isDisposed ? [] : CalculateBlocksCore(int.MinValue, int.MaxValue);
            version = ++_blocksVersion;
        }

        NotifyBudgetChanged();
        PublishBlocks(blocks, version);
    }

    // Under _lock.
    private void ClearEntriesLocked(bool storesKept = true)
    {
        RecordInvalidation(null);
        foreach ((int frame, CacheEntry item) in _entries)
        {
            if (storesKept) StoreUnderLock(frame, item);
            item.Dispose();
        }

        _size = 0;
        _totalSize = 0;
        _entries.Clear();
        _evictionOrder.Clear();
    }

    private void NotifyBudgetChanged()
    {
        _budget?.NotifyChanged(this);
    }

    internal void AppendEvictionCandidates(List<EvictionCandidate> candidates)
    {
        lock (_lock)
        {
            if (_isDisposed)
                return;

            foreach (KeyValuePair<int, CacheEntry> item in _entries)
            {
                if (!item.Value.IsLocked)
                    candidates.Add(new EvictionCandidate(this, item.Key, item.Value.IsKept, item.Value.AccessSequence));
            }
        }
    }

    internal readonly record struct EvictionCandidate(
        FrameCacheManager Manager,
        int Frame,
        bool IsKept,
        long AccessSequence)
    {
        // The one that goes first comes first.
        public (bool, long) Order => (IsKept, AccessSequence);
    }

    private static (bool IsKept, long Sequence, int Frame) OrderOf(int frame, CacheEntry entry)
        => (entry.IsKept, entry.AccessSequence, frame);

    internal bool TryGetOldestEvictionCandidate(out EvictionCandidate candidate)
    {
        lock (_lock)
        {
            while (!_isDisposed && _evictionOrder.Count > 0)
            {
                (bool isKept, long sequence, int frame) = _evictionOrder.Min;
                if (_entries.TryGetValue(frame, out CacheEntry? entry)
                    && !entry.IsLocked
                    && entry.IsKept == isKept
                    && entry.AccessSequence == sequence)
                {
                    candidate = new EvictionCandidate(this, frame, isKept, sequence);
                    return true;
                }

                _evictionOrder.Remove((isKept, sequence, frame));
            }

            candidate = default;
            return false;
        }
    }

    // Drops the frames of the range here and on the disk, as the user asks for it. The locked ones stay.
    internal void Remove(int start, int end)
    {
        lock (_lock)
        {
            // One that is on its way here does not come back either.
            RecordInvalidation([(start, end)]);
            Frames?.Delete(start, end, GetShape());
            DeleteRangeLocked(start, end, invalidateLocked: false, out _);
        }

        NotifyBudgetChanged();
        UpdateBlocks();
    }

    internal void RemoveAll()
    {
        Frames?.DeleteAll();
        Clear(storesKept: false);
    }

    // What the frames show has changed for a reason beside the history of the scene, such as its fonts.
    internal void Invalidate()
    {
        Frames?.ChangeForGood([(int.MinValue, int.MaxValue)]);
        Clear(storesKept: false);
    }

    internal long EvictFrame(int frame, long accessSequence)
    {
        lock (_lock)
        {
            if (_isDisposed
                || !_entries.TryGetValue(frame, out CacheEntry? entry)
                || entry.IsLocked
                || entry.AccessSequence != accessSequence)
            {
                return 0;
            }

            // The store may have dropped it since.
            entry.StoredIn = null;
            StoreUnderLock(frame, entry);
            return RemoveEntryLocked(frame, entry);
        }
    }

    internal void RaiseBlocksUpdated()
    {
        ImmutableArray<CacheBlock> blocks;
        long version;
        lock (_lock)
        {
            blocks = CalculateBlocksCore(int.MinValue, int.MaxValue);
            version = ++_blocksVersion;
        }

        PublishBlocks(blocks, version);
    }

    private void AutoDelete()
    {
        // Queued by Add via Task.Run, so it can still be scheduled after Dispose released _maxSize.
        if (_isDisposed || _budget is not null) return;

        int currentFrame = CurrentFrame;
        ImmutableArray<CacheBlock>? blocks = null;
        long version = 0;
        lock (_lock)
        {
            int countBefore = _entries.Count;
            try
            {
                int loop = 5;
                FrameCacheDeletionStrategy strategy = Options.DeletionStrategy;

                while (_size > _maxSize.Value && loop >= 0)
                {
                    if (strategy == FrameCacheDeletionStrategy.BackwardBlock)
                    {
                        DeleteBackwardBlocks(currentFrame);
                        strategy = FrameCacheDeletionStrategy.Far;
                        if (_size <= _maxSize.Value)
                        {
                            break;
                        }
                    }

                    long excess = _size - _maxSize.Value;
                    int sizePerCache = Math.Max(1, CalculateBitmapByteSize(
                        Options.GetSize(FrameSize), Options.ColorType == FrameCacheColorType.YUV));
                    // At least one, so an excess smaller than a single entry still makes progress
                    // instead of spinning the loop out with an empty deletion set.
                    long targetCount = Math.Max(1, excess / sizePerCache);

                    KeyValuePair<int, CacheEntry>[] items = strategy == FrameCacheDeletionStrategy.Old
                        ? GetLeastRecentlyUsed(targetCount)
                        : GetFarthestBehind(currentFrame, targetCount);
                    DeleteUntilWithinBudget(items);

                    loop--;
                }
            }
            finally
            {
                // Eviction is the only removal path that does not go through DeleteAndUpdateBlocks,
                // so without this the timeline keeps painting evicted ranges as cached.
                if (_entries.Count != countBefore)
                {
                    blocks = CalculateBlocksCore(int.MinValue, int.MaxValue);
                    version = ++_blocksVersion;
                }
            }
        }

        if (blocks is { } updated)
            PublishBlocks(updated, version);
    }

    // The eviction steps below run under the caller's _lock.
    private KeyValuePair<int, CacheEntry>[] GetLeastRecentlyUsed(long targetCount)
    {
        return _entries
            .Where(v => !v.Value.IsLocked)
            .OrderBy(v => v.Value.IsKept)
            .ThenBy(v => v.Value.LastAccessTime)
            .Take((int)targetCount)
            .ToArray();
    }

    private KeyValuePair<int, CacheEntry>[] GetFarthestBehind(int currentFrame, long targetCount)
    {
        return _entries
            .Where(v => !v.Value.IsLocked && v.Key < currentFrame)
            .OrderBy(v => v.Key - currentFrame)
            .Take((int)targetCount)
            .ToArray();
    }

    private void DeleteUntilWithinBudget(KeyValuePair<int, CacheEntry>[] items)
    {
        foreach (KeyValuePair<int, CacheEntry> item in items)
        {
            if (_size <= _maxSize.Value)
                break;

            StoreUnderLock(item.Key, item.Value);
            RemoveEntryLocked(item.Key, item.Value);
        }
    }

    private void PublishBlocks(ImmutableArray<CacheBlock> blocks, long version)
    {
        BlocksUpdated?.Invoke(blocks);
        BlocksUpdatedWithVersion?.Invoke(new BlocksUpdate(blocks, version));
    }

    private void DeleteBackwardBlocks(int currentFrame)
    {
        ImmutableArray<CacheBlock> blocks = CalculateBlocksCore(int.MinValue, currentFrame);

        foreach (CacheBlock? item in blocks.Where(v => !v.IsLocked)
            .OrderByDescending(b => b.Length)
            .ToArray())
        {
            DeleteRangeLocked(item.Start, item.Start + item.Length, invalidateLocked: false, out _);
            if (_size <= _maxSize.Value)
                return;
        }
    }

    private static int CalculateBitmapByteSize(PixelSize size, bool i420)
    {
        return i420 ? size.Width * (int)(size.Height * 1.5)
            : size.Width * size.Height * 4;
    }

    private static IEnumerable<KeyValuePair<int, CacheEntry>> GetRange(IEnumerable<KeyValuePair<int, CacheEntry>> source, int start, int end)
    {
        return source
            .SkipWhile(t => t.Key < start)
            .TakeWhile(t => t.Key < end);
    }
}
