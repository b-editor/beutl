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
    private readonly Dictionary<PageKey, PageEntry> _pages = [];
    private readonly Dictionary<DurationKey, double?> _durations = [];
    private readonly Dictionary<(string Folder, string EntryFile), double?> _knownDurations = [];
    private readonly Dictionary<PageKey, OpenFailure> _openFailures = [];
    private readonly Dictionary<FrameKey, FrameEntry> _frames = [];
    private readonly Dictionary<OrderKey, ClipsEntry> _paintOrders = [];
    private readonly LinkedList<OrderKey> _recentOrders = new();
    private readonly HashSet<OrderPage> _pagesThatCannotSay = [];
    private readonly LinkedList<FrameKey> _recent = new();
    private long _frameBytes;
    private long _clock;

    private HtmlFrameService(IHtmlPageProvider provider) => _provider = provider;

    internal static ILogger Logger => Log.GetLoggerOnceConfigured(ref s_logger, typeof(HtmlFrameService));

    /// <summary>The most memory the frames of one provider may hold, besides the ones that clips are drawing.</summary>
    internal long FrameBudgetBytes { get; set; } = 192L * 1024 * 1024;

    /// <summary>The most pages one provider keeps open; the one used longest ago closes when another needs the room.</summary>
    internal int MaxOpenPages { get; set; } = 6;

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
        var page = new PageKey(request.Folder, request.EntryFile, request.Width, request.Height, request.DeviceScaleFactor, revision);
        double fps = frameRate > 0 && double.IsFinite(frameRate) ? frameRate : 30;

        lock (_lock)
        {
            if (_durations.TryGetValue(new DurationKey(page, variablesJson), out double? known))
            {
                seconds = Clamp(seconds, known);
            }
        }

        FrameKey key = MakeKey(page, seconds, fps, variablesJson, clips);
        if (TryGetCached(key, out Counter<HtmlFrame>? cached))
        {
            return cached;
        }

        while (true)
        {
            PageEntry entry = GetOrOpenPage(page, request with { VariablesJson = variablesJson }, cancellationToken);
            lock (entry.Gate)
            {
                if (entry.IsClosed)
                {
                    // The page was closed to make room, or with the others, while this frame waited for it: ask again.
                    continue;
                }

                // The duration is known now, if the page said it for these variables, and a frame past the page's end is the frame at
                // its end. A page can give its length from a variable, and that of other variables is not known.
                seconds = Clamp(seconds, entry.DurationFor(variablesJson));
                key = MakeKey(page, seconds, fps, variablesJson, clips);
                if (TryGetCached(key, out cached))
                {
                    return cached;
                }

                HtmlFrame frame;
                try
                {
                    frame = clips is null
                        ? entry.Page.RenderFrame(key.Seconds, variablesJson, (string?)null, cancellationToken)
                        : entry.Page.RenderFrame(key.Seconds, variablesJson, clips, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not HtmlPageException)
                {
                    Drop(page, entry);
                    throw new HtmlPageException($"The page could not be drawn: {ex.Message}", HtmlPageFailure.Failed, ex);
                }
                catch (HtmlPageException)
                {
                    Drop(page, entry);
                    throw;
                }

                // A frame is shared by the clips that draw it, so it is never written again.
                frame.SetImmutable();
                // The counter starts with the cache's reference. The caller's is added before the frame is published: from then on a
                // frame that another page draws, on another thread, can push this one out of the cache, which releases the cache's
                // reference, and a reference added after that would find the bitmap disposed.
                var counter = new Counter<HtmlFrame>(frame, null);
                counter.AddRef();
                try
                {
                    Keep(key, counter, frame.ByteCount);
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

                return counter;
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
        var page = new PageKey(request.Folder, request.EntryFile, request.Width, request.Height, request.DeviceScaleFactor, revision);
        double fps = frameRate > 0 && double.IsFinite(frameRate) ? frameRate : 30;

        lock (_lock)
        {
            if (_durations.TryGetValue(new DurationKey(page, variablesJson), out double? known))
            {
                seconds = Clamp(seconds, known);
            }
        }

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

                seconds = Clamp(seconds, entry.DurationFor(variablesJson));
                double time = MakeKey(page, seconds, fps, variablesJson, clips).Seconds;
                HtmlFrame frame;
                try
                {
                    frame = entry.Page.RenderFrame(time, variablesJson, clips, backdrop, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not HtmlPageException)
                {
                    Drop(page, entry);
                    throw new HtmlPageException($"The page could not be drawn: {ex.Message}", HtmlPageFailure.Failed, ex);
                }
                catch (HtmlPageException)
                {
                    Drop(page, entry);
                    throw;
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
        var page = new PageKey(request.Folder, request.EntryFile, request.Width, request.Height, request.DeviceScaleFactor, revision);
        var ofPage = new OrderPage(request.Folder, request.EntryFile, request.Width, request.Height, revision);
        double fps = frameRate > 0 && double.IsFinite(frameRate) ? frameRate : 30;
        double at = Math.Round(seconds * fps) / fps;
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

            if (!_pages.ContainsKey(page))
            {
                foreach (PageKey other in _pages.Keys)
                {
                    if (other with { Scale = page.Scale } == page)
                    {
                        page = other;
                        open = open with { DeviceScaleFactor = other.Scale };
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

                // A time past the end of the page is its end, as it is for a frame, and it is one answer.
                double time = Clamp(at, entry.DurationFor(variablesJson));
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
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not HtmlPageException)
                {
                    Drop(page, entry);
                    throw new HtmlPageException($"The page could not be asked for its clips: {ex.Message}", HtmlPageFailure.Failed, ex);
                }
                catch (HtmlPageException)
                {
                    Drop(page, entry);
                    throw;
                }

                lock (_lock)
                {
                    KeepClips(key, clips, includeStyles);
                }

                return clips;
            }
        }
    }

    /// <summary>Opens the page, if it is not open, and says how long it is.</summary>
    /// <returns>The length in seconds from <c>window.__hf.duration</c>, or null when the page does not say.</returns>
    /// <exception cref="HtmlPageException">The page could not be opened.</exception>
    public double? GetDuration(HtmlPageRequest request, long revision, CancellationToken cancellationToken)
    {
        var page = new PageKey(request.Folder, request.EntryFile, request.Width, request.Height, request.DeviceScaleFactor, revision);
        return GetOrOpenPage(page, request, cancellationToken).Duration;
    }

    /// <summary>Says how long the page of this file is, when a page of it has been opened; it opens nothing.</summary>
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

    /// <summary>Closes every page, and lets go of every frame; clips that are drawing a frame keep theirs.</summary>
    public void Clear()
    {
        List<PageEntry> pages;
        List<Counter<HtmlFrame>> frames;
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
            _frameBytes = 0;
        }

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

    // The time a frame is drawn at is what makes its pixels, so it is what the frame is kept by: frame 15 of 30 fps and frame 30 of
    // 60 fps are the same frame, and frame 15 of 60 fps is not.
    private static FrameKey MakeKey(PageKey page, double seconds, double fps, string variablesJson, HtmlClipSet? clips)
        => new(page, Math.Round(seconds * fps) / fps, variablesJson, clips);

    private PageEntry GetOrOpenPage(PageKey key, HtmlPageRequest request, CancellationToken cancellationToken)
    {
        while (true)
        {
            PageEntry? evicted = null;
            PageEntry entry;
            lock (_lock)
            {
                if (_pages.TryGetValue(key, out PageEntry? existing))
                {
                    existing.LastUsed = ++_clock;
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

                    entry = new PageEntry { LastUsed = ++_clock };
                    if (_pages.Count >= MaxOpenPages)
                    {
                        KeyValuePair<PageKey, PageEntry> oldest = _pages.MinBy(p => p.Value.LastUsed);
                        evicted = oldest.Value;
                        _pages.Remove(oldest.Key);
                    }

                    _pages[key] = entry;
                }
            }

            evicted?.Close();

            // Several clips can ask for one page at once: the first opens it, and the others wait here for it.
            lock (entry.Gate)
            {
                if (entry.IsOpen)
                {
                    return entry;
                }

                if (entry.Failed)
                {
                    // The one that was opening it failed and told the others by this; they ask again.
                    continue;
                }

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

                        // A browser that is not installed is found out at once, and may be installed by the next frame.
                        if (failure is { Failure: not HtmlPageFailure.RendererMissing })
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

                entry.Duration = entry.Page.HasFrameContract ? entry.Page.Duration : null;
                entry.DurationVariables = request.VariablesJson ?? NoVariables;
                lock (_lock)
                {
                    _durations[new DurationKey(key, entry.DurationVariables)] = entry.Duration;
                    _knownDurations[(key.Folder, key.EntryFile)] = entry.Duration;
                    _openFailures.Remove(key);
                }

                return entry;
            }
        }
    }

    private void Drop(PageKey key, PageEntry entry)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(key, out PageEntry? current) && ReferenceEquals(current, entry))
            {
                _pages.Remove(key);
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
                counter = entry.Counter;
                return true;
            }
        }

        counter = null;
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

    private void Keep(FrameKey key, Counter<HtmlFrame> counter, long bytes)
    {
        List<Counter<HtmlFrame>>? released = null;
        lock (_lock)
        {
            if (_frames.TryGetValue(key, out FrameEntry? old))
            {
                (released ??= []).Add(old.Counter);
                _recent.Remove(old.Node);
                _frameBytes -= old.Bytes;
            }

            var node = new LinkedListNode<FrameKey>(key);
            _recent.AddFirst(node);
            _frames[key] = new FrameEntry(counter, bytes, node);
            _frameBytes += bytes;
            while (_frameBytes > FrameBudgetBytes && _recent.Count > 1)
            {
                LinkedListNode<FrameKey> last = _recent.Last!;
                _recent.RemoveLast();
                FrameEntry victim = _frames[last.Value];
                _frames.Remove(last.Value);
                _frameBytes -= victim.Bytes;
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

    private readonly record struct OpenFailure(long At, string Message, HtmlPageFailure Kind);

    private readonly record struct PageKey(string Folder, string EntryFile, int Width, int Height, float Scale, long Revision);

    private readonly record struct FrameKey(PageKey Page, double Seconds, string Variables, HtmlClipSet? Clips);

    private readonly record struct DurationKey(PageKey Page, string Variables);

    // The order of the clips of a page does not depend on the scale it is drawn at.
    private readonly record struct OrderPage(string Folder, string EntryFile, int Width, int Height, long Revision);

    // It is the order of a page at a time, as the variables make the page.
    private readonly record struct OrderKey(OrderPage Page, string Variables, double Seconds);

    private sealed record FrameEntry(Counter<HtmlFrame> Counter, long Bytes, LinkedListNode<FrameKey> Node);

    /// <summary>What a page said of its clips at a time, whether that has the styles, and its place in the list of those used lately.</summary>
    private sealed record ClipsEntry(IReadOnlyDictionary<string, HtmlClipPaintInfo> Clips, bool HasStyles, LinkedListNode<OrderKey> Node);

    private sealed class PageEntry
    {
        public readonly Lock Gate = new();
        public IHtmlPage Page { get; set; } = null!;

        /// <summary>The page's length as it said it when it was opened, which is for the variables of <see cref="DurationVariables"/>.</summary>
        public double? Duration { get; set; }

        public string DurationVariables { get; set; } = NoVariables;

        /// <summary>The length for <paramref name="variablesJson"/>, or null when the page did not say it for those.</summary>
        public double? DurationFor(string variablesJson)
            => string.Equals(variablesJson, DurationVariables, StringComparison.Ordinal) ? Duration : null;

        public long LastUsed { get; set; }
        public bool Failed { get; set; }
        public bool IsOpen => Page is not null;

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
