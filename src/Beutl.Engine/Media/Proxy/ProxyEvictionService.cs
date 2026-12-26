using Beutl.Media.Decoding;

namespace Beutl.Media.Proxy;

public sealed class ProxyEvictionService : IProxyStoreCapInfo
{
    private static readonly IReadOnlySet<string> s_noProtectedSources = new HashSet<string>();

    private readonly IProxyStore _store;
    private readonly IProxyResolver? _resolver;
    private long _maxTotalBytes;
    private readonly long _minFreeDiskBytes;
    private readonly Action<ProxyEvictionResult>? _notify;
    private readonly Func<IReadOnlySet<string>>? _openProjectSourceProvider;
    private readonly Func<string, long?>? _availableFreeSpaceProvider;
    private readonly Func<ProxyFingerprint, ProxyPreset, VideoDeinterlaceOptions, bool>? _isGenerationActive;

    // Mutable so a runtime cache-cap change updates the threshold in place; rebuilding the service (and
    // its queue) just to move this number would cancel unrelated in-flight generation. Read on sweep
    // threads, written from the config setter — Volatile keeps the write visible without a torn read.
    public long MaxTotalBytes
    {
        get => Volatile.Read(ref _maxTotalBytes);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref _maxTotalBytes, value);
        }
    }

    /// <param name="openProjectSourceProvider">
    /// The media paths of the open projects, whose proxies are evicted last. One service and one cap serve the whole
    /// app, so the editor passes the media of every loaded project, those in the background too. It is called once per
    /// sweep, so it must be cheap (for example a cached snapshot).
    /// </param>
    /// <param name="isGenerationActive">
    /// Whether a generation for the (source, preset, deinterlace settings) is in flight. It is asked right before each delete, so it
    /// must be a cheap membership test.
    /// </param>
    public ProxyEvictionService(
        IProxyStore store,
        IProxyResolver? resolver,
        long maxTotalBytes,
        Action<ProxyEvictionResult>? notify = null,
        long minFreeDiskBytes = 0,
        Func<IReadOnlySet<string>>? openProjectSourceProvider = null,
        Func<string, long?>? availableFreeSpaceProvider = null,
        Func<ProxyFingerprint, ProxyPreset, VideoDeinterlaceOptions, bool>? isGenerationActive = null
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentOutOfRangeException.ThrowIfNegative(maxTotalBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(minFreeDiskBytes);

        _store = store;
        _resolver = resolver;
        _maxTotalBytes = maxTotalBytes;
        _minFreeDiskBytes = minFreeDiskBytes;
        _notify = notify;
        _openProjectSourceProvider = openProjectSourceProvider;
        _availableFreeSpaceProvider = availableFreeSpaceProvider;
        _isGenerationActive = isGenerationActive;
    }

    /// <summary>
    /// Evicts least-recently-used proxies until the store is back under the app cap
    /// (<c>MaxTotalBytes</c>). Proxies referenced by the currently-open project are
    /// evicted last, only when nothing else can satisfy the cap.
    /// </summary>
    public ProxyEvictionResult Sweep()
    {
        return EvictAndNotify(CapOverage(), diskShortfall: 0, notify: true);
    }

    /// <summary>
    /// Enforces the app cap and also restores free-disk headroom for a queued job, leaving proxies intact when
    /// eviction cannot plausibly restore it.
    /// </summary>
    /// <param name="additionalBytesNeeded">Non-negative free space needed on top of the configured headroom.</param>
    /// <param name="notify">Whether to report this sweep's evictions through the notification callback.</param>
    public ProxyEvictionResult SweepForDiskPressure(long additionalBytesNeeded = 0, bool notify = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(additionalBytesNeeded);

        return EvictAndNotify(CapOverage(), DiskShortfall(additionalBytesNeeded), notify);
    }

    private long CapOverage()
    {
        // Read through the property so a runtime cap change (Volatile.Write) is observed on sweep threads.
        return Math.Max(0, _store.GetTotalBytes() - MaxTotalBytes);
    }

    private long DiskShortfall(long additionalBytesNeeded)
    {
        if (GetAvailableFreeSpace(_store.StoreRootPath) is not { } available)
            return 0;

        long target = _minFreeDiskBytes + additionalBytesNeeded;
        return Math.Max(0, target - available);
    }

    private ProxyEvictionResult EvictAndNotify(long capOverage, long diskShortfall, bool notify)
    {
        ProxyEvictionResult result = Evict(capOverage, diskShortfall);
        if (notify && result.RemovedCount > 0)
            _notify?.Invoke(result);

        return result;
    }

    private ProxyEvictionResult Evict(long capOverage, long diskShortfall)
    {
        if (capOverage <= 0 && diskShortfall <= 0)
            return default;

        IReadOnlySet<string> protectedSources = ResolveProtectedSources();
        long initialBytes = _store.GetTotalBytes();

        List<Candidate> candidates = CollectCandidates(protectedSources);

        // Non-protected LRU candidates first; open-project proxies only as a last resort.
        candidates.Sort(
            static (a, b) =>
            {
                int byProtection = a.IsProtected.CompareTo(b.IsProtected);
                return byProtection != 0 ? byProtection : a.Entry.LastUsedUtc.CompareTo(b.Entry.LastUsedUtc);
            }
        );

        // Disk headroom can only be freed by actually-present files; restoring it is worthwhile only
        // if eviction can reach it, otherwise pursue the cap goal alone rather than delete for nothing.
        long totalOnDiskReclaimable = candidates.Sum(static c => c.OnDiskBytes);
        long diskTarget = totalOnDiskReclaimable >= diskShortfall ? diskShortfall : 0;
        long capTarget = capOverage;
        if (capTarget <= 0 && diskTarget <= 0)
            return default;

        int removed = 0;
        long reclaimedCap = 0;
        long reclaimedDisk = 0;
        foreach (Candidate candidate in candidates)
        {
            // Stop once both goals are met. A missing proxy contributes its recorded size to the cap
            // goal but 0 to the disk goal, so it cannot end a disk-pressure sweep early.
            if (reclaimedCap >= capTarget && reclaimedDisk >= diskTarget)
                break;

            if (!IsStillEvictable(candidate))
                continue;

            if (_store.Delete(candidate.Entry.Source, candidate.Entry.Preset, candidate.Entry.Deinterlace))
            {
                removed++;
                // A pin acquired after the final check can defer deletion. Credit only bytes that
                // actually left the store's totals, including retained generations.
                reclaimedCap = Math.Max(0, initialBytes - _store.GetTotalBytes());

                // Store.Delete removes the index entry but only best-effort-deletes the file (a sharing
                // violation / permission error leaves an orphan). Credit disk reclamation only once the
                // file is confirmed gone, or a disk-pressure sweep stops early believing it freed space
                // the orphan still occupies — and the orphan is now untracked, so no later sweep reclaims it.
                if (candidate.OnDiskBytes > 0 && IsProxyFileGone(candidate))
                {
                    reclaimedDisk += candidate.OnDiskBytes;
                }
            }
        }

        return new ProxyEvictionResult(removed, reclaimedDisk);
    }

    private List<Candidate> CollectCandidates(IReadOnlySet<string> protectedSources)
    {
        List<Candidate> candidates = [];
        foreach (
            ProxyEntry entry in _store.Enumerate().Where(static e => ProxyEntryChecks.CountsTowardStoreSize(e.State))
        )
        {
            if (
                !ProxyPathUtilities.TryResolveRelativePath(
                    _store.StoreRootPath,
                    entry.ProxyFileRelative,
                    out string absolutePath
                )
            )
                continue;

            if (_resolver?.IsPinned(absolutePath) == true)
                continue;

            // A proxy queued for regeneration must not be deleted before its replacement is
            // registered; if that generation is later canceled or fails the user would lose the
            // still-usable proxy for nothing.
            if (_isGenerationActive?.Invoke(entry.Source, entry.Preset, entry.Deinterlace) == true)
                continue;

            // Cap accounting must use the recorded size, because capOverage / GetTotalBytes sum
            // ProxyFileSizeBytes — crediting a larger on-disk length here could stop the sweep while
            // the store is still over MaxTotalBytes. Disk accounting uses the actual on-disk length
            // (0 when the file is already gone, so a missing file frees no disk headroom).
            long onDiskBytes = ProxyEntryChecks.TryGetFileLength(absolutePath) ?? 0;

            bool isProtected = protectedSources.Contains(entry.Source.AbsolutePath);
            candidates.Add(new Candidate(entry, onDiskBytes, isProtected));
        }

        return candidates;
    }

    private bool IsStillEvictable(Candidate candidate)
    {
        // Re-check the pin immediately before deleting: a ProxyMediaReader may have pinned this
        // proxy after candidate collection, and the collection-time snapshot would miss it.
        if (
            _resolver != null
            && ProxyPathUtilities.TryResolveRelativePath(
                _store.StoreRootPath,
                candidate.Entry.ProxyFileRelative,
                out string pinnedPath
            )
            && _resolver.IsPinned(pinnedPath)
        )
            return false;

        // Re-check right before deleting: a regenerate queued or finished during the sweep must keep its proxy.
        // Compare only identity fields, because ProxyStore.Touch replaces the entry to bump LastUsedUtc.
        ProxyEntry? current = _store.TryGet(
            candidate.Entry.Source,
            candidate.Entry.Preset,
            candidate.Entry.Deinterlace
        );
        if (
            current is null
            || current.ProxyFileRelative != candidate.Entry.ProxyFileRelative
            || current.GeneratedAtUtc != candidate.Entry.GeneratedAtUtc
            || _isGenerationActive?.Invoke(candidate.Entry.Source, candidate.Entry.Preset, candidate.Entry.Deinterlace)
                == true
        )
            return false;

        return true;
    }

    private bool IsProxyFileGone(Candidate candidate)
    {
        return ProxyPathUtilities.TryResolveRelativePath(
                _store.StoreRootPath,
                candidate.Entry.ProxyFileRelative,
                out string deletedPath
            ) && !File.Exists(deletedPath);
    }

    private IReadOnlySet<string> ResolveProtectedSources()
    {
        if (_openProjectSourceProvider == null)
            return s_noProtectedSources;

        IReadOnlySet<string>? provided;
        try
        {
            provided = _openProjectSourceProvider();
        }
        catch
        {
            return s_noProtectedSources;
        }

        if (provided is not { Count: > 0 })
            return s_noProtectedSources;

        var normalized = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in provided)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            try
            {
                normalized.Add(ProxyFingerprint.ResolveComparableKey(path));
            }
            catch
            {
                // Ignore unparseable paths; they simply do not protect any entry.
            }
        }

        return normalized;
    }

    private long? GetAvailableFreeSpace(string storeRootPath)
    {
        if (_availableFreeSpaceProvider != null)
        {
            try
            {
                return _availableFreeSpaceProvider(storeRootPath);
            }
            catch
            {
                return null;
            }
        }

        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(storeRootPath));
            if (string.IsNullOrEmpty(root))
                return null;

            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct Candidate(ProxyEntry Entry, long OnDiskBytes, bool IsProtected);
}

public readonly record struct ProxyEvictionResult(int RemovedCount, long ReclaimedBytes);
