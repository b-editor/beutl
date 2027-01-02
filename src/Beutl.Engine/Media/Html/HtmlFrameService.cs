using System.Runtime.CompilerServices;
using Beutl.Logging;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;

namespace Beutl.Media.Html;

/// <summary>
/// Keeps the pages of one provider open and the frames drawn from them, so that a clip asks for a frame as it would of a
/// decoder: by time, and gets the same pixels the next time.
/// </summary>
/// <remarks>
/// <para>
/// A page is shared by every clip that shows the same file at the same size. Drawing one page is serial, since a page is
/// one browser tab, and the frames are kept by the time the page is asked for (a whole number of frames in, at the frame rate
/// of the request, so two rates share a frame only where their times are the same), variables and size, within a budget of
/// memory. The pixels of a frame are shared with the render nodes that draw them, and live until the last of them lets go.
/// </para>
/// <para>
/// Two things make a frame cost less than a render of the page. Where a frame of a scene asks for several renders (the groups of
/// clips that Beutl's own elements split), <see cref="Prefetch"/> starts them together, and a page that is asked for twice at once is
/// opened a second time, in a lane of its own, so that the two renders do not wait for each other; the clip that asks for the frame
/// waits for the render that is under way. And a page that is as it was when it drew a frame is not drawn again: the frame of the earlier
/// time is the frame (<see cref="IHtmlPage.RenderFrameIfChanged"/>), which is why a frame that is still has no cost, and a page that
/// moves is never taken for one that does not, since the page is the one that says it.
/// </para>
/// <para>
/// When a page fails, it is dropped from here, so that the next frame opens it again, in a new browser if that is what
/// the failure ended.
/// </para>
/// </remarks>
internal sealed class HtmlFrameService
{
    private static readonly ConditionalWeakTable<IHtmlPageProvider, HtmlFrameService> s_services = new();
    private static ILogger? s_logger;

    // What a page that is opened with no variables starts with: every variable at its default.
    private const string NoVariables = "{}";

    private readonly IHtmlPageProvider _provider;
    private readonly Lock _lock = new();
    private readonly Dictionary<InstanceKey, PageEntry> _pages = [];
    private readonly Dictionary<FrameKey, DrawingEntry> _drawing = [];
    private readonly Dictionary<DurationKey, double?> _durations = [];
    private readonly Dictionary<(string Folder, string EntryFile), double?> _knownDurations = [];
    private readonly Dictionary<InstanceKey, OpenFailure> _openFailures = [];
    private readonly Dictionary<FrameKey, FrameEntry> _frames = [];
    private readonly Dictionary<OrderKey, ClipsEntry> _paintOrders = [];
    private readonly LinkedList<OrderKey> _recentOrders = new();
    private readonly HashSet<OrderPage> _pagesThatCannotSay = [];
    private readonly LinkedList<FrameKey> _recent = new();
    private readonly Dictionary<Counter<HtmlFrame>, Weight> _weights = new(ReferenceEqualityComparer.Instance);
    private long _frameBytes;
    private long _clock;
    private TimeSpan _extraLaneIdle = TimeSpan.FromSeconds(30);
    private Timer? _idleTimer;
    private readonly object _workerGate = new();
    private readonly Queue<Action> _workerQueue = new();
    private int _workerCount;
    private int _busyWorkerCount;
    private int _idleWorkerCount;
    private int _createdWorkerThreadCount;
    private TimeSpan _workerIdleTimeout = TimeSpan.FromSeconds(10);

    private HtmlFrameService(IHtmlPageProvider provider) => _provider = provider;

    internal static ILogger Logger => Log.GetLoggerOnceConfigured(ref s_logger, typeof(HtmlFrameService));

    /// <summary>The most memory the frames of one provider may hold, besides the ones that clips are drawing.</summary>
    internal long FrameBudgetBytes { get; set; } = 192L * 1024 * 1024;

    /// <summary>The most pages one provider keeps open; the one used longest ago closes when another needs the room.</summary>
    internal int MaxOpenPages { get; set; } = 6;

    /// <summary>
    /// The most lengths that are kept, one for each set of values that a page was drawn or asked with: the values of a clip that animate are
    /// a set for each frame. They are all let go of when another would be one too many, and a length that is not known is not used, so
    /// that costs a frame that is drawn at the time that was asked for, and not at the end of the page.
    /// </summary>
    internal int MaxDurations { get; set; } = 4096;

    /// <summary>
    /// How many renders of one page can be under way at once: each is a browser tab of its own, opened when a frame asks for two renders
    /// of the page and the tab is not there yet. 1 draws every page in turn, as a page that was never opened twice does. A lane costs the
    /// memory of a page, so a machine with few processors has none besides the first.
    /// </summary>
    internal int MaxLanes { get; set; } = DefaultMaxLanes;

    /// <summary>
    /// Whether a scene frame that asks for several renders has them started together (<see cref="Prefetch"/>); off, each clip draws its own
    /// frame when it is drawn, one after the other, as it did before. <c>BEUTL_HTML_PARALLEL=0</c> turns it off, and leaves one lane.
    /// </summary>
    internal bool Prefetching { get; set; } = Environment.GetEnvironmentVariable("BEUTL_HTML_PARALLEL") != "0";

    /// <summary>The most lanes besides the first ones that a provider keeps open, whatever pages they are of.</summary>
    internal int MaxExtraLanes { get; set; } = 4;

    /// <summary>
    /// How long a lane besides the first goes unused before it is closed to give its memory back. A timer closes it when the time has
    /// passed, so it is closed too where no frame is asked for any more, as after playback stops.
    /// </summary>
    internal TimeSpan ExtraLaneIdle
    {
        get => _extraLaneIdle;
        set
        {
            _extraLaneIdle = value;
            lock (_lock)
            {
                ArmIdleTimer();
            }
        }
    }

    /// <summary>
    /// The most frames that are kept, whatever they weigh. A picture that stands for the frames of other times (<see cref="KeepAlias"/>) is
    /// counted once in bytes, however many times it is kept under, so the bytes alone would never push out the entries of a page that holds
    /// still for a long time.
    /// </summary>
    internal int MaxFrameEntries { get; set; } = 16384;

    /// <summary>
    /// Called with the lane of a tab that is about to be opened, before the thread has the gate of its entry; a test holds the thread here
    /// to close the entry first.
    /// </summary>
    internal Action<int>? BeforeOpening { get; set; }

    /// <summary>
    /// Whether a page that says it is as it was when it drew a frame is taken at its word. <c>BEUTL_HTML_REUSE=0</c> turns it off, for the
    /// engine and the worker alike.
    /// </summary>
    internal bool ReuseFrames { get; set; } = Environment.GetEnvironmentVariable("BEUTL_HTML_REUSE") != "0";

    // BEUTL_HTML_LANES=n sets how many tabs a page may be drawn in; BEUTL_HTML_PARALLEL=0 is one, and no renders started together.
    private static int DefaultMaxLanes
        => Environment.GetEnvironmentVariable("BEUTL_HTML_PARALLEL") == "0"
            ? 1
            : int.TryParse(Environment.GetEnvironmentVariable("BEUTL_HTML_LANES"), out int lanes) && lanes >= 1
                ? Math.Min(lanes, 8)
                : Environment.ProcessorCount >= 12
                    ? 3
                    : Math.Clamp(Environment.ProcessorCount / 2, 1, 2);

    /// <summary>
    /// The most orders of a page's clips that are kept, one for each time a page was asked at; the one used longest ago is let go when
    /// another needs the room. An order is a few numbers, and a second of a page at 60 frames is 60 of them.
    /// </summary>
    internal int MaxPaintOrders { get; set; } = 1024;

    /// <summary>
    /// How long a page that could not be opened is not tried again. Opening one can take as long as a browser's start-up
    /// or a timeout, and every frame of a clip asks for it, so a page that fails is not asked of the browser for each of them.
    /// A browser that is not installed is asked again at once: that is found out without starting anything.
    /// </summary>
    internal TimeSpan OpenRetryDelay { get; set; } = TimeSpan.FromSeconds(3);

    public static HtmlFrameService For(IHtmlPageProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return s_services.GetValue(provider, static p => new HtmlFrameService(p));
    }

    /// <summary>How many tabs of the browser the pages are open in: a page that is drawn in several lanes is open in as many.</summary>
    internal int OpenPageCount
    {
        get
        {
            lock (_lock)
            {
                return _pages.Count;
            }
        }
    }

    internal int CachedFrameCount
    {
        get
        {
            lock (_lock)
            {
                return _frames.Count;
            }
        }
    }

    internal int CreatedWorkerThreadCount => Volatile.Read(ref _createdWorkerThreadCount);

    internal int MaxBackgroundWorkers => GetMaxBackgroundWorkers();

    internal TimeSpan WorkerIdleTimeout
    {
        get => _workerIdleTimeout;
        set => _workerIdleTimeout = value > TimeSpan.Zero ? value : TimeSpan.FromMilliseconds(1);
    }

    internal bool HasIdleTimer
    {
        get
        {
            lock (_lock)
            {
                return _idleTimer is not null;
            }
        }
    }

    /// <summary>
    /// Gives the frame of <paramref name="request"/> at <paramref name="seconds"/>, drawing it unless it is kept already.
    /// </summary>
    /// <param name="request">The page and the size it is drawn at.</param>
    /// <param name="revision">Changes when the page's file does, so frames of an earlier file are not given.</param>
    /// <param name="seconds">The time in the page, before it is held to the page's length and to a whole frame.</param>
    /// <param name="frameRate">The frames per second the time is rounded to.</param>
    /// <param name="variablesJson">The variables the page is drawn with, as a JSON object.</param>
    /// <returns>The frame, with a reference that the caller releases.</returns>
    /// <exception cref="HtmlPageException">The page could not be opened or drawn.</exception>
    public Counter<HtmlFrame> GetFrame(
        HtmlPageRequest request, long revision, double seconds, double frameRate, string variablesJson, CancellationToken cancellationToken)
        => GetFrame(request, revision, seconds, frameRate, variablesJson, clipId: null, cancellationToken);

    /// <summary>
    /// Gives one clip of the page of <paramref name="request"/> at <paramref name="seconds"/>, as the frame above does the page.
    /// </summary>
    /// <param name="clipId">
    /// The <c>id</c> of the top-level timed clip to draw alone; empty for the page without its clips; null for the whole page.
    /// Frames of one page are kept apart by it, so each clip has its own.
    /// </param>
    public Counter<HtmlFrame> GetFrame(
        HtmlPageRequest request,
        long revision,
        double seconds,
        double frameRate,
        string variablesJson,
        string? clipId,
        CancellationToken cancellationToken)
        => GetFrame(request, revision, seconds, frameRate, variablesJson, HtmlClipSet.FromClipId(clipId), cancellationToken);

    /// <summary>
    /// Gives some parts of the page of <paramref name="request"/> at <paramref name="seconds"/>, drawn in one render, as the frame above
    /// does the page.
    /// </summary>
    /// <param name="clips">
    /// What the frame draws: the page without its clips, and the top-level timed clips that the set names, composed by the page.
    /// Null for the whole page. Frames of one page are kept apart by it, so each set has its own.
    /// </param>
    public Counter<HtmlFrame> GetFrame(
        HtmlPageRequest request,
        long revision,
        double seconds,
        double frameRate,
        string variablesJson,
        HtmlClipSet? clips,
        CancellationToken cancellationToken)
    {
        PageKey page = KeyOf(request, revision);
        double fps = ValidFrameRate(frameRate);
        FrameKey key = MakeKey(page, KnownSeconds(page, variablesJson, seconds), fps, variablesJson, clips);
        if (TryGetCached(key, out Counter<HtmlFrame>? cached))
        {
            return cached;
        }

        // A render of this frame that is under way, started by a scene that knew it would ask for it, is the frame when it ends.
        if (WaitForDrawing(key, cancellationToken) && TryGetCached(key, out cached))
        {
            return cached;
        }

        return Draw(page, request, key, fps, variablesJson, clips, lane: 0, cancellationToken);
    }

    // The time that the page's length, where it is known, holds a frame to.
    private double KnownSeconds(PageKey page, string variablesJson, double seconds)
    {
        lock (_lock)
        {
            return _durations.TryGetValue(new DurationKey(page, variablesJson), out double? known) ? Clamp(seconds, known) : seconds;
        }
    }

    // The length that a page said for these variables when it was drawn or asked with them last, or null: where it said none, has not been
    // asked with them, or the limit let it go. A frame, a frame over a backdrop and a question about the clips are all held to the end of the
    // page by this one lookup, so that they are at the same time; what a tab last loaded is not what it says, since the tab goes from one set
    // of values to another and the clips that ask have each their own.
    private double? KnownDuration(PageKey page, string variablesJson)
    {
        lock (_lock)
        {
            return _durations.GetValueOrDefault(new DurationKey(page, variablesJson));
        }
    }

    /// <summary>One frame that a scene is about to ask for: where it is drawn, and what of it.</summary>
    internal readonly record struct FrameJob(
        HtmlPageRequest Request, long Revision, double Seconds, double FrameRate, string VariablesJson, HtmlClipSet? Clips, CancellationToken CancellationToken);

    /// <summary>
    /// Starts the renders of the frames that a scene is about to ask for, so that they run together, and returns at once: a clip that asks
    /// for one of them waits for it to end, and finds the frame that it made. Frames that are kept already, or are being drawn, are passed
    /// over, and so is a scene that would ask for one frame only, which gains nothing from it.
    /// </summary>
    /// <remarks>
    /// The frames of one page are given the lanes of the page in turn, as many as <see cref="MaxLanes"/> says, so that two groups of clips
    /// of one page, which a Beutl element between them makes, are not drawn one after the other by one browser tab. A frame that fails is
    /// not reported here: the clip that asks for it draws it again, and reports why.
    /// </remarks>
    public void Prefetch(IReadOnlyList<FrameJob> jobs)
    {
        if (!Prefetching || jobs.Count < 2)
        {
            return;
        }

        var wanted = new List<(FrameJob Job, PageKey Page, FrameKey Key, double Fps)>(jobs.Count);
        foreach (FrameJob job in jobs)
        {
            PageKey page = KeyOf(job.Request, job.Revision);
            double fps = ValidFrameRate(job.FrameRate);
            FrameKey key = MakeKey(page, KnownSeconds(page, job.VariablesJson, job.Seconds), fps, job.VariablesJson, job.Clips);
            lock (_lock)
            {
                if (_frames.ContainsKey(key) || _drawing.ContainsKey(key))
                {
                    continue;
                }
            }

            wanted.Add((job, page, key, fps));
        }

        if (wanted.Count < 2 || wanted.Select(static w => w.Key).Distinct().Count() < 2)
        {
            return;
        }

        bool allowWin32Textures = OperatingSystem.IsWindows() && HtmlFrame.CanOpenSharedTextures(HtmlSharedTextureKind.Win32Handle);
        var lanes = new Dictionary<PageKey, int>();
        foreach ((FrameJob job, PageKey page, FrameKey key, double fps) in wanted)
        {
            lanes.TryGetValue(page, out int taken);
            int lane = taken % Math.Max(1, MaxLanes);
            TaskCompletionSource drawing;
            lock (_lock)
            {
                if (_drawing.ContainsKey(key))
                {
                    continue;
                }

                drawing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _drawing[key] = new DrawingEntry(drawing, lane, CanFallbackToLane0: true);
            }

            lanes[page] = taken + 1;
            // Dedicated background worker threads (off the ThreadPool): renders wait on the browser while clips waiting on them hold ThreadPool threads.
            EnqueueBackgroundWork(() => DrawInBackground(page, job, key, fps, lane, drawing, allowWin32Textures));
        }
    }

    /// <summary>
    /// Starts rendering upcoming sequential frames of a page on idle open lanes while the caller draws the current frame,
    /// overlapping browser renders across multiple tabs without blocking the current frame.
    /// </summary>
    public void PrefetchAhead(in FrameJob current, IReadOnlyList<FrameJob> ahead)
    {
        int maxLanes = MaxLanes;
        if (!Prefetching || maxLanes < 2 || ahead.Count == 0 || current.CancellationToken.IsCancellationRequested)
        {
            return;
        }

        HtmlPageRequest request = current.Request;
        PageKey page = KeyOf(request, current.Revision);
        double fps = ValidFrameRate(current.FrameRate);
        double? knownDuration = KnownDuration(page, current.VariablesJson);
        double currentSeconds = Clamp(current.Seconds, knownDuration);
        FrameKey currentKey = MakeKey(page, currentSeconds, fps, current.VariablesJson, current.Clips);

        long estimatedBytes = (long)Math.Max(1, Math.Round(request.Width * request.DeviceScaleFactor))
            * (long)Math.Max(1, Math.Round(request.Height * request.DeviceScaleFactor)) * 4L;
        int budgetLanes = estimatedBytes > 0
            ? Math.Min(maxLanes, Math.Max(1, (int)(FrameBudgetBytes / estimatedBytes) - 1))
            : maxLanes;
        if (budgetLanes < 2)
        {
            return;
        }

        var parts = new DrawnKey(current.Clips, current.VariablesJson);
        var pending = new List<(FrameJob Job, FrameKey Key)>(ahead.Count);
        bool currentNeedsLane0;
        int freshDraws;
        lock (_lock)
        {
            if (!_pages.TryGetValue(new InstanceKey(page, 0), out PageEntry? first)
                || !first.IsOpen
                || !first.Page.HasFrameContract)
            {
                return;
            }

            // Static or paused clips reuse frames on lane 0 in ~1 ms; do not open extra tabs or prefetch ahead for them.
            freshDraws = first.GetFreshDraws(parts);
            if (freshDraws < 2)
            {
                return;
            }

            foreach (FrameJob job in ahead)
            {
                if (job.CancellationToken.IsCancellationRequested)
                {
                    break;
                }

                double jobSeconds = Clamp(job.Seconds, knownDuration);
                FrameKey key = MakeKey(page, jobSeconds, fps, job.VariablesJson, job.Clips);
                if (key == currentKey)
                {
                    break;
                }

                if (_frames.ContainsKey(key) || _drawing.ContainsKey(key))
                {
                    continue;
                }

                pending.Add((job, key));
            }

            if (pending.Count == 0)
            {
                return;
            }

            bool pageHasLane0Queued = false;
            foreach ((FrameKey drawingKey, DrawingEntry drawingEntry) in _drawing)
            {
                if (drawingKey.Page != page)
                {
                    continue;
                }

                // Any current-frame Prefetch job (which may use or fall back to lane 0 via GetEntry), or any lookahead job on lane 0, reserves lane 0.
                if (drawingEntry.Lane == 0 || drawingEntry.CanFallbackToLane0)
                {
                    pageHasLane0Queued = true;
                    break;
                }
            }

            currentNeedsLane0 = pageHasLane0Queued
                || (!_frames.ContainsKey(currentKey) && !_drawing.ContainsKey(currentKey));
        }

        // Open extra lanes asynchronously and stagger them (one new tab every 2 fresh frames) so tab startup
        // does not spike contention on short clips or playback bursts; never block the current frame waiting for them.
        int targetLanes = Math.Min(budgetLanes, Math.Min(pending.Count + 1, 1 + (freshDraws / 2)));
        HtmlPageRequest openRequest = request with { VariablesJson = current.VariablesJson };
        for (int lane = 1; lane < targetLanes; lane++)
        {
            _ = TryGetLane(page, lane, openRequest);
        }

        bool allowWin32Textures = OperatingSystem.IsWindows() && HtmlFrame.CanOpenSharedTextures(HtmlSharedTextureKind.Win32Handle);
        foreach ((FrameJob job, FrameKey key) in pending)
        {
            if (job.CancellationToken.IsCancellationRequested)
            {
                break;
            }

            PageEntry? target = null;
            TaskCompletionSource? drawing = null;
            lock (_lock)
            {
                if (_frames.ContainsKey(key) || _drawing.ContainsKey(key))
                {
                    continue;
                }

                int startLane = currentNeedsLane0 ? 1 : 0;
                for (int lane = startLane; lane < budgetLanes; lane++)
                {
                    if (_pages.TryGetValue(new InstanceKey(page, lane), out PageEntry? candidate)
                        && candidate.IsOpen
                        && Volatile.Read(ref candidate.ActiveDraws) == 0)
                    {
                        target = candidate;
                        target.LastUsed = ++_clock;
                        target.LastTick = Environment.TickCount64;
                        Interlocked.Increment(ref target.ActiveDraws);
                        drawing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _drawing[key] = new DrawingEntry(drawing, lane, CanFallbackToLane0: false);
                        break;
                    }
                }
            }

            if (target is null || drawing is null)
            {
                break;
            }

            PageEntry claimed = target;
            TaskCompletionSource claimedDrawing = drawing;
            EnqueueBackgroundWork(() => DrawLookaheadInBackground(claimed, page, job, key, fps, claimedDrawing, allowWin32Textures));
        }
    }

    private void DrawInBackground(PageKey page, FrameJob job, FrameKey key, double fps, int lane, TaskCompletionSource drawing, bool allowWin32Textures)
    {
        try
        {
            if (!job.CancellationToken.IsCancellationRequested)
            {
                using IDisposable? scope = allowWin32Textures && OperatingSystem.IsWindows()
                    ? global::Beutl.Graphics.Backend.Vulkan.VulkanWin32SharedTexture.AllowBackgroundOpenScope()
                    : null;
                // The frame is kept; the clip that asks for it takes it from there, and nobody holds it meanwhile.
                Draw(page, job.Request, key, fps, job.VariablesJson, job.Clips, lane, job.CancellationToken).Release();
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "A frame of an HTML page could not be drawn ahead of the clip that asks for it");
        }
        finally
        {
            lock (_lock)
            {
                _drawing.Remove(key);
            }

            drawing.SetResult();
        }
    }

    private void DrawLookaheadInBackground(
        PageEntry entry, PageKey page, FrameJob job, FrameKey key, double fps, TaskCompletionSource drawing, bool allowWin32Textures)
    {
        try
        {
            if (!job.CancellationToken.IsCancellationRequested)
            {
                using IDisposable? scope = allowWin32Textures && OperatingSystem.IsWindows()
                    ? global::Beutl.Graphics.Backend.Vulkan.VulkanWin32SharedTexture.AllowBackgroundOpenScope()
                    : null;
                lock (entry.Gate)
                {
                    if (!entry.IsClosed)
                    {
                        DrawOnEntry(entry, page, key, fps, job.VariablesJson, job.Clips, job.CancellationToken).Release();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "A lookahead frame of an HTML page could not be drawn");
        }
        finally
        {
            entry.LastTick = Environment.TickCount64;
            Interlocked.Decrement(ref entry.ActiveDraws);
            lock (_lock)
            {
                _drawing.Remove(key);
            }

            drawing.SetResult();
        }
    }

    // Whether a render of the frame was under way, which has ended when this returns.
    private bool WaitForDrawing(FrameKey key, CancellationToken cancellationToken)
    {
        DrawingEntry drawing;
        lock (_lock)
        {
            if (!_drawing.TryGetValue(key, out drawing))
            {
                return false;
            }
        }

        drawing.Done.Task.Wait(cancellationToken);
        return true;
    }

    // Draws the frame of the key on the lane's tab of the page, unless that is kept by the time the tab is free.
    private Counter<HtmlFrame> Draw(
        PageKey page, HtmlPageRequest request, FrameKey key, double fps, string variablesJson, HtmlClipSet? clips, int lane,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            PageEntry entry = GetEntry(page, lane, request with { VariablesJson = variablesJson }, cancellationToken);
            Interlocked.Increment(ref entry.ActiveDraws);
            try
            {
                lock (entry.Gate)
                {
                    if (entry.IsClosed)
                    {
                        // The page was closed to make room, or with the others, while this frame waited for it: ask again.
                        continue;
                    }

                    return DrawOnEntry(entry, page, key, fps, variablesJson, clips, cancellationToken);
                }
            }
            finally
            {
                entry.LastTick = Environment.TickCount64;
                Interlocked.Decrement(ref entry.ActiveDraws);
            }
        }
    }

    // Under entry.Gate with !entry.IsClosed.
    private Counter<HtmlFrame> DrawOnEntry(
        PageEntry entry, PageKey page, FrameKey key, double fps, string variablesJson, HtmlClipSet? clips,
        CancellationToken cancellationToken)
    {
        // The duration may be known now, if a page said it for these variables while this frame waited for the tab, and a frame
        // past the page's end is the frame at its end. A page can give its length from a variable, and that of other variables
        // is not known.
        double seconds = Clamp(key.Seconds, KnownDuration(page, variablesJson));
        key = MakeKey(page, seconds, fps, variablesJson, clips);
        if (TryGetCached(key, out Counter<HtmlFrame>? cached))
        {
            return cached;
        }

        HtmlFrame? frame;
        Counter<HtmlFrame>? previous = null;
        double? length;
        var parts = new DrawnKey(clips, variablesJson);
        try
        {
            // The frame that this tab drew of these parts with these variables last, if it is kept and the page had nothing to
            // report when it drew it, is the one that the page is asked to compare itself with.
            if (ReuseFrames
                && entry.Page.SupportsReuse
                && entry.Drawn.TryGetValue(parts, out FrameKey drawn)
                && TryGetCachedWithoutWarnings(drawn, out previous))
            {
                frame = entry.Page.RenderFrameIfChanged(key.Seconds, variablesJson, clips, previous.Value, cancellationToken);
                length = RecordDuration(entry, variablesJson);
                if (frame is null)
                {
                    RecordDrawOutcome(page, parts, reused: true);
                    // The page is as it was: the earlier frame is this one, and its reference is the caller's. It is kept as the
                    // frame of this time too, for the clip that waits for a frame drawn ahead; the frame that this tab drew last
                    // is still the earlier one.
                    KeepAlias(key, previous, length);
                    return previous;
                }

                previous.Release();
                previous = null;
            }
            else
            {
                frame = clips is null
                    ? entry.Page.RenderFrame(key.Seconds, variablesJson, (string?)null, cancellationToken)
                    : entry.Page.RenderFrame(key.Seconds, variablesJson, clips, cancellationToken);
                length = RecordDuration(entry, variablesJson);
            }
        }
        catch (Exception ex)
        {
            previous?.Release();
            if (ex is OperationCanceledException)
            {
                throw;
            }

            Drop(entry);
            if (ex is HtmlPageException)
            {
                throw;
            }

            throw new HtmlPageException($"The page could not be drawn: {ex.Message}", HtmlPageFailure.Failed, ex);
        }

        RecordDrawOutcome(page, parts, reused: false);
        // A frame is shared by the clips that draw it, so it is never written again.
        frame.SetImmutable();
        // The counter starts with the cache's reference. The caller's is added before the frame is published: from then on a
        // frame that another page draws, on another thread, can push this one out of the cache, which releases the cache's
        // reference, and a reference added after that would find the bitmap disposed.
        var counter = new Counter<HtmlFrame>(frame, null);
        counter.AddRef();
        try
        {
            Keep(key, counter, frame.ByteCount, length);
        }
        catch
        {
            // Not kept, so the caller will never get the frame: its reference goes, and the cache's too unless the frame got in.
            counter.Release();
            if (!IsKept(key, counter))
            {
                counter.Release();
            }

            throw;
        }

        entry.Remember(parts, key);
        return counter;
    }

    private void RecordDrawOutcome(PageKey page, DrawnKey parts, bool reused)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(new InstanceKey(page, 0), out PageEntry? first))
            {
                first.RecordFreshDraw(parts, reused);
            }
        }
    }

    /// <summary>
    /// Draws some clips of the page of <paramref name="request"/> at <paramref name="seconds"/> over <paramref name="backdrop"/>, a picture of
    /// what is behind them, as <see cref="IHtmlPage.RenderFrame(double, string?, HtmlClipSet, Bitmap, CancellationToken)"/> does.
    /// </summary>
    /// <param name="clips">The clips to draw, and no page of their own: what the page shows is over the backdrop.</param>
    /// <param name="backdrop">What is behind the clips, as that method asks for it.</param>
    /// <returns>
    /// The frame, with a reference that the caller releases. It is not kept: it holds what was behind the clips at this moment, and the
    /// same page at the same time is over something else the next time it is asked for.
    /// </returns>
    /// <exception cref="HtmlPageException">The page could not be opened or drawn, or cannot be drawn over a backdrop.</exception>
    public Counter<HtmlFrame> GetFrameOver(
        HtmlPageRequest request,
        long revision,
        double seconds,
        double frameRate,
        string variablesJson,
        HtmlClipSet clips,
        Bitmap backdrop,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(backdrop);
        PageKey page = KeyOf(request, revision);
        double fps = ValidFrameRate(frameRate);
        seconds = KnownSeconds(page, variablesJson, seconds);

        while (true)
        {
            PageEntry entry = GetOrOpenPage(page, request with { VariablesJson = variablesJson }, cancellationToken);
            lock (entry.Gate)
            {
                if (entry.IsClosed)
                {
                    continue;
                }

                // The page is fine; it only cannot do this, so it stays open for the frames that go on without.
                if (!entry.Page.SupportsBackdrop)
                {
                    throw new HtmlPageException("This page cannot draw clips over what is behind them.", HtmlPageFailure.Failed);
                }

                seconds = Clamp(seconds, KnownDuration(page, variablesJson));
                double time = MakeKey(page, seconds, fps, variablesJson, clips).Seconds;
                HtmlFrame frame;
                try
                {
                    frame = entry.Page.RenderFrame(time, variablesJson, clips, backdrop, cancellationToken);
                    RecordDuration(entry, variablesJson);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Drop(entry);
                    if (ex is HtmlPageException)
                    {
                        throw;
                    }

                    throw new HtmlPageException($"The page could not be drawn: {ex.Message}", HtmlPageFailure.Failed, ex);
                }

                frame.SetImmutable();
                return new Counter<HtmlFrame>(frame, null);
            }
        }
    }

    /// <summary>
    /// Says what the page of <paramref name="request"/> knows of its top-level timed clips at <paramref name="seconds"/>: in what order it
    /// paints them, so that clips that sit next to each other on the timeline are drawn together only where the timeline and the page agree
    /// on which is in front, and, if asked, what the style of each does to what is behind it.
    /// </summary>
    /// <param name="includeStyles">
    /// Whether the answer says what the clips' styles do to what is behind them. It costs a read of the computed style of the clips and of
    /// what is in them, so it is asked only where something is drawn under the clips; an answer that was kept without them is asked for
    /// again when they are wanted, and an answer with them serves a question that does not want them.
    /// </param>
    /// <returns>
    /// One entry for each clip that the page has, by its <c>id</c>: where the page paints it, where a greater number is painted above a
    /// smaller one and 0 is a clip that paints nothing at that time. A clip that is not in the answer is one that the page does not know.
    /// Null when the page cannot say, which is not asked again. A page can change how it stacks its clips as it plays (a script that raises
    /// one with <c>z-index</c> at some time), so the answer is the page's at the time that is asked, and is kept for that time and those
    /// variables: a frame that is drawn again is not asked again, and a frame at another time is. It does not depend on the scale a page is
    /// drawn at, so a page of this file that is open at any scale answers.
    /// </returns>
    /// <exception cref="HtmlPageException">The page could not be opened or asked.</exception>
    public IReadOnlyDictionary<string, HtmlClipPaintInfo>? GetClips(
        HtmlPageRequest request,
        long revision,
        double seconds,
        double frameRate,
        string variablesJson,
        bool includeStyles,
        CancellationToken cancellationToken)
    {
        PageKey page = KeyOf(request, revision);
        var ofPage = new OrderPage(request.Folder, request.EntryFile, request.Width, request.Height, revision);
        double fps = ValidFrameRate(frameRate);
        double at = Math.Round(seconds * fps) / fps;
        // A time past the end of the page is its end, as it is for a frame, and it is one answer. The length is the one that is kept for these
        // values, which is what the frames of this clip are held by, and not the tab's (a tab goes from one set of values to another): it is
        // read before the answers that are kept are looked through, which are kept by the time that they were asked at, so that the time that
        // is looked for is the time that was stored. Where it is not known the time is as it was asked.
        if (KnownDuration(page, variablesJson) is { } length)
        {
            at = Clamp(at, length);
        }

        HtmlPageRequest open = request with { VariablesJson = variablesJson };
        lock (_lock)
        {
            if (_pagesThatCannotSay.Contains(ofPage))
            {
                return null;
            }

            if (TryGetClips(new OrderKey(ofPage, variablesJson, at), includeStyles, out IReadOnlyDictionary<string, HtmlClipPaintInfo>? known))
            {
                return known;
            }

            if (!_pages.ContainsKey(new InstanceKey(page, 0)))
            {
                foreach (InstanceKey other in _pages.Keys)
                {
                    if (other.Lane == 0 && other.Page with { Scale = page.Scale } == page)
                    {
                        page = other.Page;
                        open = open with { DeviceScaleFactor = other.Page.Scale };
                        break;
                    }
                }
            }
        }

        while (true)
        {
            PageEntry entry = GetOrOpenPage(page, open, cancellationToken);
            lock (entry.Gate)
            {
                if (entry.IsClosed)
                {
                    continue;
                }

                // The length may have been learned while this waited for the tab, or be known only to the tab of another scale that answers (page
                // is that tab's here, which says the same length for the same values).
                double time = Clamp(at, KnownDuration(page, variablesJson));
                var key = new OrderKey(ofPage, variablesJson, time);
                lock (_lock)
                {
                    if (TryGetClips(key, includeStyles, out IReadOnlyDictionary<string, HtmlClipPaintInfo>? asked))
                    {
                        return asked;
                    }
                }

                IReadOnlyDictionary<string, HtmlClipPaintInfo>? clips;
                try
                {
                    clips = entry.Page.QueryClips(time, variablesJson, includeStyles, cancellationToken);
                    RecordDuration(entry, variablesJson);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Drop(entry);
                    if (ex is HtmlPageException)
                    {
                        throw;
                    }

                    throw new HtmlPageException($"The page could not be asked for its clips: {ex.Message}", HtmlPageFailure.Failed, ex);
                }

                lock (_lock)
                {
                    KeepClips(key, clips, includeStyles);
                }

                return clips;
            }
        }
    }

    /// <summary>Opens the page, if it is not open, and says how long it is for the variables of the request.</summary>
    /// <returns>
    /// The length in seconds from <c>window.__hf.duration</c> as the page gave it when it was drawn or asked with those variables last, or null
    /// when the page does not say, or has not been drawn with them: a page can take its length from a variable.
    /// </returns>
    /// <exception cref="HtmlPageException">The page could not be opened.</exception>
    public double? GetDuration(HtmlPageRequest request, long revision, CancellationToken cancellationToken)
    {
        PageKey page = KeyOf(request, revision);
        GetOrOpenPage(page, request, cancellationToken);
        return KnownDuration(page, request.VariablesJson ?? NoVariables);
    }

    /// <summary>
    /// Says how long the page of this file is, when a page of it has said it: the length that it gave last, for the variables that it was last
    /// drawn or asked with. It opens nothing.
    /// </summary>
    /// <returns>Whether the page gave a length.</returns>
    public bool TryGetKnownDuration(string folder, string entryFile, out double seconds)
    {
        lock (_lock)
        {
            if (_knownDurations.TryGetValue((folder, entryFile), out double? known) && known is { } length)
            {
                seconds = length;
                return true;
            }
        }

        seconds = 0;
        return false;
    }

    /// <summary>
    /// Says how long the page of this file is for these variables, when a page of it has been drawn or asked with them: a page can take its
    /// length from a variable, so the length that it gave for other values is not it. It opens nothing.
    /// </summary>
    /// <returns>Whether the page gave a length for these variables.</returns>
    public bool TryGetKnownDuration(string folder, string entryFile, string variablesJson, out double seconds)
    {
        lock (_lock)
        {
            // The page at another size says the same length, and the file as it was before a change is another page: the newest counts.
            long newest = long.MinValue;
            double? length = null;
            foreach ((DurationKey key, double? known) in _durations)
            {
                if (key.Page.Revision >= Math.Max(newest, 0)
                    && string.Equals(key.Variables, variablesJson, StringComparison.Ordinal)
                    && string.Equals(key.Page.EntryFile, entryFile, StringComparison.Ordinal)
                    && string.Equals(key.Page.Folder, folder, StringComparison.Ordinal))
                {
                    newest = key.Page.Revision;
                    length = known;
                }
            }

            seconds = length ?? 0;
            return length is not null;
        }
    }

    /// <summary>Closes every page, and lets go of every frame; clips that are drawing a frame keep theirs.</summary>
    public void Clear()
    {
        List<PageEntry> pages;
        List<Counter<HtmlFrame>> frames;
        Timer? idleTimer;
        lock (_lock)
        {
            pages = [.. _pages.Values];
            _pages.Clear();
            frames = [.. _frames.Values.Select(f => f.Counter)];
            _frames.Clear();
            _recent.Clear();
            _openFailures.Clear();
            _paintOrders.Clear();
            _recentOrders.Clear();
            _pagesThatCannotSay.Clear();
            _weights.Clear();
            _frameBytes = 0;
            idleTimer = _idleTimer;
            _idleTimer = null;
        }

        idleTimer?.Dispose();

        foreach (Counter<HtmlFrame> frame in frames)
        {
            frame.Release();
        }

        foreach (PageEntry page in pages)
        {
            page.Close();
        }
    }

    private static double Clamp(double seconds, double? duration)
    {
        seconds = double.IsFinite(seconds) ? Math.Max(0, seconds) : 0;
        return duration is { } length and > 0 ? Math.Min(seconds, length) : seconds;
    }

    private static PageKey KeyOf(HtmlPageRequest request, long revision)
        => new(request.Folder, request.EntryFile, request.Width, request.Height, request.DeviceScaleFactor, revision);

    private static double ValidFrameRate(double frameRate) => frameRate > 0 && double.IsFinite(frameRate) ? frameRate : 30;

    // The time a frame is drawn at is what makes its pixels, so it is what the frame is kept by: frame 15 of 30 fps and frame 30 of
    // 60 fps are the same frame, and frame 15 of 60 fps is not.
    private static FrameKey MakeKey(PageKey page, double seconds, double fps, string variablesJson, HtmlClipSet? clips)
        => new(page, Math.Round(seconds * fps) / fps, variablesJson, clips);

    // The tab that draws a frame in the lane. A lane besides the first is a tab that is opened when a frame asks for two renders of the page
    // at once, and it is opened for the frames after it: a frame does not wait for a browser to start, so until the lane is open the frame
    // is drawn by the first one.
    private PageEntry GetEntry(PageKey page, int lane, HtmlPageRequest request, CancellationToken cancellationToken)
    {
        if (lane > 0 && lane < MaxLanes && TryGetLane(page, lane, request) is { } extra)
        {
            return extra;
        }

        return GetOrOpenPage(page, request, cancellationToken);
    }

    // The open tab of the lane, or null: it is not there, in which case it starts to open, or it is opening.
    private PageEntry? TryGetLane(PageKey page, int lane, HtmlPageRequest request)
    {
        var key = new InstanceKey(page, lane);
        PageEntry entry;
        lock (_lock)
        {
            if (_pages.TryGetValue(key, out PageEntry? existing))
            {
                existing.LastUsed = ++_clock;
                existing.LastTick = Environment.TickCount64;
                return existing.IsOpen ? existing : null;
            }

            // A lane is a copy of the page that is open, and only of a page that is.
            if (!_pages.TryGetValue(new InstanceKey(page, 0), out PageEntry? first)
                || !first.IsOpen
                || _openFailures.TryGetValue(key, out OpenFailure failure) && Environment.TickCount64 - failure.At < OpenRetryDelay.TotalMilliseconds
                || _pages.Keys.Count(static k => k.Lane > 0) >= MaxExtraLanes)
            {
                return null;
            }

            entry = new PageEntry(key) { LastUsed = ++_clock, LastTick = Environment.TickCount64 };
            _pages[key] = entry;
        }

        // Opened on a dedicated background worker, behind the gate that frames of the lane wait at, so that none of them waits for it.
        EnqueueBackgroundWork(() => OpenExtra(entry, request));
        return null;
    }

    private int GetMaxBackgroundWorkers()
    {
        int openPages = Math.Max(1, MaxOpenPages);
        int extraLanes = Math.Max(0, MaxExtraLanes);
        int maxLanes = Math.Max(1, MaxLanes);
        return Math.Clamp(Math.Max(openPages + extraLanes, maxLanes) + 2, 4, 16);
    }

    private void EnqueueBackgroundWork(Action work)
    {
        bool spawnWorker = false;
        lock (_workerGate)
        {
            _workerQueue.Enqueue(work);
            int unoccupiedWorkers = _workerCount - _busyWorkerCount;
            if (_idleWorkerCount > 0)
            {
                Monitor.Pulse(_workerGate);
            }

            if (unoccupiedWorkers < _workerQueue.Count && _workerCount < GetMaxBackgroundWorkers())
            {
                _workerCount++;
                spawnWorker = true;
            }
        }

        if (!spawnWorker)
        {
            return;
        }

        Interlocked.Increment(ref _createdWorkerThreadCount);
        var thread = new Thread(RunBackgroundWorker)
        {
            IsBackground = true,
            Name = "HtmlFrameServiceWorker",
        };
        try
        {
            thread.Start();
        }
        catch
        {
            lock (_workerGate)
            {
                _workerCount--;
            }

            throw;
        }
    }

    private void RunBackgroundWorker()
    {
        bool decremented = false;
        try
        {
            while (true)
            {
                Action work;
                lock (_workerGate)
                {
                    while (_workerQueue.Count == 0)
                    {
                        _idleWorkerCount++;
                        bool pulsed;
                        try
                        {
                            pulsed = Monitor.Wait(_workerGate, _workerIdleTimeout);
                        }
                        finally
                        {
                            _idleWorkerCount--;
                        }

                        if (_workerQueue.Count > 0)
                        {
                            break;
                        }

                        if (!pulsed)
                        {
                            _workerCount--;
                            decremented = true;
                            return;
                        }
                    }

                    work = _workerQueue.Dequeue();
                    _busyWorkerCount++;
                }

                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "An HTML background worker task threw an unhandled exception");
                }
                finally
                {
                    lock (_workerGate)
                    {
                        _busyWorkerCount--;
                    }
                }
            }
        }
        finally
        {
            if (!decremented)
            {
                lock (_workerGate)
                {
                    _workerCount--;
                }
            }
        }
    }

    private void OpenExtra(PageEntry entry, HtmlPageRequest request)
    {
        BeforeOpening?.Invoke(entry.Key.Lane);
        lock (entry.Gate)
        {
            // The tab was closed to make room, or with the others, before this had the gate: nothing is left that it could be opened for, and
            // a page that was opened for it now would stay open, since nobody closes an entry that was closed.
            if (entry.IsClosed)
            {
                return;
            }

            try
            {
                Open(entry, request, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "A second tab of an HTML page could not be opened; the frames are drawn by the first");
                return;
            }
        }

        // It is open, and unused until a frame asks for it: it is closed if none does for as long as a lane may go unused.
        lock (_lock)
        {
            entry.LastTick = Environment.TickCount64;
            ArmIdleTimer();
        }
    }

    // Closes the lanes besides the first that have not drawn for ExtraLaneIdle: each is a browser tab that holds the memory of a page. A timer
    // calls it, when the first of them is due, and it sets the timer again for the next.
    private void CloseIdleLanes()
    {
        List<PageEntry>? idle = null;
        long now = Environment.TickCount64;
        lock (_lock)
        {
            foreach ((InstanceKey key, PageEntry entry) in _pages)
            {
                if (key.Lane > 0
                    && entry.IsOpen
                    && Volatile.Read(ref entry.ActiveDraws) == 0
                    && now - entry.LastTick >= _extraLaneIdle.TotalMilliseconds)
                {
                    (idle ??= []).Add(entry);
                }
            }

            if (idle is not null)
            {
                foreach (PageEntry entry in idle)
                {
                    _pages.Remove(entry.Key);
                }
            }

            ArmIdleTimer();
        }

        if (idle is not null)
        {
            foreach (PageEntry entry in idle)
            {
                entry.Close();
            }
        }
    }

    // Under _lock. Wakes the service when the first of the lanes besides the first is due to be closed, which is ExtraLaneIdle after it was
    // last used; one that is used meanwhile is found not to be due then, and the timer is set for the next.
    private void ArmIdleTimer()
    {
        long now = Environment.TickCount64;
        long idleMs = Math.Max(1, (long)_extraLaneIdle.TotalMilliseconds);
        long due = long.MaxValue;
        foreach ((InstanceKey key, PageEntry entry) in _pages)
        {
            if (key.Lane > 0 && entry.IsOpen)
            {
                long lastActive = Volatile.Read(ref entry.ActiveDraws) > 0
                    ? Math.Max(entry.LastTick, now)
                    : entry.LastTick;
                due = Math.Min(due, lastActive + idleMs);
            }
        }

        if (due == long.MaxValue)
        {
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }

        _idleTimer ??= new Timer(static state => ((HtmlFrameService)state!).CloseIdleLanes(), this, Timeout.Infinite, Timeout.Infinite);
        _idleTimer.Change(Math.Max(1, due - now), Timeout.Infinite);
    }

    private PageEntry GetOrOpenPage(PageKey page, HtmlPageRequest request, CancellationToken cancellationToken)
    {
        var key = new InstanceKey(page, 0);
        while (true)
        {
            List<PageEntry>? evicted = null;
            PageEntry entry;
            lock (_lock)
            {
                if (_pages.TryGetValue(key, out PageEntry? existing))
                {
                    existing.LastUsed = ++_clock;
                    existing.LastTick = Environment.TickCount64;
                    entry = existing;
                }
                else
                {
                    if (_openFailures.TryGetValue(key, out OpenFailure failure))
                    {
                        if (Environment.TickCount64 - failure.At < OpenRetryDelay.TotalMilliseconds)
                        {
                            throw new HtmlPageException(failure.Message, failure.Kind);
                        }

                        _openFailures.Remove(key);
                    }

                    entry = new PageEntry(key) { LastUsed = ++_clock, LastTick = Environment.TickCount64 };
                    if (_pages.Count(static p => p.Key.Lane == 0) >= MaxOpenPages)
                    {
                        // The page used longest ago goes, and its lanes with it: a lane is a copy of a page that is no longer open.
                        InstanceKey oldest = _pages.Where(static p => p.Key.Lane == 0).MinBy(static p => p.Value.LastUsed).Key;
                        evicted = [];
                        foreach (InstanceKey other in _pages.Keys.Where(k => k.Page == oldest.Page).ToArray())
                        {
                            evicted.Add(_pages[other]);
                            _pages.Remove(other);
                        }
                    }

                    _pages[key] = entry;
                }
            }

            if (evicted is not null)
            {
                foreach (PageEntry closing in evicted)
                {
                    closing.Close();
                }
            }

            if (!entry.IsOpen)
            {
                BeforeOpening?.Invoke(0);
            }

            // Several clips can ask for one page at once: the first opens it, and the others wait here for it.
            lock (entry.Gate)
            {
                if (entry.IsOpen)
                {
                    return entry;
                }

                // The page was evicted to make room, or closed with the others, before it was opened (frames of several pages drawn at once
                // evict an entry that is not open yet): a page that was opened for it now would stay open. Another entry is made.
                if (entry.IsClosed)
                {
                    continue;
                }

                if (entry.Failed)
                {
                    // The one that was opening it failed and told the others by this; they ask again.
                    continue;
                }

                Open(entry, request, cancellationToken);
                return entry;
            }
        }
    }

    // Opens the page of the entry, under its gate, and records what it said of itself; a page that cannot be opened is forgotten, and
    // not tried again for a while.
    private void Open(PageEntry entry, HtmlPageRequest request, CancellationToken cancellationToken)
    {
        InstanceKey key = entry.Key;
        try
        {
            entry.Page = _provider.Open(request, cancellationToken);
        }
        catch (Exception ex)
        {
            entry.Failed = true;
            HtmlPageException? failure = ex as HtmlPageException;
            if (ex is not OperationCanceledException)
            {
                failure ??= new HtmlPageException($"The page could not be opened: {ex.Message}", HtmlPageFailure.Failed, ex);
            }

            lock (_lock)
            {
                if (_pages.TryGetValue(key, out PageEntry? current) && ReferenceEquals(current, entry))
                {
                    _pages.Remove(key);
                }

                // A browser that is not installed, or is being downloaded, is found out at once, and may be installed by the next frame.
                if (failure is { Failure: not (HtmlPageFailure.RendererMissing or HtmlPageFailure.RendererInstalling) })
                {
                    _openFailures[key] = new OpenFailure(Environment.TickCount64, failure.Message, failure.Failure);
                }
            }

            if (failure is null || ReferenceEquals(failure, ex))
            {
                throw;
            }

            throw failure;
        }

        RecordDuration(entry, request.VariablesJson ?? NoVariables);
        lock (_lock)
        {
            _openFailures.Remove(key);
        }
    }

    // Under the gate of the entry, after a call into its page. A page says its length each time that it is opened, drawn or asked, and a page
    // that took it from a variable says another for values that it loads again for: what it says now is its length for the variables of the
    // call. It is kept by the variables, for every tab, which is what a frame is held to the end of the page by, and for the clips that ask
    // how long their page is.
    private double? RecordDuration(PageEntry entry, string variablesJson)
    {
        double? duration = entry.Page.HasFrameContract ? entry.Page.Duration : null;
        PageKey page = entry.Key.Page;
        lock (_lock)
        {
            KeepDuration(new DurationKey(page, variablesJson), duration, replace: true);
            // That of an earlier text is not how long the file is.
            if (page.Revision >= 0)
            {
                _knownDurations[(page.Folder, page.EntryFile)] = duration;
            }
        }

        return duration;
    }

    // Under _lock. The values of a clip that animate are a set for each frame, so the lengths are let go of at a limit; the ones that are kept
    // with a frame come back with it (TryGetCached).
    private void KeepDuration(DurationKey key, double? duration, bool replace)
    {
        if (_durations.ContainsKey(key))
        {
            if (replace)
            {
                _durations[key] = duration;
            }

            return;
        }

        if (_durations.Count >= Math.Max(1, MaxDurations))
        {
            _durations.Clear();
        }

        _durations[key] = duration;
    }

    private void Drop(PageEntry entry)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(entry.Key, out PageEntry? current) && ReferenceEquals(current, entry))
            {
                _pages.Remove(entry.Key);
            }
        }

        entry.Close();
    }

    private bool TryGetCached(FrameKey key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Counter<HtmlFrame>? counter)
    {
        lock (_lock)
        {
            if (_frames.TryGetValue(key, out FrameEntry? entry) && entry.Counter.TryAddRef())
            {
                _recent.Remove(entry.Node);
                _recent.AddFirst(entry.Node);
                // The page is not asked for a frame that is served from here, so a length that the limit let go of while the frame was kept
                // would not be said again, and the clip that shows the frame would not know how long its page is: it comes back with the frame.
                KeepDuration(new DurationKey(key.Page, key.Variables), entry.Duration, replace: false);
                counter = entry.Counter;
                return true;
            }
        }

        counter = null;
        return false;
    }

    // A frame that stands for the frame of another time says there what the page reported at its own: the clip that shows it reports it, and
    // the page may not have reported it at that other time. A frame with something to say is therefore not one that a page is asked to
    // stand in for a later time; the page is drawn there, and what it reports then is what that frame says.
    private bool TryGetCachedWithoutWarnings(FrameKey key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Counter<HtmlFrame>? counter)
    {
        if (TryGetCached(key, out counter))
        {
            if (counter.Value.Warnings.Count == 0)
            {
                return true;
            }

            counter.Release();
            counter = null;
        }

        return false;
    }

    // Under _lock. An answer kept without the styles does not serve a question that wants them.
    private bool TryGetClips(OrderKey key, bool includeStyles, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IReadOnlyDictionary<string, HtmlClipPaintInfo>? clips)
    {
        if (_paintOrders.TryGetValue(key, out ClipsEntry? entry) && (entry.HasStyles || !includeStyles))
        {
            _recentOrders.Remove(entry.Node);
            _recentOrders.AddFirst(entry.Node);
            clips = entry.Clips;
            return true;
        }

        clips = null;
        return false;
    }

    // Under _lock. A page that cannot say is remembered for the page, and not for a time: it is the page that cannot.
    private void KeepClips(OrderKey key, IReadOnlyDictionary<string, HtmlClipPaintInfo>? clips, bool hasStyles)
    {
        if (clips is null)
        {
            _pagesThatCannotSay.Add(key.Page);
            return;
        }

        if (_paintOrders.TryGetValue(key, out ClipsEntry? old))
        {
            _recentOrders.Remove(old.Node);
        }

        var node = new LinkedListNode<OrderKey>(key);
        _recentOrders.AddFirst(node);
        _paintOrders[key] = new ClipsEntry(clips, hasStyles, node);
        while (_paintOrders.Count > Math.Max(1, MaxPaintOrders))
        {
            LinkedListNode<OrderKey> last = _recentOrders.Last!;
            _recentOrders.RemoveLast();
            _paintOrders.Remove(last.Value);
        }
    }

    private bool IsKept(FrameKey key, Counter<HtmlFrame> counter)
    {
        lock (_lock)
        {
            return _frames.TryGetValue(key, out FrameEntry? entry) && ReferenceEquals(entry.Counter, counter);
        }
    }

    // The frame of an earlier time stands for the frame of this time, as the page says it is as it was: kept under this time as well, with a
    // reference of its own. The pixels are the same, so they are counted once, and only until the last of the times that hold them goes.
    private void KeepAlias(FrameKey key, Counter<HtmlFrame> counter, double? duration)
    {
        counter.AddRef();
        try
        {
            Keep(key, counter, counter.Value.ByteCount, duration);
        }
        catch
        {
            if (!IsKept(key, counter))
            {
                counter.Release();
            }

            throw;
        }
    }

    // The length is the one that the page said for the variables of the frame when it was drawn.
    private void Keep(FrameKey key, Counter<HtmlFrame> counter, long bytes, double? duration)
    {
        List<Counter<HtmlFrame>>? released = null;
        lock (_lock)
        {
            // The new entry is weighed before the one it replaces is let go, so a picture that is kept again under the same time is not
            // taken off the scale for a moment.
            Weigh(counter, bytes);
            if (_frames.TryGetValue(key, out FrameEntry? old))
            {
                (released ??= []).Add(old.Counter);
                _recent.Remove(old.Node);
                Unweigh(old.Counter);
            }

            var node = new LinkedListNode<FrameKey>(key);
            _recent.AddFirst(node);
            _frames[key] = new FrameEntry(counter, node, duration);
            while ((_frameBytes > FrameBudgetBytes || _frames.Count > MaxFrameEntries) && _recent.Count > 1)
            {
                LinkedListNode<FrameKey> last = _recent.Last!;
                _recent.RemoveLast();
                FrameEntry victim = _frames[last.Value];
                _frames.Remove(last.Value);
                Unweigh(victim.Counter);
                (released ??= []).Add(victim.Counter);
            }
        }

        if (released is not null)
        {
            foreach (Counter<HtmlFrame> frame in released)
            {
                frame.Release();
            }
        }
    }

    // Under _lock. A picture weighs what it is once, however many of the entries hold it: a frame that stands for the frames of other times
    // is the same picture, and while any of them is kept the picture is in memory. Counted by the entry, an alias that weighs nothing would
    // go on holding the picture after the entry that weighs it was pushed out, and the cache would hold more than the budget says.
    private void Weigh(Counter<HtmlFrame> counter, long bytes)
    {
        if (_weights.TryGetValue(counter, out Weight? weight))
        {
            weight.Entries++;
            return;
        }

        _weights[counter] = new Weight(bytes) { Entries = 1 };
        _frameBytes += bytes;
    }

    // Under _lock. The bytes are given back when the last entry that holds the picture goes.
    private void Unweigh(Counter<HtmlFrame> counter)
    {
        Weight weight = _weights[counter];
        if (--weight.Entries == 0)
        {
            _weights.Remove(counter);
            _frameBytes -= weight.Bytes;
        }
    }

    private readonly record struct OpenFailure(long At, string Message, HtmlPageFailure Kind);

    private readonly record struct DrawingEntry(TaskCompletionSource Done, int Lane, bool CanFallbackToLane0);

    private readonly record struct PageKey(string Folder, string EntryFile, int Width, int Height, float Scale, long Revision);

    // A page is open in one tab for each lane it is drawn in; the lane is not part of what a frame is, so frames are kept by PageKey.
    private readonly record struct InstanceKey(PageKey Page, int Lane);

    // What a tab drew last of a page: the parts, with the variables that make the page.
    private readonly record struct DrawnKey(HtmlClipSet? Clips, string Variables);

    private readonly record struct FrameKey(PageKey Page, double Seconds, string Variables, HtmlClipSet? Clips);

    private readonly record struct DurationKey(PageKey Page, string Variables);

    // The order of the clips of a page does not depend on the scale it is drawn at.
    private readonly record struct OrderPage(string Folder, string EntryFile, int Width, int Height, long Revision);

    // It is the order of a page at a time, as the variables make the page.
    private readonly record struct OrderKey(OrderPage Page, string Variables, double Seconds);

    private sealed record FrameEntry(Counter<HtmlFrame> Counter, LinkedListNode<FrameKey> Node, double? Duration);

    /// <summary>What a picture weighs, and how many entries of the cache hold it.</summary>
    private sealed class Weight(long bytes)
    {
        public long Bytes { get; } = bytes;

        public int Entries { get; set; }
    }

    /// <summary>What a page said of its clips at a time, whether that has the styles, and its place in the list of those used lately.</summary>
    private sealed record ClipsEntry(IReadOnlyDictionary<string, HtmlClipPaintInfo> Clips, bool HasStyles, LinkedListNode<OrderKey> Node);

    private sealed class PageEntry(InstanceKey key)
    {
        // The most that a tab remembers of what it drew: frames of a page that is drawn with variables that animate are each of their own.
        private const int MaxDrawn = 64;

        private IHtmlPage? _page;
        private long _lastTick;

        public readonly Lock Gate = new();

        public InstanceKey Key { get; } = key;

        public IHtmlPage Page
        {
            get => Volatile.Read(ref _page)!;
            set => Volatile.Write(ref _page, value);
        }

        public long LastUsed { get; set; }

        /// <summary>When the tab was last asked for or finished drawing, as <see cref="Environment.TickCount64"/> says.</summary>
        public long LastTick
        {
            get => Volatile.Read(ref _lastTick);
            set => Volatile.Write(ref _lastTick, value);
        }

        /// <summary>Number of in-flight draws currently assigned to this tab; updated via Interlocked.</summary>
        public int ActiveDraws;

        /// <summary>Consecutive newly rendered (non-reused) frames per clip set/variables (tracked on lane 0 under <see cref="_lock"/>).</summary>
        private readonly Dictionary<DrawnKey, int> _freshDraws = [];

        public int GetFreshDraws(DrawnKey parts) => _freshDraws.GetValueOrDefault(parts);

        public void RecordFreshDraw(DrawnKey parts, bool reused)
        {
            if (reused)
            {
                _freshDraws[parts] = 0;
                return;
            }

            if (_freshDraws.Count >= MaxDrawn && !_freshDraws.ContainsKey(parts))
            {
                _freshDraws.Clear();
            }

            _freshDraws[parts] = Math.Min(_freshDraws.GetValueOrDefault(parts) + 1, 8);
        }

        public bool Failed { get; set; }

        public bool IsOpen => Volatile.Read(ref _page) is not null;

        /// <summary>Where the frame that this tab drew last of some parts is kept; read and written under <see cref="Gate"/>.</summary>
        public Dictionary<DrawnKey, FrameKey> Drawn { get; } = [];

        public void Remember(DrawnKey parts, FrameKey frame)
        {
            if (Drawn.Count >= MaxDrawn && !Drawn.ContainsKey(parts))
            {
                Drawn.Clear();
            }

            Drawn[parts] = frame;
        }

        /// <summary>Whether the page was closed; read under <see cref="Gate"/>.</summary>
        public bool IsClosed { get; private set; }

        public void Close()
        {
            // A page that is being drawn finishes first; closing waits for the gate.
            lock (Gate)
            {
                IsClosed = true;
                try
                {
                    Page?.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "A page did not close cleanly");
                }
            }
        }
    }
}
