using Beutl.CefWorker.Hosting;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Html;

namespace Beutl.CefWorker;

/// <summary>Answers the host's requests: opens pages, renders their frames, and closes them.</summary>
internal sealed class WorkerHost(IpcConnection connection, CefMainThread mainThread) : IDisposable
{
    private readonly Dictionary<int, PageEntry> _pages = [];
    private int _nextPageId;

    private sealed class PageEntry(PageSession session, SharedMemoryBuffer buffer, long frameBytes)
    {
        public PageSession Session { get; } = session;

        public SharedMemoryBuffer Buffer { get; } = buffer;

        public long FrameBytes { get; } = frameBytes;

        // A page paints one frame at a time.
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            IpcMessage? message;
            try
            {
                message = await connection.ReceiveAsync(ct);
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
            _ = Task.Run(() => HandleAsync(message, ct), CancellationToken.None);
        }

        await mainThread.InvokeAsync(async () =>
        {
            await CloseAllAsync();
            return 0;
        });
    }

    private async Task HandleAsync(IpcMessage message, CancellationToken ct)
    {
        IpcMessage response;
        try
        {
            response = message.Type switch
            {
                MessageType.OpenHtmlPage => await mainThread.InvokeAsync(() => OpenPageAsync(message, ct)),
                MessageType.RenderHtmlFrame => await RenderFrameAsync(message, ct),
                MessageType.QueryHtmlPage => await QueryPageAsync(message, ct),
                MessageType.MeasureHtmlClips => await MeasureClipsAsync(message, ct),
                MessageType.CloseHtmlPage => await mainThread.InvokeAsync(() => ClosePageAsync(message)),
                MessageType.QueryHtmlWorker => QueryWorker(message),
                _ => IpcMessage.CreateError(message.Id, $"Unknown message type: {message.Type}"),
            };
        }
        catch (Exception ex)
        {
            WorkerLog.Warning($"{message.Type} failed: {ex.Message}");
            response = IpcMessage.CreateError(message.Id, ex.Message, ex.StackTrace);
        }

        await SafeSendAsync(response, ct);
    }

    private async Task SafeSendAsync(IpcMessage response, CancellationToken ct)
    {
        try
        {
            await connection.SendAsync(response, ct);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static IpcMessage QueryWorker(IpcMessage message)
    {
        SandboxDecision sandbox = CefHost.Sandbox;
        return IpcMessage.Create(
            message.Id,
            MessageType.QueryHtmlWorkerResult,
            new HtmlWorkerInfoResponse
            {
                CefVersion = CefPin.Version,
                Platform = CefPin.CurrentPlatform ?? "",
                SandboxEnabled = sandbox.Enabled,
                SandboxNote = sandbox.Note,
            }
        );
    }

    private async Task<IpcMessage> OpenPageAsync(IpcMessage message, CancellationToken ct)
    {
        HtmlOpenPageRequest request = message.GetPayload<HtmlOpenPageRequest>()
            ?? throw new InvalidOperationException("Missing payload for OpenHtmlPage.");
        if (request.Width <= 0 || request.Height <= 0 || request.Width > 16384 || request.Height > 16384)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"A page of {request.Width}x{request.Height} cannot be drawn."
            );
        }

        float scale = request.DeviceScaleFactor > 0 ? request.DeviceScaleFactor : 1f;
        long frameBytes =
            (long)Math.Round(request.Width * (double)scale) * (long)Math.Round(request.Height * (double)scale) * 4;
        if (request.BufferCapacity < frameBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"The buffer holds {request.BufferCapacity} bytes; a frame needs {frameBytes}."
            );
        }

        var buffer = SharedMemoryBuffer.Open(request.BufferName, request.BufferCapacity);
        // The host mapped the buffer before it named it, so both ends hold it now. Nothing reopens it by name, and a page
        // can take seconds to load: remove the name at once, so that an editor that crashes meanwhile leaves no file. The
        // host removes it again when it hears the answer.
        buffer.UnlinkBacking();
        var session = new PageSession(
            new PageOptions(
                request.RootDirectory,
                request.EntryFile,
                request.Width,
                request.Height,
                scale,
                request.VariablesJson,
                TimeSpan.FromMilliseconds(request.ReadyTimeoutMilliseconds),
                TimeSpan.FromMilliseconds(request.FrameTimeoutMilliseconds),
                request.AllowSharedTextures
            )
        );
        try
        {
            PageInfo info = await session.OpenAsync(ct);
            int id = ++_nextPageId;
            _pages[id] = new PageEntry(session, buffer, frameBytes);
            return IpcMessage.Create(
                message.Id,
                MessageType.OpenHtmlPageResult,
                new HtmlOpenPageResponse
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
                }
            );
        }
        catch
        {
            await session.CloseAsync();
            buffer.Dispose();
            throw;
        }
    }

    private async Task<IpcMessage> RenderFrameAsync(IpcMessage message, CancellationToken ct)
    {
        HtmlRenderFrameRequest request = message.GetPayload<HtmlRenderFrameRequest>()
            ?? throw new InvalidOperationException("Missing payload for RenderHtmlFrame.");
        // The page table belongs to the CEF thread.
        PageEntry entry = await mainThread.InvokeAsync(() =>
            Task.FromResult(
                _pages.TryGetValue(request.PageId, out PageEntry? found)
                    ? found
                    : throw new InvalidOperationException($"There is no page {request.PageId}.")
            )
        );

        await entry.Gate.WaitAsync(ct);
        try
        {
            long offset = request.Slot * entry.FrameBytes;
            if (request.Slot < 0 || offset + entry.FrameBytes > entry.Buffer.Capacity)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(request),
                    $"The slot {request.Slot} is outside the page's buffer."
                );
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
                    if (
                        request.BackdropSlot < 0
                        || request.BackdropSlot == request.Slot
                        || request.BackdropHeight <= 0
                        || (long)request.BackdropWidth * request.BackdropHeight * 4 > entry.FrameBytes
                        || backdropOffset + entry.FrameBytes > entry.Buffer.Capacity
                    )
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(request),
                            $"The picture behind the clips ({request.BackdropWidth}x{request.BackdropHeight} in slot {request.BackdropSlot}) does not fit the page's buffer."
                        );
                    }

                    backdrop = new PageBackdrop(
                        pointer + (nint)backdropOffset,
                        request.BackdropWidth,
                        request.BackdropHeight
                    );
                }

                frame = await mainThread.InvokeAsync(() =>
                    entry.Session.RenderAsync(
                        request.Time,
                        request.VariablesJson,
                        selection,
                        pointer + (nint)offset,
                        checked((int)entry.FrameBytes),
                        request.RequirePixels,
                        backdrop,
                        request.Since,
                        ct
                    )
                );
            }
            finally
            {
                entry.Buffer.ReleasePointer();
            }

            return IpcMessage.Create(
                message.Id,
                MessageType.RenderHtmlFrameResult,
                new HtmlRenderFrameResponse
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
                        ? new HtmlSharedTextureDescription
                        {
                            Handle = texture.Handle,
                            Width = texture.Width,
                            Height = texture.Height,
                            RowBytes = texture.RowBytes,
                        }
                        : null,
                }
            );
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private async Task<IpcMessage> MeasureClipsAsync(IpcMessage message, CancellationToken ct)
    {
        HtmlMeasureClipsRequest request = message.GetPayload<HtmlMeasureClipsRequest>()
            ?? throw new InvalidOperationException("Missing payload for MeasureHtmlClips.");
        PageEntry entry = await mainThread.InvokeAsync(() =>
            Task.FromResult(
                _pages.TryGetValue(request.PageId, out PageEntry? found)
                    ? found
                    : throw new InvalidOperationException($"There is no page {request.PageId}.")
            )
        );

        await entry.Gate.WaitAsync(ct);
        try
        {
            PageMeasureResult result = await mainThread.InvokeAsync(() =>
                entry.Session.MeasureClipsAsync(request.Time, request.VariablesJson, request.ClipIds, ct)
            );
            return IpcMessage.Create(
                message.Id,
                MessageType.MeasureHtmlClipsResult,
                new HtmlMeasureClipsResponse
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
                }
            );
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private static HtmlClipFact ToMessage(PageClipFact fact)
    {
        var message = new HtmlClipFact
        {
            Id = fact.Id,
            PaintOrder = fact.PaintOrder,
            StackingContext = fact.StackingContext,
        };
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
        PageEntry entry = await mainThread.InvokeAsync(() =>
            Task.FromResult(
                _pages.TryGetValue(request.PageId, out PageEntry? found)
                    ? found
                    : throw new InvalidOperationException($"There is no page {request.PageId}.")
            )
        );

        // Asking a page puts it at a time, as drawing it does, so the two take turns.
        await entry.Gate.WaitAsync(ct);
        try
        {
            IReadOnlyList<PageClipFact> facts = await mainThread.InvokeAsync(() =>
                entry.Session.QueryAsync(request.Time, request.VariablesJson, request.IncludeStyles, ct)
            );
            return IpcMessage.Create(
                message.Id,
                MessageType.QueryHtmlPageResult,
                new HtmlQueryPageResponse
                {
                    PageId = request.PageId,
                    Clips = [.. facts.Select(static fact => ToMessage(fact))],
                    Duration = entry.Session.Duration,
                    HasFrameContract = entry.Session.HasFrameContract,
                }
            );
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    // Pins the buffer for the frame being drawn; the caller releases it.
    private static unsafe nint Lease(SharedMemoryBuffer buffer) => (nint)buffer.AcquirePointer();

    private async Task<IpcMessage> ClosePageAsync(IpcMessage message)
    {
        HtmlClosePageRequest request = message.GetPayload<HtmlClosePageRequest>()
            ?? throw new InvalidOperationException("Missing payload for CloseHtmlPage.");
        if (_pages.Remove(request.PageId, out PageEntry? entry))
        {
            await entry.Session.CloseAsync();
            entry.Buffer.Dispose();
        }

        return IpcMessage.CreateSimple(message.Id, MessageType.CloseHtmlPageResult);
    }

    private async Task CloseAllAsync()
    {
        foreach (PageEntry entry in _pages.Values.ToArray())
        {
            try
            {
                await entry.Session.CloseAsync();
            }
            catch (Exception ex)
            {
                WorkerLog.Warning("A page did not close cleanly.", ex);
            }

            entry.Buffer.Dispose();
        }

        _pages.Clear();
    }

    public void Dispose() { }
}
