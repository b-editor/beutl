using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Graphics;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Html;
using Microsoft.Extensions.Logging;

namespace Beutl.Html;

/// <summary>What a page is opened with.</summary>
public sealed class HtmlPageOptions
{
    /// <summary>The folder the page is served from; the page can read what is inside it.</summary>
    public required string RootDirectory { get; init; }

    /// <summary>The page's HTML file inside <see cref="RootDirectory"/>.</summary>
    public string EntryFile { get; init; } = "index.html";

    /// <summary>The size the page lays out at, in CSS pixels.</summary>
    public required int Width { get; init; }

    public required int Height { get; init; }

    /// <summary>The frame's pixels per CSS pixel.</summary>
    public float DeviceScaleFactor { get; init; } = 1f;

    /// <summary>The values of the page's variables as a JSON object, or null for none.</summary>
    public string? VariablesJson { get; init; }

    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan FrameTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether the worker may hand the frames over as textures of the GPU (<see cref="HtmlPageFrame.SharedTexture"/>) where it can, which
    /// the caller then has to be able to open. Off, every frame is read into memory (<see cref="HtmlPageFrame.Pixels"/>).
    /// </summary>
    public bool SharedTextures { get; init; }
}

/// <summary>
/// A frame a page drew: premultiplied BGRA pixels in sRGB, with a transparent background; or, for a page that hands its frames over as
/// textures of the GPU, the texture (<see cref="SharedTexture"/>).
/// </summary>
public sealed class HtmlPageFrame : IDisposable
{
    private byte[]? _pixels;
    private int _textureTaken;

    internal HtmlPageFrame(
        byte[] pixels,
        int width,
        int height,
        HtmlFrameTimings timings,
        IReadOnlyList<string> warnings
    )
    {
        _pixels = pixels;
        PixelWidth = width;
        PixelHeight = height;
        Timings = timings;
        Warnings = warnings;
    }

    internal HtmlPageFrame(HtmlSharedTexture texture, HtmlFrameTimings timings, IReadOnlyList<string> warnings)
    {
        SharedTexture = texture;
        PixelWidth = texture.Width;
        PixelHeight = texture.Height;
        Timings = timings;
        Warnings = warnings;
    }

    /// <summary>
    /// The texture of the GPU that holds the frame, or null when the frame is in <see cref="Pixels"/>. Open it
    /// (<c>HtmlFrame.FromSharedTexture</c>, after <see cref="TakeSharedTexture"/>) before the next frame is asked for: the worker lets
    /// go of a texture then, and a texture that nobody holds is gone.
    /// </summary>
    public HtmlSharedTexture? SharedTexture { get; }

    /// <summary>
    /// Hands the texture to the caller, which then owns what it names: on Windows the handle that the worker gave this process, which
    /// <c>HtmlFrame.FromSharedTexture</c> takes over and closes. A frame that is disposed with its texture untaken closes the handle itself.
    /// </summary>
    public HtmlSharedTexture? TakeSharedTexture()
    {
        if (SharedTexture is not { } texture)
        {
            return null;
        }

        Interlocked.Exchange(ref _textureTaken, 1);
        return texture;
    }

    public int PixelWidth { get; }

    public int PixelHeight { get; }

    /// <summary>
    /// What names this frame to the page that drew it, in a later <see cref="HtmlPage.RenderIfChangedAsync"/>; 0 when the page cannot tell,
    /// at the time of this frame, whether it has changed since.
    /// </summary>
    public long Stamp { get; internal set; }

    public HtmlFrameTimings Timings { get; }

    /// <summary>What the page reported while drawing, such as scripts that threw and requests that were blocked.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>The pixels, row by row from the top, 4 bytes each: blue, green, red, alpha, multiplied by alpha.</summary>
    /// <exception cref="InvalidOperationException">The frame is a texture of the GPU, and has no pixels in memory.</exception>
    public ReadOnlyMemory<byte> Pixels =>
        _pixels is { } pixels ? pixels.AsMemory(0, PixelWidth * PixelHeight * 4)
        : SharedTexture is not null
            ? throw new InvalidOperationException("The frame is a texture of the GPU; ask the page for its pixels.")
        : throw new ObjectDisposedException(nameof(HtmlPageFrame));

    public void Dispose()
    {
        byte[]? pixels = Interlocked.Exchange(ref _pixels, null);
        if (pixels is not null)
        {
            ArrayPool<byte>.Shared.Return(pixels);
        }

        if (
            SharedTexture is { Kind: HtmlSharedTextureKind.Win32Handle } texture
            && OperatingSystem.IsWindows()
            && Interlocked.Exchange(ref _textureTaken, 1) == 0
        )
        {
            CloseHandle((nint)texture.Handle);
        }
    }

    [DllImport("kernel32", ExactSpelling = true)]
    internal static extern int CloseHandle(nint handle);
}

/// <summary>Where the time of a frame went, in milliseconds.</summary>
/// <param name="Seek">Seeking the page and waiting for fonts, images and media.</param>
/// <param name="Paint">The begin frame and the paint.</param>
/// <param name="Worker">The whole request in the worker.</param>
/// <param name="Transfer">Copying the pixels out of the shared memory.</param>
/// <param name="Total">The request as the caller saw it.</param>
public readonly record struct HtmlFrameTimings(double Seek, double Paint, double Worker, double Transfer, double Total);

/// <summary>An error the page or the worker reported for a request.</summary>
public sealed class HtmlRenderException(string message, Exception? inner = null) : HtmlWorkerException(message, inner);

/// <summary>
/// A page open in the worker. Its frames are asked for by time; opening it costs a page load, so it is kept for the clip's lifetime.
/// </summary>
public sealed class HtmlPage : IAsyncDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<HtmlPage>();

    private readonly HtmlWorkerProcess _process;
    private readonly IpcConnection _connection;
    private readonly int _generation;
    private readonly int _pageId;
    private readonly SharedMemoryBuffer _buffer;
    private readonly SemaphoreSlim _renderGate = new(1, 1);
    private readonly TimeSpan _frameTimeout;
    private readonly Lock _durationLock = new();
    private double? _duration;
    private bool _hasFrameContract;
    private int _disposed;

    private HtmlPage(
        HtmlWorkerProcess process,
        IpcConnection connection,
        int generation,
        HtmlOpenPageResponse opened,
        SharedMemoryBuffer buffer,
        TimeSpan frameTimeout
    )
    {
        _process = process;
        _connection = connection;
        _generation = generation;
        _pageId = opened.PageId;
        _buffer = buffer;
        _frameTimeout = frameTimeout;
        _hasFrameContract = opened.HasFrameContract;
        _duration = opened.Duration;
        DeclarationsJson = opened.DeclarationsJson;
        PixelWidth = opened.PixelWidth;
        PixelHeight = opened.PixelHeight;
        LoadMilliseconds = opened.LoadMilliseconds;
        Warnings = opened.Warnings;
        SharedTextureKind = opened.SharedTextureKind;
    }

    /// <summary>
    /// How the worker hands over the frames of this page, or null when they are written to the shared memory because the host did not
    /// ask for textures or the system gives none. A frame of a page with a kind can still be in memory, when making its texture failed.
    /// </summary>
    public string? SharedTextureKind { get; }

    /// <summary>
    /// Whether the page defines <c>window.__hf</c> with a <c>seek</c> function and a <c>duration</c> above zero. A page that does not
    /// is drawn as it is, with a warning that says what was missing, and <see cref="Duration"/> is not its length.
    /// </summary>
    public bool HasFrameContract
    {
        get
        {
            lock (_durationLock)
            {
                return _hasFrameContract;
            }
        }
    }

    /// <summary>
    /// The page's own length in seconds, when it gives one, as it said it last: when the page was opened, and after every frame that was
    /// drawn and every question that was asked of it. A page reads its variables while it loads, so one that is asked with a new set of
    /// them loads again, and its length can be another: this is the length for the variables of the last call, and a caller that asks with
    /// several sets reads it after each call, for the set that it asked with.
    /// </summary>
    public double? Duration
    {
        get
        {
            lock (_durationLock)
            {
                return _duration;
            }
        }
    }

    private void SayDuration(double? duration, bool? hasFrameContract)
    {
        lock (_durationLock)
        {
            _duration = duration;
            _hasFrameContract = hasFrameContract ?? _hasFrameContract;
        }
    }

    /// <summary>The raw texts of the <c>data-composition-variables</c> attributes of the document, as a JSON array of strings.</summary>
    public string? DeclarationsJson { get; }

    public int PixelWidth { get; }

    public int PixelHeight { get; }

    public double LoadMilliseconds { get; }

    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Whether the worker this page was opened in is still the one running.</summary>
    public bool IsUsable => _disposed == 0 && _process.IsRunning && _process.Generation == _generation;

    // The name the worker opened the shared buffer by, which nothing can open again once both ends have it.
    internal string BufferName => _buffer.Name;

    internal static async Task<HtmlPage> OpenAsync(
        HtmlWorkerProcess process,
        HtmlPageOptions options,
        CancellationToken ct
    )
    {
        if (options.Width <= 0 || options.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The page needs a size.");
        }

        IpcConnection connection = await process.EnsureStartedAsync(ct);
        int generation = process.Generation;
        float scale = options.DeviceScaleFactor > 0 ? options.DeviceScaleFactor : 1f;
        // Two frames: the one the worker draws, and a place for the picture that a render reads as what is behind its clips.
        long capacity = checked(
            (long)Math.Round(options.Width * (double)scale) * (long)Math.Round(options.Height * (double)scale) * 4 * 2
        );
        string name = "bt-html-" + Guid.NewGuid().ToString("N")[..16];
        var buffer = SharedMemoryBuffer.Create(name, capacity);
        try
        {
            HtmlOpenPageResponse opened = await Request<HtmlOpenPageRequest, HtmlOpenPageResponse>(
                process,
                connection,
                MessageType.OpenHtmlPage,
                MessageType.OpenHtmlPageResult,
                new HtmlOpenPageRequest
                {
                    RootDirectory = options.RootDirectory,
                    EntryFile = options.EntryFile,
                    Width = options.Width,
                    Height = options.Height,
                    DeviceScaleFactor = scale,
                    VariablesJson = options.VariablesJson,
                    BufferName = name,
                    BufferCapacity = capacity,
                    ReadyTimeoutMilliseconds = (int)options.ReadyTimeout.TotalMilliseconds,
                    FrameTimeoutMilliseconds = (int)options.FrameTimeout.TotalMilliseconds,
                    AllowSharedTextures = options.SharedTextures,
                },
                options.ReadyTimeout + options.FrameTimeout + TimeSpan.FromSeconds(10),
                ct
            );

            // Both ends have the mapping now; a name left behind would outlive a crash of either.
            buffer.UnlinkBacking();
            return new HtmlPage(process, connection, generation, opened, buffer, options.FrameTimeout);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>Draws the page at <paramref name="seconds"/>.</summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>.</param>
    /// <param name="variablesJson">
    /// The values of the variables for this frame as a JSON object, which the page reads through <c>getVariables()</c>. A change from
    /// the last frame loads the page again, as a page reads them while it starts; null keeps the values the page has.
    /// </param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public Task<HtmlPageFrame> RenderAsync(
        double seconds,
        string? variablesJson = null,
        CancellationToken ct = default
    ) => RenderAsync(seconds, variablesJson, clipId: null, requirePixels: false, ct);

    /// <summary>Draws the page at <paramref name="seconds"/>, with its frame in memory where <paramref name="requirePixels"/> says so.</summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>.</param>
    /// <param name="variablesJson">As in the overload above.</param>
    /// <param name="requirePixels">
    /// Gives the pixels even where the page hands frames over as textures: for a caller that could not open the last texture it got.
    /// </param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public Task<HtmlPageFrame> RenderAsync(
        double seconds,
        string? variablesJson,
        bool requirePixels,
        CancellationToken ct
    ) => RenderAsync(seconds, variablesJson, clipId: null, requirePixels, ct);

    /// <summary>Draws one clip of the page, or the page without its clips, at <paramref name="seconds"/>.</summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>.</param>
    /// <param name="variablesJson">The values of the variables, as in the overload without a clip.</param>
    /// <param name="clipId">
    /// The <c>id</c> of the top-level timed clip of the composition to draw; the others are hidden. Empty hides all of them, and
    /// null draws the page as it is.
    /// </param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public Task<HtmlPageFrame> RenderAsync(
        double seconds,
        string? variablesJson,
        string? clipId,
        CancellationToken ct
    ) => RenderAsync(seconds, variablesJson, clipId, requirePixels: false, ct);

    /// <summary>
    /// Draws one clip of the page, or the page without its clips, at <paramref name="seconds"/>, with its frame in memory where
    /// <paramref name="requirePixels"/> says so.
    /// </summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>.</param>
    /// <param name="variablesJson">The values of the variables, as in the overload without a clip.</param>
    /// <param name="clipId">As in the overload with a clip.</param>
    /// <param name="requirePixels">
    /// Gives the pixels even where the page hands frames over as textures: for a caller that could not open the last texture it got.
    /// </param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public Task<HtmlPageFrame> RenderAsync(
        double seconds,
        string? variablesJson,
        string? clipId,
        bool requirePixels,
        CancellationToken ct
    ) =>
        RenderAsync(
            new HtmlRenderFrameRequest
            {
                PageId = _pageId,
                Time = seconds,
                VariablesJson = variablesJson,
                ClipId = clipId,
                Slot = 0,
                RequirePixels = requirePixels,
            },
            ct
        );

    /// <summary>Draws the parts of the page that <paramref name="clips"/> names in one render, composed by the page, at <paramref name="seconds"/>.</summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>.</param>
    /// <param name="variablesJson">The values of the variables, as in the overload without a clip.</param>
    /// <param name="clips">The page without its clips, if it includes it, and the top-level timed clips that it names; the rest is hidden.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public Task<HtmlPageFrame> RenderAsync(
        double seconds,
        string? variablesJson,
        HtmlClipSet clips,
        CancellationToken ct
    ) => RenderAsync(seconds, variablesJson, clips, requirePixels: false, ct);

    /// <summary>
    /// Draws the parts of the page that <paramref name="clips"/> names, with the frame in memory where <paramref name="requirePixels"/> says so.
    /// </summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>.</param>
    /// <param name="variablesJson">The values of the variables, as in the overload without a clip.</param>
    /// <param name="clips">As in the overload without <paramref name="requirePixels"/>.</param>
    /// <param name="requirePixels">
    /// Gives the pixels even where the page hands frames over as textures: for a caller that could not open the last texture it got.
    /// </param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public Task<HtmlPageFrame> RenderAsync(
        double seconds,
        string? variablesJson,
        HtmlClipSet clips,
        bool requirePixels,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(clips);
        return RenderAsync(
            new HtmlRenderFrameRequest
            {
                PageId = _pageId,
                Time = seconds,
                VariablesJson = variablesJson,
                ClipIds = [.. clips.ClipIds],
                IncludePage = clips.IncludesPage,
                Slot = 0,
                RequirePixels = requirePixels,
            },
            ct
        );
    }

    /// <summary>
    /// Draws the parts of the page that <paramref name="clips"/> names over <paramref name="backdrop"/>, a picture of what is behind
    /// them, which the page shows as the bottom of its composition: a clip that blends with or filters what is behind it reads it.
    /// </summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>.</param>
    /// <param name="variablesJson">The values of the variables, as in the overload without a clip.</param>
    /// <param name="clips">The clips to draw, which the rest of the page is hidden from; the page itself is not part of the render.</param>
    /// <param name="backdrop">
    /// The picture, as premultiplied BGRA in sRGB, row by row from the top: <see cref="PixelWidth"/> by <see cref="PixelHeight"/> pixels,
    /// the size of a frame.
    /// </param>
    /// <param name="requirePixels">Gives the pixels even where the page hands frames over as textures.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public Task<HtmlPageFrame> RenderOverAsync(
        double seconds,
        string? variablesJson,
        HtmlClipSet clips,
        ReadOnlyMemory<byte> backdrop,
        bool requirePixels,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(clips);
        int length = checked(PixelWidth * PixelHeight * 4);
        if (backdrop.Length != length)
        {
            throw new ArgumentException(
                $"The picture behind the clips has {backdrop.Length} bytes, and a frame of this page has {length}.",
                nameof(backdrop)
            );
        }

        return RenderAsync(
            new HtmlRenderFrameRequest
            {
                PageId = _pageId,
                Time = seconds,
                VariablesJson = variablesJson,
                ClipIds = [.. clips.ClipIds],
                IncludePage = clips.IncludesPage,
                Slot = 0,
                RequirePixels = requirePixels,
                BackdropSlot = 1,
                BackdropWidth = PixelWidth,
                BackdropHeight = PixelHeight,
            },
            () => WriteBackdrop(backdrop.Span),
            ct
        );
    }

    // Leaves the picture in the second frame of the buffer, as the worker reads it: not multiplied by alpha, and in the order of an
    // ImageData, red first.
    private unsafe void WriteBackdrop(ReadOnlySpan<byte> premultipliedBgra)
    {
        byte* start = _buffer.AcquirePointer();
        try
        {
            Span<byte> destination = new(start + ((long)PixelWidth * PixelHeight * 4), premultipliedBgra.Length);
            ConvertPremulBgraToUnpremulRgba(premultipliedBgra, destination);
        }
        finally
        {
            _buffer.ReleasePointer();
        }
    }

    private unsafe void WriteBackdrop(Bitmap backdrop)
    {
        int rowBytes = checked(PixelWidth * 4);
        int length = checked(rowBytes * PixelHeight);
        ReadOnlySpan<byte> source = backdrop.GetPixelSpan();
        byte* start = _buffer.AcquirePointer();
        try
        {
            byte* dstBase = start + length;
            if (backdrop.RowBytes == rowBytes && source.Length >= length)
            {
                ConvertPremulBgraToUnpremulRgba(source[..length], new Span<byte>(dstBase, length));
                return;
            }

            for (int y = 0; y < PixelHeight; y++)
            {
                ConvertPremulBgraToUnpremulRgba(
                    source.Slice(y * backdrop.RowBytes, rowBytes),
                    new Span<byte>(dstBase + ((long)y * rowBytes), rowBytes)
                );
            }
        }
        finally
        {
            _buffer.ReleasePointer();
        }
    }

    private static void ConvertPremulBgraToUnpremulRgba(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated && src.Length >= 16)
        {
            Vector128<byte> bgraToRgba = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector128<byte> alphaMask = Vector128.Create((byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
            int simdEnd = src.Length - 15;
            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            for (; i < simdEnd; i += 16)
            {
                Vector128<byte> chunk = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                Vector128<byte> alphas = chunk & alphaMask;
                if (alphas == alphaMask)
                {
                    Vector128.Shuffle(chunk, bgraToRgba).StoreUnsafe(ref dstRef, (nuint)i);
                }
                else if (alphas == Vector128<byte>.Zero)
                {
                    Vector128<byte>.Zero.StoreUnsafe(ref dstRef, (nuint)i);
                }
                else
                {
                    ConvertScalar(src.Slice(i, 16), dst.Slice(i, 16));
                }
            }
        }

        if (i < src.Length)
        {
            ConvertScalar(src[i..], dst[i..]);
        }
    }

    private static void ConvertScalar(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (int i = 0; i < src.Length; i += 4)
        {
            byte b = src[i];
            byte g = src[i + 1];
            byte r = src[i + 2];
            byte a = src[i + 3];
            if (a == 255)
            {
                dst[i] = r;
                dst[i + 1] = g;
                dst[i + 2] = b;
            }
            else if (a == 0)
            {
                dst[i] = 0;
                dst[i + 1] = 0;
                dst[i + 2] = 0;
            }
            else
            {
                dst[i] = (byte)Math.Min(255, ((r * 255) + (a / 2)) / a);
                dst[i + 1] = (byte)Math.Min(255, ((g * 255) + (a / 2)) / a);
                dst[i + 2] = (byte)Math.Min(255, ((b * 255) + (a / 2)) / a);
            }

            dst[i + 3] = a;
        }
    }

    /// <summary>
    /// Asks the page where the browser paints each of its top-level timed clips at <paramref name="seconds"/>, which takes a seek and
    /// paints nothing: a clip painted above another has a greater number, and a clip that paints nothing, such as one that is hidden, has
    /// 0.
    /// </summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>, so that clips that the page builds in its seek are there.</param>
    /// <param name="variablesJson">The values of the variables, as in <see cref="RenderAsync(double, string?, string?, CancellationToken)"/>.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public async Task<IReadOnlyDictionary<string, int>> QueryPaintOrderAsync(
        double seconds,
        string? variablesJson,
        CancellationToken ct
    )
    {
        IReadOnlyDictionary<string, HtmlClipPaintInfo> clips = await QueryClipsAsync(
            seconds,
            variablesJson,
            includeStyles: false,
            ct
        );
        var order = new Dictionary<string, int>(clips.Count, StringComparer.Ordinal);
        foreach ((string id, HtmlClipPaintInfo clip) in clips)
        {
            order[id] = clip.PaintOrder;
        }

        return order;
    }

    /// <summary>
    /// Asks the page what it knows of each of its top-level timed clips at <paramref name="seconds"/>: where the browser paints it, as
    /// <see cref="QueryPaintOrderAsync"/> says, and, with <paramref name="includeStyles"/>, what its style does to what is behind it.
    /// It takes a seek and paints nothing.
    /// </summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>, so that clips that the page builds in its seek are there.</param>
    /// <param name="variablesJson">The values of the variables, as in <see cref="RenderAsync(double, string?, string?, CancellationToken)"/>.</param>
    /// <param name="includeStyles">Whether to read the computed style of each clip and of what is in it as well.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public async Task<IReadOnlyDictionary<string, HtmlClipPaintInfo>> QueryClipsAsync(
        double seconds,
        string? variablesJson,
        bool includeStyles,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!IsUsable)
        {
            throw new HtmlWorkerException("The HTML renderer was restarted since this page was opened.");
        }

        await _renderGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            HtmlQueryPageResponse response = await Request<HtmlQueryPageRequest, HtmlQueryPageResponse>(
                    _process,
                    _connection,
                    MessageType.QueryHtmlPage,
                    MessageType.QueryHtmlPageResult,
                    new HtmlQueryPageRequest
                    {
                        PageId = _pageId,
                        Time = seconds,
                        VariablesJson = variablesJson,
                        IncludeStyles = includeStyles,
                    },
                    _frameTimeout + TimeSpan.FromSeconds(10),
                    ct
                )
                .ConfigureAwait(false);
            SayDuration(response.Duration, response.HasFrameContract);
            var clips = new Dictionary<string, HtmlClipPaintInfo>(response.Clips.Length, StringComparer.Ordinal);
            foreach (HtmlClipFact clip in response.Clips)
            {
                clips[clip.Id] = ToInfo(clip);
            }

            return clips;
        }
        finally
        {
            _renderGate.Release();
        }
    }

    private static HtmlClipPaintInfo ToInfo(HtmlClipFact fact)
    {
        if (!fact.Styled)
        {
            return new HtmlClipPaintInfo(fact.PaintOrder);
        }

        Rect box =
            fact.Box.Length == 4
                ? new Rect((float)fact.Box[0], (float)fact.Box[1], (float)fact.Box[2], (float)fact.Box[3])
                : default;
        return new HtmlClipPaintInfo(
            fact.PaintOrder,
            new HtmlClipStyle(
                fact.MixBlendMode,
                fact.BackdropFilter,
                fact.Opacity,
                box,
                fact.Radii,
                fact.StackingContext,
                fact.BackdropRoot,
                fact.ShapedBox,
                fact.DescendantBlend,
                fact.DescendantBackdrop
            )
        );
    }

    /// <summary>
    /// Draws the parts of the page that <paramref name="clips"/> names as <see cref="RenderAsync(double, string?, HtmlClipSet, bool, CancellationToken)"/>
    /// does, unless the page is as it was when it drew the frame that <paramref name="since"/> names: then nothing is drawn, and that frame is
    /// the frame at <paramref name="seconds"/>. A page that reported something while it was put at <paramref name="seconds"/> is drawn all the
    /// same: what it reported belongs to the frame of that time, and the frame it is as it was at cannot carry it.
    /// </summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>.</param>
    /// <param name="variablesJson">The values of the variables, as in the overload without a clip.</param>
    /// <param name="clips">What is drawn, as in the render of a set; null draws the whole page. It is the set of the frame of <paramref name="since"/>.</param>
    /// <param name="requirePixels">Gives the pixels even where the page hands frames over as textures.</param>
    /// <param name="since">The <see cref="HtmlPageFrame.Stamp"/> of the frame that the caller holds; 0 draws.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>
    /// The frame, or null when the page is as it was when it drew the frame of <paramref name="since"/> and had nothing to report.
    /// </returns>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public Task<HtmlPageFrame?> RenderIfChangedAsync(
        double seconds,
        string? variablesJson,
        HtmlClipSet? clips,
        bool requirePixels,
        long since,
        CancellationToken ct
    ) =>
        RenderCoreAsync(
            new HtmlRenderFrameRequest
            {
                PageId = _pageId,
                Time = seconds,
                VariablesJson = variablesJson,
                ClipIds = clips is null ? null : [.. clips.ClipIds],
                IncludePage = clips?.IncludesPage ?? false,
                Slot = 0,
                RequirePixels = requirePixels,
                Since = since,
            },
            beforeRequest: null,
            ct
        );

    private Task<HtmlPageFrame> RenderAsync(HtmlRenderFrameRequest frameRequest, CancellationToken ct) =>
        RenderAsync(frameRequest, beforeRequest: null, ct);

    // A request that does not name a frame to compare with is always answered with one.
    private async Task<HtmlPageFrame> RenderAsync(
        HtmlRenderFrameRequest frameRequest,
        Action? beforeRequest,
        CancellationToken ct
    ) =>
        await RenderCoreAsync(frameRequest, beforeRequest, ct)
        ?? throw new HtmlRenderException("The worker said that the page had not changed, and was not asked.");

    internal readonly record struct DirectRenderResult(
        Bitmap? Bitmap,
        HtmlSharedTexture? SharedTexture,
        long Stamp,
        string[] Warnings
    );

    // Renders directly into a newly allocated Bitmap (single copy from shared memory, no intermediate ArrayPool buffer)
    // or returns a shared GPU texture description. Returns null when the page is unchanged since `since`.
    internal Task<DirectRenderResult?> RenderDirectAsync(
        double seconds,
        string? variablesJson,
        string? clipId,
        bool requirePixels,
        long since,
        CancellationToken ct
    ) =>
        RenderDirectCoreAsync(
            new HtmlRenderFrameRequest
            {
                PageId = _pageId,
                Time = seconds,
                VariablesJson = variablesJson,
                ClipId = clipId,
                Slot = 0,
                RequirePixels = requirePixels,
                Since = since,
            },
            beforeRequest: null,
            ct
        );

    internal Task<DirectRenderResult?> RenderDirectAsync(
        double seconds,
        string? variablesJson,
        HtmlClipSet? clips,
        bool requirePixels,
        long since,
        CancellationToken ct
    ) =>
        RenderDirectCoreAsync(
            new HtmlRenderFrameRequest
            {
                PageId = _pageId,
                Time = seconds,
                VariablesJson = variablesJson,
                ClipIds = clips is null ? null : [.. clips.ClipIds],
                IncludePage = clips?.IncludesPage ?? false,
                Slot = 0,
                RequirePixels = requirePixels,
                Since = since,
            },
            beforeRequest: null,
            ct
        );

    internal async Task<DirectRenderResult> RenderOverDirectAsync(
        double seconds,
        string? variablesJson,
        HtmlClipSet clips,
        Bitmap backdrop,
        bool requirePixels,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(backdrop);
        if (backdrop.Width != PixelWidth || backdrop.Height != PixelHeight)
        {
            throw new ArgumentException(
                $"The picture behind the clips is {backdrop.Width}x{backdrop.Height}, and a frame of this page is {PixelWidth}x{PixelHeight}.",
                nameof(backdrop)
            );
        }

        return await RenderDirectCoreAsync(
                new HtmlRenderFrameRequest
                {
                    PageId = _pageId,
                    Time = seconds,
                    VariablesJson = variablesJson,
                    ClipIds = [.. clips.ClipIds],
                    IncludePage = clips.IncludesPage,
                    Slot = 0,
                    RequirePixels = requirePixels,
                    BackdropSlot = 1,
                    BackdropWidth = PixelWidth,
                    BackdropHeight = PixelHeight,
                },
                () => WriteBackdrop(backdrop),
                ct
            )
            .ConfigureAwait(false)
            ?? throw new HtmlRenderException("The worker said that the page had not changed, and was not asked.");
    }

    private async Task<DirectRenderResult?> RenderDirectCoreAsync(
        HtmlRenderFrameRequest frameRequest,
        Action? beforeRequest,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!IsUsable)
        {
            throw new HtmlWorkerException("The HTML renderer was restarted since this page was opened.");
        }

        await _renderGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            beforeRequest?.Invoke();
            HtmlRenderFrameResponse response = await RequestRenderAsync(frameRequest, ct).ConfigureAwait(false);
            SayDuration(response.Duration, response.HasFrameContract);

            if (response.Unchanged)
            {
                return null;
            }

            if (response.SharedTexture is { } shared)
            {
                if (ParseSharedTextureKind(SharedTextureKind) is not { } known)
                {
                    throw new HtmlRenderException(
                        $"The worker sent a texture of a kind this process does not know ({SharedTextureKind})."
                    );
                }

                var texture = new HtmlSharedTexture(known, shared.Handle, shared.Width, shared.Height, shared.RowBytes);
                return new DirectRenderResult(null, texture, response.Stamp, response.Warnings);
            }

            Bitmap bitmap = CopyOutToBitmap(_buffer, response.PixelWidth, response.PixelHeight);
            return new DirectRenderResult(bitmap, null, response.Stamp, response.Warnings);
        }
        finally
        {
            _renderGate.Release();
        }
    }

    private async Task<HtmlRenderFrameResponse> RequestRenderAsync(
        HtmlRenderFrameRequest frameRequest,
        CancellationToken ct
    )
    {
        HtmlRenderFrameResponse response = await Request<HtmlRenderFrameRequest, HtmlRenderFrameResponse>(
                _process,
                _connection,
                MessageType.RenderHtmlFrame,
                MessageType.RenderHtmlFrameResult,
                frameRequest,
                _frameTimeout + TimeSpan.FromSeconds(10),
                ct
            )
            .ConfigureAwait(false);
        if (response.Unchanged && response.Warnings.Length > 0)
        {
            // The page is as it was, but its seek reported something at this time. That is for the frame of this time to say, which a
            // frame of an earlier time cannot, so the page is asked to draw.
            string[] reported = response.Warnings;
            frameRequest.Since = 0;
            response = await Request<HtmlRenderFrameRequest, HtmlRenderFrameResponse>(
                    _process,
                    _connection,
                    MessageType.RenderHtmlFrame,
                    MessageType.RenderHtmlFrameResult,
                    frameRequest,
                    _frameTimeout + TimeSpan.FromSeconds(10),
                    ct
                )
                .ConfigureAwait(false);
            // The seek of the second draw is the second at this time: a page that reports once, such as one that throws the first time it
            // passes a time and remembers that it did, reported it to the first, and the frame says it all the same.
            response.Warnings = HtmlWarnings.Join(reported, response.Warnings);
        }

        return response;
    }

    // beforeRequest runs inside the gate, once this render has its turn: what it puts in the shared memory is not read by another one.
    private async Task<HtmlPageFrame?> RenderCoreAsync(
        HtmlRenderFrameRequest frameRequest,
        Action? beforeRequest,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!IsUsable)
        {
            throw new HtmlWorkerException("The HTML renderer was restarted since this page was opened.");
        }

        await _renderGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The page may have been disposed while this call waited for its turn.
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            beforeRequest?.Invoke();
            var watch = Stopwatch.StartNew();
            HtmlRenderFrameResponse response = await RequestRenderAsync(frameRequest, ct).ConfigureAwait(false);

            // A frame that is not drawn was still asked, and the page was put at its time with its variables first.
            SayDuration(response.Duration, response.HasFrameContract);
            double worker = watch.Elapsed.TotalMilliseconds;
            watch.Restart();

            if (response.Unchanged)
            {
                return null;
            }

            if (response.SharedTexture is { } shared)
            {
                if (ParseSharedTextureKind(SharedTextureKind) is not { } known)
                {
                    throw new HtmlRenderException(
                        $"The worker sent a texture of a kind this process does not know ({SharedTextureKind})."
                    );
                }

                // The pixels stay on the GPU: there is nothing to copy out.
                var texture = new HtmlSharedTexture(known, shared.Handle, shared.Width, shared.Height, shared.RowBytes);
                return new HtmlPageFrame(
                    texture,
                    new HtmlFrameTimings(
                        response.SeekMilliseconds,
                        response.PaintMilliseconds,
                        response.TotalMilliseconds,
                        0,
                        worker
                    ),
                    response.Warnings
                )
                {
                    Stamp = response.Stamp,
                };
            }

            int length = checked(response.PixelWidth * response.PixelHeight * 4);
            byte[] pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                CopyOut(_buffer, pixels, length);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(pixels);
                throw;
            }

            double transfer = watch.Elapsed.TotalMilliseconds;
            return new HtmlPageFrame(
                pixels,
                response.PixelWidth,
                response.PixelHeight,
                new HtmlFrameTimings(
                    response.SeekMilliseconds,
                    response.PaintMilliseconds,
                    response.TotalMilliseconds,
                    transfer,
                    worker + transfer
                ),
                response.Warnings
            )
            {
                Stamp = response.Stamp,
            };
        }
        finally
        {
            _renderGate.Release();
        }
    }

    /// <summary>
    /// Asks the browser where it lays out some elements of the page at <paramref name="seconds"/>, and what it does to them, without
    /// drawing the page.
    /// </summary>
    /// <param name="seconds">The time passed to <c>window.__hf.seek</c>.</param>
    /// <param name="variablesJson">The values of the variables, as for <see cref="RenderAsync(double, string?, CancellationToken)"/>.</param>
    /// <param name="clipIds">The <c>id</c> of each element to measure.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="HtmlRenderException">The page or the worker reported an error.</exception>
    /// <exception cref="HtmlWorkerException">The worker stopped, so the page is gone; open it again.</exception>
    public async Task<HtmlMeasureClipsResponse> MeasureClipsAsync(
        double seconds,
        string? variablesJson,
        IReadOnlyList<string> clipIds,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!IsUsable)
        {
            throw new HtmlWorkerException("The HTML renderer was restarted since this page was opened.");
        }

        await _renderGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            HtmlMeasureClipsResponse response = await Request<HtmlMeasureClipsRequest, HtmlMeasureClipsResponse>(
                    _process,
                    _connection,
                    MessageType.MeasureHtmlClips,
                    MessageType.MeasureHtmlClipsResult,
                    new HtmlMeasureClipsRequest
                    {
                        PageId = _pageId,
                        Time = seconds,
                        VariablesJson = variablesJson,
                        ClipIds = [.. clipIds],
                    },
                    _frameTimeout + TimeSpan.FromSeconds(10),
                    ct
                )
                .ConfigureAwait(false);
            SayDuration(response.Duration, response.HasFrameContract);
            return response;
        }
        finally
        {
            _renderGate.Release();
        }
    }

    /// <summary>The kind of texture that the worker's name for it stands for, or null for a name this library does not know.</summary>
    internal static HtmlSharedTextureKind? ParseSharedTextureKind(string? name) =>
        name switch
        {
            "iosurface" => HtmlSharedTextureKind.IOSurface,
            "win32" => HtmlSharedTextureKind.Win32Handle,
            _ => null,
        };

    private static unsafe void CopyOut(SharedMemoryBuffer buffer, byte[] destination, int length)
    {
        byte* source = buffer.AcquirePointer();
        try
        {
            new ReadOnlySpan<byte>(source, length).CopyTo(destination);
        }
        finally
        {
            buffer.ReleasePointer();
        }
    }

    private static unsafe Bitmap CopyOutToBitmap(SharedMemoryBuffer buffer, int width, int height)
    {
        var bitmap = new Bitmap(width, height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        try
        {
            int rowBytes = checked(width * 4);
            int length = checked(rowBytes * height);
            byte* source = buffer.AcquirePointer();
            try
            {
                ReadOnlySpan<byte> src = new(source, length);
                Span<byte> dst = bitmap.GetPixelSpan();
                if (bitmap.RowBytes == rowBytes && dst.Length >= length)
                {
                    src.CopyTo(dst);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        src.Slice(y * rowBytes, rowBytes).CopyTo(dst.Slice(y * bitmap.RowBytes, rowBytes));
                    }
                }
            }
            finally
            {
                buffer.ReleasePointer();
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static async Task<TResponse> Request<TRequest, TResponse>(
        HtmlWorkerProcess process,
        IpcConnection connection,
        MessageType requestType,
        MessageType responseType,
        TRequest request,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            return await connection
                .RequestAsync<TRequest, TResponse>(requestType, responseType, request, limit.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The worker did not answer in time. A worker that hangs is of no use to anyone, so it goes, and the next
            // request starts a new one.
            s_logger.LogError(
                "The HTML renderer did not answer {Type} within {Timeout}; ending it",
                requestType,
                timeout
            );
            process.Kill();
            throw new HtmlWorkerException(
                $"The HTML renderer did not answer within {timeout.TotalSeconds:0} seconds, and was ended."
            );
        }
        catch (FFmpegWorkerException ex)
        {
            throw new HtmlRenderException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new HtmlWorkerException("The HTML renderer stopped while it was asked to draw a page.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (_process.IsRunning && _process.Generation == _generation)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                IpcMessage request = IpcMessage.Create(
                    _connection.NextId(),
                    MessageType.CloseHtmlPage,
                    new HtmlClosePageRequest { PageId = _pageId }
                );
                await _connection.SendAndReceiveAsync(request, limit.Token);
            }
        }
        catch (Exception ex)
            when (ex is IOException or OperationCanceledException or ObjectDisposedException or FFmpegWorkerException)
        { }
        finally
        {
            _buffer.Dispose();
            // The gate is not disposed: renders that are running or queued still release it, one after the other, and each of
            // them ends with the exception above instead of waiting for a semaphore that is gone. It holds no handle that needs
            // disposing, as nothing asks it for a wait handle.
        }
    }
}

/// <summary>Opens pages in the worker.</summary>
public sealed class HtmlWorkerClient(HtmlWorkerProcess? process = null)
{
    private readonly HtmlWorkerProcess _process = process ?? HtmlWorkerProcess.Shared;

    public HtmlWorkerProcess Process => _process;

    /// <summary>Opens a page: the worker loads it, waits until it is ready to be seeked, and reports what it learned.</summary>
    /// <exception cref="HtmlRuntimeMissingException">CEF is not installed.</exception>
    /// <exception cref="HtmlRenderException">The page could not be loaded.</exception>
    public Task<HtmlPage> OpenPageAsync(HtmlPageOptions options, CancellationToken ct = default) =>
        HtmlPage.OpenAsync(_process, options, ct);

    /// <summary>Asks the worker for what it is: the CEF it runs and whether Chromium's sandbox is on.</summary>
    public async Task<HtmlWorkerInfoResponse> QueryAsync(CancellationToken ct = default)
    {
        IpcConnection connection = await _process.EnsureStartedAsync(ct);
        IpcMessage response = await connection.SendAndReceiveAsync(
            IpcMessage.CreateSimple(connection.NextId(), MessageType.QueryHtmlWorker),
            ct
        );
        return response.GetPayload<HtmlWorkerInfoResponse>()
            ?? throw new HtmlWorkerException("The HTML renderer sent no description of itself.");
    }
}
