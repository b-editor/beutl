using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Html;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Backend.Vulkan;

/// <summary>
/// A frame that a browser process drew with Direct3D 11 and gave this process the NT handle of: Skia samples it where it is, as an
/// image of the device it renders on.
/// </summary>
/// <remarks>
/// <para>
/// The frame owns the handle it was given, and closes it when it is disposed. The texture is opened once, as an image of the shared
/// Vulkan context, when the frame is made; each draw hands Skia that image again. The image is let go of when the frame is disposed
/// and every draw's hold on it is over, which Skia reports once the GPU is done with the work that sampled it: the first of the two
/// that comes last does it.
/// </para>
/// <para>
/// A canvas that is not on the GPU gets the pixels, read back through the shared context on the render thread; the memory of a
/// Direct3D texture cannot be mapped from here.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class VulkanWin32SharedTexture : HtmlTexture
{
    private static readonly ILogger s_logger = Log.CreateLogger<VulkanWin32SharedTexture>();

    private readonly VulkanContext _vulkan;
    private readonly VulkanContext.ImportedImage _imported;
    private readonly int _width;
    private readonly int _height;
    private nint _handle;

    // The frame's own hold on the image, and one for each draw that Skia has not finished with. Zero lets the image go.
    private int _references = 1;

    // What Skia is told about the image, made before the first draw and kept: every image Skia makes from it shares the state that
    // tracks the layout of the image, which a draw that reads the pixels back leaves changed.
    private readonly object _gate = new();
    private GRBackendTexture? _backend;

    private VulkanWin32SharedTexture(
        VulkanContext vulkan,
        nint handle,
        VulkanContext.ImportedImage imported,
        int width,
        int height
    )
    {
        _vulkan = vulkan;
        _handle = handle;
        _imported = imported;
        _width = width;
        _height = height;
    }

    [ThreadStatic]
    private static bool s_allowBackgroundOpen;

    /// <summary>
    /// Whether the renderer's device can open a texture here and now: on the render thread, where the shared context is made when it
    /// is not yet, and where the device is one that can import the handle type; or on a background prefetch thread launched once the
    /// shared context is already ready (TryOpenWin32Image records nothing on a queue).
    /// </summary>
    public static bool CanOpenOnThisThread()
    {
        if (RenderThread.Dispatcher.CheckAccess())
        {
            return GraphicsContextFactory.GetOrCreateShared() is VulkanContext { SupportsWin32TextureImport: true };
        }

        return s_allowBackgroundOpen
            && GraphicsContextFactory.SharedContext is VulkanContext { SupportsWin32TextureImport: true };
    }

    internal static BackgroundOpenScope AllowBackgroundOpenScope() => new();

    internal readonly struct BackgroundOpenScope : IDisposable
    {
        private readonly bool _previous;

        public BackgroundOpenScope()
        {
            _previous = s_allowBackgroundOpen;
            s_allowBackgroundOpen = true;
        }

        public void Dispose() => s_allowBackgroundOpen = _previous;
    }

    /// <summary>
    /// Takes <paramref name="texture"/>'s handle: it is closed here when the frame is not made. The texture is opened here, which is
    /// where it shows that the renderer's device can (it may be on another adapter than the browser's); the image is kept for the
    /// draws of the frame.
    /// </summary>
    public static HtmlTexture? TryOpenHandle(in HtmlSharedTexture texture)
    {
        nint handle = (nint)texture.Handle;
        if (handle == 0 || handle == -1)
        {
            return null;
        }

        if (GraphicsContextFactory.SharedContext is not VulkanContext vulkan || !vulkan.SupportsWin32TextureImport)
        {
            s_logger.LogDebug("The frame is a Direct3D 11 texture, which the renderer's device cannot open");
            CloseHandle(handle);
            return null;
        }

        if (
            !vulkan.TryOpenWin32Image(
                handle,
                texture.Width,
                texture.Height,
                out VulkanContext.ImportedImage imported,
                out string? failure
            )
        )
        {
            s_logger.LogWarning(
                "A Direct3D 11 texture of the HTML renderer could not be opened by this device: {Reason}",
                failure
            );
            CloseHandle(handle);
            return null;
        }

        return new VulkanWin32SharedTexture(vulkan, handle, imported, texture.Width, texture.Height);
    }

    public override int Width => _width;

    public override int Height => _height;

    public override long ByteCount => (long)_width * _height * 4;

    public override SKImage? CreateImage(GRRecordingContext? context, out IDisposable? cleanup)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        cleanup = null;

        // The image was opened on the context that was shared when the frame was fetched: that is the one it can be drawn on.
        if (!ReferenceEquals(GraphicsContextFactory.SharedContext, _vulkan))
        {
            return null;
        }

        if (context is GRContext gpu && ReferenceEquals(_vulkan.SkiaContextOrNull, gpu))
        {
            return CreateGpuImage(gpu);
        }

        return CreateReadbackImage();
    }

    private SKImage? CreateGpuImage(GRContext gpu)
    {
        GRBackendTexture backend;
        lock (_gate)
        {
            if (!TryAddReference())
            {
                return null;
            }

            if (_backend is null)
            {
                _vulkan.PrepareImportedImageForSampling(_imported);
                _backend = new GRBackendTexture(_width, _height, _vulkan.CreateImportedImageInfo(_imported));
            }

            backend = _backend;
        }

        // Skia calls the proc when it is done with the image, and also when it does not take the texture and returns null: the hold
        // that was added above is let go of the same way in both.
        return SKImage.FromTexture(
            gpu,
            backend,
            GRSurfaceOrigin.TopLeft,
            SKColorType.Bgra8888,
            SKAlphaType.Premul,
            BitmapColorSpace.Srgb.SKColorSpace,
            static state => ((VulkanWin32SharedTexture)state).Release(),
            this
        );
    }

    // For a canvas that draws on the CPU: the image is made on the GPU, where it is, and read into memory.
    private SKImage? CreateReadbackImage()
    {
        SKImage? result = null;
        void Read()
        {
            if (_vulkan.SkiaContextOrNull is not { } gpu)
            {
                return;
            }

            using SKImage? image = CreateGpuImage(gpu);
            if (image is null)
            {
                return;
            }

            var info = new SKImageInfo(
                _width,
                _height,
                SKColorType.Bgra8888,
                SKAlphaType.Premul,
                BitmapColorSpace.Srgb.SKColorSpace
            );
            using var bitmap = new SKBitmap(info);
            if (image.ReadPixels(info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
            {
                result = SKImage.FromBitmap(bitmap);
            }
        }

        if (RenderThread.Dispatcher.CheckAccess())
        {
            Read();
        }
        else
        {
            RenderThread.Dispatcher.Invoke(Read);
        }

        return result;
    }

    public override void Dispose()
    {
        nint handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0)
        {
            CloseHandle(handle);
            Release();
        }
    }

    // Takes a hold on the image for a draw, unless the frame has let go of it for good.
    private bool TryAddReference()
    {
        int current = Volatile.Read(ref _references);
        while (current > 0)
        {
            int seen = Interlocked.CompareExchange(ref _references, current + 1, current);
            if (seen == current)
            {
                return true;
            }

            current = seen;
        }

        return false;
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            _backend?.Dispose();
            _vulkan.ReleaseImportedImage(_imported);
        }
    }

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern int CloseHandle(nint handle);
}
