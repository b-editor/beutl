using SkiaSharp;

namespace Beutl.Media.Html;

/// <summary>The kind of handle that names a texture of the GPU which another process drew a frame into.</summary>
public enum HtmlSharedTextureKind
{
    /// <summary>The id of an <c>IOSurface</c> (macOS), which a process of the same user opens with <c>IOSurfaceLookup</c>.</summary>
    IOSurface = 1,

    /// <summary>
    /// An NT handle of a Direct3D 11 texture (Windows), valid in this process. The frame that is made of it owns the handle, and closes
    /// it when it is disposed, or at once when it cannot be opened.
    /// </summary>
    Win32Handle = 2,
}

/// <summary>
/// Names a frame that a browser left in a texture of the GPU, for the renderer to sample where it is.
/// </summary>
/// <param name="Kind">What <paramref name="Handle"/> is.</param>
/// <param name="Handle">The handle of the texture, valid in this process.</param>
/// <param name="Width">The width of the frame in pixels.</param>
/// <param name="Height">The height of the frame in pixels.</param>
/// <param name="RowBytes">The distance between two rows of the texture in bytes, where the texture has rows.</param>
public readonly record struct HtmlSharedTexture(
    HtmlSharedTextureKind Kind,
    ulong Handle,
    int Width,
    int Height,
    int RowBytes
);

/// <summary>
/// A frame of an HTML page: pixels in memory, or a texture of the GPU that the browser drew into and shared with this process.
/// </summary>
/// <remarks>
/// Both are premultiplied BGRA in sRGB, with what the page left empty transparent. A frame is shared by the clips that draw it and
/// never written again; whatever holds it releases it when it is done.
/// </remarks>
public sealed class HtmlFrame : IDisposable
{
    private readonly HtmlTexture? _texture;
    private Bitmap? _bitmap;
    private int _disposed;

    private HtmlFrame(Bitmap? bitmap, HtmlTexture? texture, IReadOnlyList<string> warnings)
    {
        _bitmap = bitmap;
        _texture = texture;
        Warnings = warnings;
    }

    /// <summary>The frame of pixels in memory; the frame owns <paramref name="bitmap"/> from now on.</summary>
    public static HtmlFrame FromBitmap(Bitmap bitmap) => FromBitmap(bitmap, []);

    /// <summary>The frame of pixels in memory, with what the page reported while it drew them; the frame owns <paramref name="bitmap"/> from now on.</summary>
    /// <param name="bitmap">The pixels.</param>
    /// <param name="warnings">What the page reported while it drew the frame, as <see cref="Warnings"/> says.</param>
    public static HtmlFrame FromBitmap(Bitmap bitmap, IReadOnlyList<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(warnings);
        return new HtmlFrame(bitmap, null, warnings);
    }

    /// <summary>
    /// Opens the texture that a browser process shared, for drawing it as it is. The frame keeps its own reference to the texture, so
    /// the process that made it may let go of it once this has returned.
    /// </summary>
    /// <returns>The frame, or null when this process cannot open that texture: the caller asks for pixels instead.</returns>
    public static HtmlFrame? FromSharedTexture(in HtmlSharedTexture texture) => FromSharedTexture(texture, []);

    /// <summary>
    /// Opens the texture that a browser process shared, as <see cref="FromSharedTexture(in HtmlSharedTexture)"/> does, for a frame that
    /// comes with what the page reported while it drew it.
    /// </summary>
    /// <param name="texture">The texture the browser drew the frame into.</param>
    /// <param name="warnings">What the page reported while it drew the frame, as <see cref="Warnings"/> says.</param>
    /// <returns>The frame, or null when this process cannot open that texture: the caller asks for pixels instead.</returns>
    public static HtmlFrame? FromSharedTexture(in HtmlSharedTexture texture, IReadOnlyList<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        HtmlTexture? opened = HtmlTexture.TryOpen(texture);
        return opened is null ? null : new HtmlFrame(null, opened, warnings);
    }

    /// <summary>
    /// What the page reported while the browser drew this frame, in the order it reported it: a script of the page that threw (the
    /// <c>seek</c> among them), a message it wrote to the console as an error, a request that was refused. The page was drawn all the same,
    /// and these say why the picture may not be the one its author meant. Nothing for a page that had nothing to report.
    /// </summary>
    /// <remarks>
    /// A frame is shared by every clip that draws it and kept for the time it was drawn at, so the clips that are served it from the cache
    /// have the same warnings as the one that asked for the browser to draw it. A browser that says a page is as it was when it drew an
    /// earlier frame has the earlier frame stand for the time (<see cref="IHtmlPage.RenderFrameIfChanged"/>), which is why a page that
    /// reports something at a time is drawn at that time and never taken for unchanged.
    /// </remarks>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>
    /// Whether the thread that asks can open a texture of this kind now. Some kinds can be opened only on the render thread, by the
    /// device that draws there (a Direct3D 11 texture is opened as an image of the renderer's Vulkan device), and a caller that is not
    /// on it takes the pixels of the frame instead, this time and not for good.
    /// </summary>
    public static bool CanOpenSharedTextures(HtmlSharedTextureKind kind) => HtmlTexture.CanOpen(kind);

    /// <summary>The pixels of a frame that is in memory, or null for a texture of the GPU.</summary>
    public Bitmap? Bitmap => _bitmap;

    /// <summary>Whether the frame is a texture of the GPU, which the renderer samples without reading it into memory.</summary>
    public bool IsTexture => _texture is not null;

    public int PixelWidth => _texture?.Width ?? _bitmap?.Width ?? 0;

    public int PixelHeight => _texture?.Height ?? _bitmap?.Height ?? 0;

    /// <summary>Whether the frame has been released, and with it the pixels or the texture it held.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>The memory the frame takes, which the frame cache counts it by.</summary>
    public long ByteCount => _texture?.ByteCount ?? _bitmap?.ByteCount ?? 0;

    internal HtmlTexture? Texture => _texture;

    /// <summary>Marks the pixels as final, so that nothing writes a frame that several clips share.</summary>
    internal void SetImmutable() => _bitmap?.SKBitmap.SetImmutable();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _texture?.Dispose();
        Bitmap? bitmap = Interlocked.Exchange(ref _bitmap, null);
        bitmap?.Dispose();
    }
}

/// <summary>A texture of the GPU that was drawn by another process, and how to draw it on a canvas.</summary>
internal abstract class HtmlTexture : IDisposable
{
    public abstract int Width { get; }

    public abstract int Height { get; }

    public abstract long ByteCount { get; }

    /// <summary>
    /// Gives an image of the frame that <paramref name="context"/> samples on the GPU, or, for a canvas that draws on the CPU, one over
    /// the frame's memory. The image is good until <paramref name="cleanup"/> is disposed, which the caller does after the draw call.
    /// </summary>
    /// <param name="context">The Skia context of the canvas, or null for a canvas that is not on the GPU.</param>
    /// <param name="cleanup">Releases what the image stands on.</param>
    public abstract SKImage? CreateImage(GRRecordingContext? context, out IDisposable? cleanup);

    public abstract void Dispose();

    public static bool CanOpen(HtmlSharedTextureKind kind) =>
        kind switch
        {
            HtmlSharedTextureKind.IOSurface => OperatingSystem.IsMacOS(),
            HtmlSharedTextureKind.Win32Handle => OperatingSystem.IsWindows()
                && global::Beutl.Graphics.Backend.Vulkan.VulkanWin32SharedTexture.CanOpenOnThisThread(),
            _ => false,
        };

    public static HtmlTexture? TryOpen(in HtmlSharedTexture texture)
    {
        if (texture.Width <= 0 || texture.Height <= 0)
        {
            return null;
        }

        return texture.Kind switch
        {
            HtmlSharedTextureKind.IOSurface when OperatingSystem.IsMacOS() =>
                global::Beutl.Graphics.Backend.Metal.MetalIOSurfaceTexture.TryOpenSurface(texture),
            HtmlSharedTextureKind.Win32Handle when OperatingSystem.IsWindows() =>
                global::Beutl.Graphics.Backend.Vulkan.VulkanWin32SharedTexture.TryOpenHandle(texture),
            _ => null,
        };
    }
}
