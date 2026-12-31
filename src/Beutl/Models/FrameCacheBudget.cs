using System.Reactive.Linq;
using Beutl.Configuration;

namespace Beutl.Models;

/// <summary>
/// One frame cache limit shared by every registered <see cref="FrameCacheManager"/> in the process.
/// </summary>
/// <remarks>
/// Managers register themselves on construction and notify the budget after changing their entries. The
/// budget lock may be held while taking a manager lock to inspect or evict its entries, but a manager lock
/// is never held while taking the budget lock, and neither lock is held while raising
/// <see cref="FrameCacheManager.BlocksUpdated"/>.
/// </remarks>
public sealed class FrameCacheBudget : IDisposable
{
    private sealed class Registration(FrameCacheManager manager)
    {
        public FrameCacheManager Manager { get; } = manager;

        // Editors are on screen until their owner says otherwise: a manager made without an editor,
        // such as in a test, is treated as one that is on screen.
        public bool OnScreen { get; set; } = true;
    }

    private const int MaxEvictionAttempts = 16;
    private readonly object _lock = new();
    private readonly List<Registration> _registrations = [];
    // Frames that edits have replaced. They count too, and are the first ones to go.
    private readonly List<SceneFrames> _replaced = [];
    private readonly IDisposable? _maxSizeSubscription;
    private long _limit;
    private bool _disposed;
    private bool _retryScheduled;

    public FrameCacheBudget(long maxSizeBytes)
    {
        _limit = Math.Max(0, maxSizeBytes);
    }

    public FrameCacheBudget(IObservable<long> maxSize)
    {
        ArgumentNullException.ThrowIfNull(maxSize);
        _maxSizeSubscription = maxSize.Subscribe(value => MaxSize = value);
    }

    public FrameCacheBudget(EditorConfig editorConfig)
        : this((editorConfig ?? throw new ArgumentNullException(nameof(editorConfig)))
            .FrameCacheMaxSize.GetObservable()
            .Select(value => (long)(value * 1024 * 1024)))
    {
    }

    public long MaxSize
    {
        get
        {
            lock (_lock)
                return _limit;
        }
        set
        {
            long limit = Math.Max(0, value);
            lock (_lock)
                _limit = limit;
            Enforce();
        }
    }

    /// <summary>All bytes held by the registered caches, including locked frames.</summary>
    public long CalculateByteCount()
    {
        lock (_lock)
            return CalculateByteCountUnderLock();
    }

    public long Usage => CalculateByteCount();

    // Whether the frame fits once every frame that may go has gone: all but the locked ones and those of manager from start up to it.
    internal bool HasRoomFor(FrameCacheManager manager, int start, int frame, long bytes)
    {
        lock (_lock)
        {
            long kept = manager.CalculateByteCountBeside(start, frame);
            foreach (Registration registration in _registrations)
            {
                if (!ReferenceEquals(registration.Manager, manager))
                    kept += registration.Manager.CalculateLockedByteCount();
            }

            return kept + bytes <= _limit;
        }
    }

    internal bool HasRoomToKeep(long bytes)
    {
        lock (_lock)
            return _registrations.Sum(static registration => registration.Manager.CalculateKeptByteCount()) + bytes <= _limit;
    }

    public void Register(FrameCacheManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        lock (_lock)
        {
            if (_disposed || Find(manager) is not null)
                return;

            _registrations.Add(new Registration(manager));
        }
    }

    internal void Register(SceneFrames frames)
    {
        lock (_lock)
            _replaced.Add(frames);
    }

    internal void Unregister(SceneFrames frames)
    {
        lock (_lock)
            _replaced.Remove(frames);
    }

    public void Unregister(FrameCacheManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        lock (_lock)
        {
            _registrations.RemoveAll(registration => ReferenceEquals(registration.Manager, manager));
        }
    }

    /// <summary>
    /// Tells the budget whether an editor is on screen. Moving an editor to the background drops its
    /// frames immediately, and during eviction the frames of background editors are dropped first.
    /// </summary>
    public void SetOnScreen(FrameCacheManager manager, bool onScreen)
    {
        ArgumentNullException.ThrowIfNull(manager);
        bool clear = false;
        lock (_lock)
        {
            if (_disposed || Find(manager) is not { } registration)
                return;
            if (registration.OnScreen == onScreen)
                return;

            registration.OnScreen = onScreen;
            clear = !onScreen;
        }

        if (clear && !manager.IsDisposed)
            manager.Clear();
    }

    public void NotifyChanged(FrameCacheManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        Enforce(manager);
    }

    public void ClearAllEditorCaches()
    {
        FrameCacheManager[] managers;
        lock (_lock)
        {
            managers = [.. _registrations.Select(static registration => registration.Manager)];
        }

        foreach (FrameCacheManager manager in managers)
        {
            if (!manager.IsDisposed)
                manager.Clear();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _registrations.Clear();
        }

        _maxSizeSubscription?.Dispose();
    }

    private Registration? Find(FrameCacheManager manager)
    {
        foreach (Registration registration in _registrations)
        {
            if (ReferenceEquals(registration.Manager, manager))
                return registration;
        }

        return null;
    }

    // changedManager is the cache whose change asks for this, which does nothing once that cache is unregistered.
    private void Enforce(FrameCacheManager? changedManager = null)
    {
        var changed = new List<FrameCacheManager>();
        bool completed;
        lock (_lock)
        {
            if (_disposed || (changedManager is not null && Find(changedManager) is null))
                return;

            completed = EnforceUnderLock(changed);
        }

        Publish(changed);
        if (!completed)
            ScheduleEnforcementRetry();
    }

    // Under _lock. Managers are locked one at a time inside their methods, never the other way around.
    // Returns false when concurrent accesses kept invalidating candidates and another pass is needed.
    private bool EnforceUnderLock(List<FrameCacheManager> changed)
    {
        long total = CalculateByteCountUnderLock();
        if (total <= _limit)
            return true;

        foreach (SceneFrames frames in _replaced)
        {
            total -= frames.ReleaseReplaced(total - _limit);
            if (total <= _limit)
                return true;
        }

        total = EvictOffScreenUnderLock(total, changed);
        if (total <= _limit)
            return true;

        int staleRetries = 0;
        while (total > _limit)
        {
            FrameCacheManager? selectedManager = null;
            FrameCacheManager.EvictionCandidate selected = default;
            foreach (Registration registration in _registrations)
            {
                if (!registration.OnScreen)
                    continue;

                if (!registration.Manager.TryGetOldestEvictionCandidate(out FrameCacheManager.EvictionCandidate candidate))
                    continue;

                if (selectedManager is null || candidate.Order.CompareTo(selected.Order) < 0)
                {
                    selected = candidate;
                    selectedManager = candidate.Manager;
                }
            }

            if (selectedManager is null)
                return true;

            long removed = selectedManager.EvictFrame(selected.Frame, selected.AccessSequence);
            if (removed <= 0)
            {
                // A concurrent cache read refreshed or replaced the candidate; select again.
                if (++staleRetries >= MaxEvictionAttempts)
                    return false;
                continue;
            }

            staleRetries = 0;
            total -= removed;
            changed.Add(selectedManager);
        }

        return true;
    }

    private void ScheduleEnforcementRetry()
    {
        lock (_lock)
        {
            if (_disposed || _retryScheduled)
                return;
            _retryScheduled = true;
        }

        _ = Task.Run(() =>
        {
            lock (_lock)
                _retryScheduled = false;
            Enforce();
        });
    }

    // Off-screen editors go before on-screen ones: their unlocked frames are all dropped first.
    private long EvictOffScreenUnderLock(long total, List<FrameCacheManager> changed)
    {
        var candidates = new List<FrameCacheManager.EvictionCandidate>();
        foreach (Registration registration in _registrations)
        {
            if (registration.OnScreen)
                continue;
            registration.Manager.AppendEvictionCandidates(candidates);
        }

        if (candidates.Count == 0)
            return total;

        candidates.Sort(static (left, right) => left.Order.CompareTo(right.Order));
        foreach (FrameCacheManager.EvictionCandidate candidate in candidates)
        {
            long removed = candidate.Manager.EvictFrame(candidate.Frame, candidate.AccessSequence);
            if (removed <= 0)
                continue;

            total -= removed;
            changed.Add(candidate.Manager);
        }

        return total;
    }

    private long CalculateByteCountUnderLock()
    {
        long total = 0;
        foreach (Registration registration in _registrations)
            total += registration.Manager.TotalByteCount;
        foreach (SceneFrames frames in _replaced)
            total += frames.ReplacedBytes;
        return total;
    }

    private static void Publish(List<FrameCacheManager> changed)
    {
        if (changed.Count == 0)
            return;

        var notified = new HashSet<FrameCacheManager>(ReferenceEqualityComparer.Instance);
        foreach (FrameCacheManager manager in changed)
        {
            if (notified.Add(manager))
                manager.RaiseBlocksUpdated();
        }
    }
}
