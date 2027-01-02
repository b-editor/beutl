using System.Collections.Concurrent;
using Beutl.CefWorker.Hosting;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Html;

namespace Beutl.CefWorker;

/// <summary>Answers the host's requests: opens pages, renders their frames, and closes them.</summary>
internal sealed class WorkerHost
{
    private static readonly TimeSpan s_defaultShutdownTimeout = TimeSpan.FromSeconds(10);

    private readonly IpcConnection? _connection;
    private readonly SynchronizationContext _mainThread;
    private readonly object _stateLock = new();
    private readonly HashSet<Task> _inFlightRequests = [];
    private readonly CancellationTokenSource _shutdownCts = new();

    // Written on the CEF thread, read on any.
    private readonly ConcurrentDictionary<int, PageEntry> _pages = new();
    private int _nextPageId;
    private volatile bool _shuttingDown;

    public WorkerHost(IpcConnection connection, CefMainThread mainThread)
        : this((IpcConnection?)connection, (SynchronizationContext)mainThread)
    {
    }

    internal WorkerHost(IpcConnection? connection, SynchronizationContext mainThread)
    {
        _connection = connection;
        _mainThread = mainThread;
    }

    internal Func<PageSession, CancellationToken, Task<PageInfo>>? OpenSessionOverride { get; set; }

    internal Func<PageSession, Task>? CloseSessionOverride { get; set; }

    internal TimeSpan ShutdownTimeout { get; set; } = s_defaultShutdownTimeout;

    internal int PageCount => _pages.Count;

    internal int InFlightRequestCount
    {
        get
        {
            lock (_stateLock)
            {
                return _inFlightRequests.Count;
            }
        }
    }

    internal sealed class PageEntry(PageSession session, SharedMemoryBuffer buffer, long frameBytes)
    {
        public PageSession Session { get; } = session;

        public SharedMemoryBuffer Buffer { get; } = buffer;

        public long FrameBytes { get; } = frameBytes;

        // A page paints one frame at a time.
        public SemaphoreSlim Gate { get; } = new(1, 1);

        // Cancelled when the page is being closed so in-flight renders exit promptly before teardown.
        public CancellationTokenSource Lifetime { get; } = new();

        public volatile bool Closed;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using CancellationTokenRegistration cancelRegistration = ct.Register(
            static state => ((WorkerHost)state!).BeginShutdown(),
            this);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                IpcMessage? message;
                try
                {
                    message = await _connection!.ReceiveAsync(ct);
                }
                catch (IOException)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (message == null)
                {
                    break;
                }

                if (message.Type == MessageType.Shutdown)
                {
                    await SafeSendAsync(IpcMessage.CreateSimple(message.Id, MessageType.Shutdown), ct);
                    break;
                }

                // Requests run side by side; the pages and the CEF thread order what has to be ordered.
                _ = StartRequest(message);
            }
        }
        finally
        {
            await CloseAllAsync();
        }
    }

    internal Task StartRequest(IpcMessage message)
        => TrackRequest(() => HandleAsync(message, _shutdownCts.Token));

    internal Task TrackRequest(Func<Task> work)
    {
        Task? task = null;
        lock (_stateLock)
        {
            if (_shuttingDown)
            {
                return Task.CompletedTask;
            }

            task = Task.Run(async () =>
            {
                try
                {
                    await work();
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _inFlightRequests.Remove(task!);
                    }
                }
            }, CancellationToken.None);

            _inFlightRequests.Add(task);
        }

        return task;
    }

    private void BeginShutdown()
    {
        lock (_stateLock)
        {
            _shuttingDown = true;
        }

        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task HandleAsync(IpcMessage message, CancellationToken ct)
    {
        IpcMessage response;
        try
        {
            response = message.Type switch
            {
                MessageType.OpenHtmlPage => await _mainThread.InvokeAsync(() => OpenPageAsync(message, ct)),
                MessageType.RenderHtmlFrame => await RenderFrameAsync(message, ct),
                MessageType.QueryHtmlPage => await QueryPageAsync(message, ct),
                MessageType.MeasureHtmlClips => await MeasureClipsAsync(message, ct),
                MessageType.CloseHtmlPage => await ClosePageAsync(message),
                MessageType.QueryHtmlWorker => QueryWorker(message),
                _ => IpcMessage.CreateError(message.Id, $"Unknown message type: {message.Type}"),
            };
        }
        catch (Exception ex)
        {
            if (!_shuttingDown || ex is not OperationCanceledException)
            {
                WorkerLog.Warning($"{message.Type} failed: {ex.Message}");
            }

            response = IpcMessage.CreateError(message.Id, ex.Message, ex.StackTrace);
        }

        await SafeSendAsync(response, ct);
    }

    private async Task SafeSendAsync(IpcMessage response, CancellationToken ct)
    {
        if (_connection is null)
        {
            return;
        }

        try
        {
            await _connection.SendAsync(response, ct);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static IpcMessage QueryWorker(IpcMessage message)
    {
        SandboxDecision sandbox = CefHost.Sandbox;
        return IpcMessage.Create(message.Id, MessageType.QueryHtmlWorkerResult, new HtmlWorkerInfoResponse
        {
            CefVersion = CefPin.Version,
            Platform = CefPin.CurrentPlatform ?? "",
            SandboxEnabled = sandbox.Enabled,
            SandboxNote = sandbox.Note,
        });
    }

    private async Task<IpcMessage> OpenPageAsync(IpcMessage message, CancellationToken ct)
    {
        if (_shuttingDown)
        {
            throw new OperationCanceledException("The worker is shutting down.");
        }

        ct.ThrowIfCancellationRequested();

        HtmlOpenPageRequest request = message.GetPayload<HtmlOpenPageRequest>()
            ?? throw new InvalidOperationException("Missing payload for OpenHtmlPage.");
        if (request.Width <= 0 || request.Height <= 0 || request.Width > 16384 || request.Height > 16384)
        {
            throw new ArgumentOutOfRangeException(nameof(request), $"A page of {request.Width}x{request.Height} cannot be drawn.");
        }

        float scale = request.DeviceScaleFactor > 0 ? request.DeviceScaleFactor : 1f;
        long frameBytes = (long)Math.Round(request.Width * (double)scale) * (long)Math.Round(request.Height * (double)scale) * 4;
        if (request.BufferCapacity < frameBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(request), $"The buffer holds {request.BufferCapacity} bytes; a frame needs {frameBytes}.");
        }

        var buffer = SharedMemoryBuffer.Open(request.BufferName, request.BufferCapacity);
        // The host mapped the buffer before it named it, so both ends hold it now. Nothing reopens it by name, and a page
        // can take seconds to load: remove the name at once, so that an editor that crashes meanwhile leaves no file. The
        // host removes it again when it hears the answer.
        buffer.UnlinkBacking();
        var session = new PageSession(new PageOptions(
            request.RootDirectory,
            request.EntryFile,
            request.Width,
            request.Height,
            scale,
            request.VariablesJson,
            TimeSpan.FromMilliseconds(request.ReadyTimeoutMilliseconds),
            TimeSpan.FromMilliseconds(request.FrameTimeoutMilliseconds),
            request.AllowSharedTextures,
            request.EntryText));
        try
        {
            PageInfo info = OpenSessionOverride is { } openOverride
                ? await openOverride(session, ct)
                : await session.OpenAsync(ct);

            int id = 0;
            bool registered = false;
            lock (_stateLock)
            {
                if (!_shuttingDown)
                {
                    id = ++_nextPageId;
                    _pages[id] = new PageEntry(session, buffer, frameBytes);
                    registered = true;
                }
            }

            if (!registered)
            {
                throw new OperationCanceledException("The worker is shutting down.");
            }

            return IpcMessage.Create(message.Id, MessageType.OpenHtmlPageResult, new HtmlOpenPageResponse
            {
                PageId = id,
                HasFrameContract = info.HasFrameContract,
                Duration = info.Duration,
                DeclarationsJson = info.DeclarationsJson,
                PixelWidth = session.PixelWidth,
                PixelHeight = session.PixelHeight,
                LoadMilliseconds = info.LoadMilliseconds,
                Warnings = [.. info.Warnings],
                SharedTextureKind = info.SharedTextureKind,
            });
        }
        catch
        {
            try
            {
                await CloseSessionAsync(session);
            }
            finally
            {
                buffer.Dispose();
            }

            throw;
        }
    }

    private async Task<IpcMessage> RenderFrameAsync(IpcMessage message, CancellationToken ct)
    {
        HtmlRenderFrameRequest request = message.GetPayload<HtmlRenderFrameRequest>()
            ?? throw new InvalidOperationException("Missing payload for RenderHtmlFrame.");
        return await WithPageAsync(request.PageId, async (entry, pageCt) =>
        {
            long offset = request.Slot * entry.FrameBytes;
            if (request.Slot < 0 || offset + entry.FrameBytes > entry.Buffer.Capacity)
            {
                throw new ArgumentOutOfRangeException(nameof(request), $"The slot {request.Slot} is outside the page's buffer.");
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            nint pointer = Lease(entry.Buffer);
            PageFrameResult frame;
            try
            {
                // The clips that the request names win over a clip id, which is how a request for one part of the page was made before.
                ClipSelection? selection = request.ClipIds is { } ids
                    ? new ClipSelection(request.IncludePage, ids)
                    : ClipSelection.FromClipId(request.ClipId);
                PageBackdrop? backdrop = null;
                if (request.BackdropWidth > 0)
                {
                    // The picture goes behind the clips, in a place of the buffer that is not the one the frame is written to.
                    long backdropOffset = request.BackdropSlot * entry.FrameBytes;
                    if (request.BackdropSlot < 0
                        || request.BackdropSlot == request.Slot
                        || request.BackdropHeight <= 0
                        || (long)request.BackdropWidth * request.BackdropHeight * 4 > entry.FrameBytes
                        || backdropOffset + entry.FrameBytes > entry.Buffer.Capacity)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(request), $"The picture behind the clips ({request.BackdropWidth}x{request.BackdropHeight} in slot {request.BackdropSlot}) does not fit the page's buffer.");
                    }

                    backdrop = new PageBackdrop(pointer + (nint)backdropOffset, request.BackdropWidth, request.BackdropHeight, entry.Buffer, backdropOffset);
                }

                frame = await _mainThread.InvokeAsync(
                    () => entry.Session.RenderAsync(
                        request.Time, request.VariablesJson, selection, pointer + (nint)offset, checked((int)entry.FrameBytes),
                        request.RequirePixels, backdrop, request.Since, pageCt));
            }
            finally
            {
                entry.Buffer.ReleasePointer();
            }

            return IpcMessage.Create(message.Id, MessageType.RenderHtmlFrameResult, new HtmlRenderFrameResponse
            {
                PageId = request.PageId,
                Slot = request.Slot,
                PixelWidth = frame.PixelWidth,
                PixelHeight = frame.PixelHeight,
                SeekMilliseconds = frame.SeekMilliseconds,
                PaintMilliseconds = frame.PaintMilliseconds,
                TotalMilliseconds = watch.Elapsed.TotalMilliseconds,
                Warnings = [.. frame.Warnings],
                Stamp = frame.Stamp,
                Unchanged = frame.Unchanged,
                // What the page says now, which the seek of this request left it saying: the request and nothing else is under way on it.
                Duration = entry.Session.Duration,
                HasFrameContract = entry.Session.HasFrameContract,
                SharedTexture = frame.SharedTexture is { } texture
                    ? new HtmlSharedTextureDescription { Handle = texture.Handle, Width = texture.Width, Height = texture.Height, RowBytes = texture.RowBytes }
                    : null,
            });
        }, ct);
    }

    private async Task<IpcMessage> MeasureClipsAsync(IpcMessage message, CancellationToken ct)
    {
        HtmlMeasureClipsRequest request = message.GetPayload<HtmlMeasureClipsRequest>()
            ?? throw new InvalidOperationException("Missing payload for MeasureHtmlClips.");
        return await WithPageAsync(request.PageId, async (entry, pageCt) =>
        {
            PageMeasureResult result = await _mainThread.InvokeAsync(
                () => entry.Session.MeasureClipsAsync(request.Time, request.VariablesJson, request.ClipIds, pageCt));
            return IpcMessage.Create(message.Id, MessageType.MeasureHtmlClipsResult, new HtmlMeasureClipsResponse
            {
                PageId = request.PageId,
                Clips =
                [
                    .. result.Clips.Select(clip => new HtmlMeasuredClip
                    {
                        ClipId = clip.ClipId,
                        Found = clip.Found,
                        Tag = clip.Tag,
                        Visible = clip.Visible,
                        Box = clip.Box,
                        Matrix = clip.Matrix,
                        Content = clip.Content,
                        ObjectFit = clip.ObjectFit,
                        ObjectPosition = clip.ObjectPosition,
                        Opacity = clip.Opacity,
                        NaturalWidth = clip.NaturalWidth,
                        NaturalHeight = clip.NaturalHeight,
                        Unsupported = clip.Unsupported,
                    }),
                ],
                Warnings = [.. result.Warnings],
                Duration = entry.Session.Duration,
                HasFrameContract = entry.Session.HasFrameContract,
            });
        }, ct);
    }

    private static HtmlClipFact ToMessage(PageClipFact fact)
    {
        var message = new HtmlClipFact { Id = fact.Id, PaintOrder = fact.PaintOrder, StackingContext = fact.StackingContext };
        if (fact.Style is { } style)
        {
            message.Styled = true;
            message.MixBlendMode = style.MixBlendMode;
            message.BackdropFilter = style.BackdropFilter;
            message.Opacity = style.Opacity;
            message.Box = style.Box;
            message.Radii = style.Radii;
            message.BackdropRoot = style.BackdropRoot;
            message.ShapedBox = style.ShapedBox;
            message.DescendantBlend = style.DescendantBlend;
            message.DescendantBackdrop = style.DescendantBackdrop;
        }

        return message;
    }

    private async Task<IpcMessage> QueryPageAsync(IpcMessage message, CancellationToken ct)
    {
        HtmlQueryPageRequest request = message.GetPayload<HtmlQueryPageRequest>()
            ?? throw new InvalidOperationException("Missing payload for QueryHtmlPage.");
        // Asking a page puts it at a time, as drawing it does, so the two take turns.
        return await WithPageAsync(request.PageId, async (entry, pageCt) =>
        {
            IReadOnlyList<PageClipFact> facts = await _mainThread.InvokeAsync(
                () => entry.Session.QueryAsync(request.Time, request.VariablesJson, request.IncludeStyles, pageCt));
            return IpcMessage.Create(message.Id, MessageType.QueryHtmlPageResult, new HtmlQueryPageResponse
            {
                PageId = request.PageId,
                Clips = [.. facts.Select(static fact => ToMessage(fact))],
                Duration = entry.Session.Duration,
                HasFrameContract = entry.Session.HasFrameContract,
            });
        }, ct);
    }

    internal PageEntry AddPageForTest(int pageId, PageSession session, SharedMemoryBuffer buffer, long frameBytes)
    {
        var entry = new PageEntry(session, buffer, frameBytes);
        _pages[pageId] = entry;
        return entry;
    }

    // Gives the page its turn. The table is read on the caller's thread; what draws or asks the page goes to the CEF thread.
    internal async Task<IpcMessage> WithPageAsync(int pageId, Func<PageEntry, CancellationToken, Task<IpcMessage>> work, CancellationToken ct)
    {
        PageEntry entry = _pages.TryGetValue(pageId, out PageEntry? found)
            ? found
            : throw new InvalidOperationException($"There is no page {pageId}.");
        CancellationTokenSource linked;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, entry.Lifetime.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new InvalidOperationException($"There is no page {pageId}.");
        }

        using (linked)
        {
            try
            {
                await entry.Gate.WaitAsync(linked.Token);
            }
            catch (ObjectDisposedException)
            {
                throw new InvalidOperationException($"There is no page {pageId}.");
            }

            try
            {
                if (entry.Closed)
                {
                    throw new InvalidOperationException($"There is no page {pageId}.");
                }

                return await work(entry, linked.Token);
            }
            finally
            {
                entry.Gate.Release();
            }
        }
    }

    // Pins the buffer for the frame being drawn; the caller releases it.
    private static unsafe nint Lease(SharedMemoryBuffer buffer) => (nint)buffer.AcquirePointer();

    internal async Task<IpcMessage> ClosePageAsync(IpcMessage message)
    {
        HtmlClosePageRequest request = message.GetPayload<HtmlClosePageRequest>()
            ?? throw new InvalidOperationException("Missing payload for CloseHtmlPage.");
        if (_pages.TryRemove(request.PageId, out PageEntry? entry))
        {
            await CloseEntryAsync(entry);
        }

        return IpcMessage.CreateSimple(message.Id, MessageType.CloseHtmlPageResult);
    }

    internal async Task CloseAllAsync()
    {
        var shutdownWatch = System.Diagnostics.Stopwatch.StartNew();
        Task[] inFlight;
        lock (_stateLock)
        {
            _shuttingDown = true;
            inFlight = [.. _inFlightRequests];
        }

        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (PageEntry entry in _pages.Values)
        {
            entry.Closed = true;
            try
            {
                entry.Lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (inFlight.Length > 0)
        {
            Task allInFlight = Task.WhenAll(inFlight);
            using var timeoutCts = new CancellationTokenSource();
            Task timeout = Task.Delay(ShutdownTimeout, timeoutCts.Token);
            Task finished = await Task.WhenAny(allInFlight, timeout);
            if (finished == allInFlight)
            {
                timeoutCts.Cancel();
                try
                {
                    await allInFlight;
                }
                catch
                {
                    // Individual request failures are handled inside HandleAsync.
                }
            }
            else
            {
                WorkerLog.Warning($"Timed out waiting {ShutdownTimeout.TotalSeconds:0.#} seconds for {inFlight.Length} in-flight request(s) to finish during shutdown.");
                _ = allInFlight.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }

        foreach (int id in _pages.Keys.ToArray())
        {
            if (_pages.TryRemove(id, out PageEntry? entry))
            {
                TimeSpan remaining = ShutdownTimeout - shutdownWatch.Elapsed;
                if (remaining < TimeSpan.Zero)
                {
                    remaining = TimeSpan.Zero;
                }

                await CloseEntryAsync(entry, remaining);
            }
        }
    }

    internal async Task CloseEntryAsync(PageEntry entry, TimeSpan? gateTimeout = null)
    {
        entry.Closed = true;
        try
        {
            entry.Lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        bool acquired;
        if (gateTimeout is { } limit)
        {
            acquired = await entry.Gate.WaitAsync(limit);
        }
        else
        {
            await entry.Gate.WaitAsync();
            acquired = true;
        }

        if (!acquired)
        {
            WorkerLog.Warning("Timed out waiting for an in-flight page operation during shutdown.");
            entry.Buffer.Dispose();
            return;
        }

        try
        {
            await _mainThread.InvokeAsync(async () =>
            {
                await CloseSessionAsync(entry.Session);
                return 0;
            });
        }
        catch (Exception ex)
        {
            WorkerLog.Warning("A page did not close cleanly.", ex);
        }
        finally
        {
            entry.Buffer.Dispose();
            entry.Gate.Release();
            entry.Gate.Dispose();
            entry.Lifetime.Dispose();
        }
    }

    private Task CloseSessionAsync(PageSession session)
        => CloseSessionOverride is { } closeOverride
            ? closeOverride(session)
            : session.CloseAsync();
}
