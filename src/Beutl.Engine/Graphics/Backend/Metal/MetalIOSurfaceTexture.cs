using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Html;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Backend.Metal;

/// <summary>
/// A frame that a browser process drew into an IOSurface: Skia samples it where it is, as a Metal texture of the device it renders on.
/// </summary>
/// <remarks>
/// <para>
/// The frame holds a reference of its own to the surface, so the process that made it may let go. A texture is opened on the draw, and
/// goes with the image that Skia made of it once Skia is done with it; nothing about it outlives the frame, and it is never tied to the
/// context that was current when the frame was fetched.
/// </para>
/// <para>
/// A canvas that is not on the GPU draws the memory of the surface itself: on a Mac the GPU and the CPU read the same pages, so there is
/// no copy either way.
/// </para>
/// </remarks>
internal sealed unsafe class MetalIOSurfaceTexture : HtmlTexture
{
    private static readonly ILogger s_logger = Log.CreateLogger<MetalIOSurfaceTexture>();

    private IntPtr _surface;
    private readonly int _width;
    private readonly int _height;
    private readonly int _rowBytes;

    private MetalIOSurfaceTexture(IntPtr surface, int width, int height, int rowBytes)
    {
        _surface = surface;
        _width = width;
        _height = height;
        _rowBytes = rowBytes;
    }

    public static HtmlTexture? TryOpenSurface(in HtmlSharedTexture texture)
    {
        if (texture.Handle > uint.MaxValue)
        {
            return null;
        }

        IntPtr surface = IOSurfaceInterop.IOSurfaceLookup((uint)texture.Handle);
        if (surface == IntPtr.Zero)
        {
            s_logger.LogDebug("IOSurface {Id} is not there", texture.Handle);
            return null;
        }

        int width = (int)IOSurfaceInterop.IOSurfaceGetWidth(surface);
        int height = (int)IOSurfaceInterop.IOSurfaceGetHeight(surface);
        if (
            width != texture.Width
            || height != texture.Height
            || IOSurfaceInterop.IOSurfaceGetPixelFormat(surface) != IOSurfaceInterop.BgraPixelFormat
        )
        {
            s_logger.LogDebug("IOSurface {Id} is not the frame that was announced", texture.Handle);
            IOSurfaceInterop.CFRelease(surface);
            return null;
        }

        return new MetalIOSurfaceTexture(
            surface,
            width,
            height,
            (int)IOSurfaceInterop.IOSurfaceGetBytesPerRow(surface)
        );
    }

    public override int Width => _width;

    public override int Height => _height;

    public override long ByteCount => (long)_rowBytes * _height;

    public override SKImage? CreateImage(GRRecordingContext? context, out IDisposable? cleanup)
    {
        ObjectDisposedException.ThrowIf(_surface == IntPtr.Zero, this);
        cleanup = null;
        if (
            context is GRContext { Backend: GRBackend.Metal } gpu
            && GraphicsContextFactory.SharedContext is Composite.CompositeContext composite
            && ReferenceEquals(composite.Metal.SkiaContext, gpu)
            && CreateGpuImage(gpu, composite.Metal) is { } image
        )
        {
            return image;
        }

        // Not on the GPU, or on one that is not the shared context: draw the pixels where they are.
        return CreateMappedImage(out cleanup);
    }

    private SKImage? CreateGpuImage(GRContext context, MetalContext metal)
    {
        IntPtr texture = IOSurfaceInterop.NewTexture(metal.MetalDevice, _surface, _width, _height);
        if (texture == IntPtr.Zero)
        {
            s_logger.LogDebug("Metal did not open the IOSurface as a texture");
            return null;
        }

        return WrapTexture(context, texture, _width, _height);
    }

    /// <summary>
    /// Gives <paramref name="texture"/> to Skia as an image, and with it the reference that the caller holds: the release callback is the
    /// only place that gives it back. Skia calls the callback when it is done with the image, and also when it does not take the texture
    /// and returns null, so the caller must not release the texture again.
    /// </summary>
    internal static SKImage? WrapTexture(GRContext context, IntPtr texture, int width, int height)
    {
        using var backend = new GRBackendTexture(width, height, false, new GRMtlTextureInfo(texture));
        // Skia keeps its own reference to the texture while it uses it; the one the caller made goes when the image is released.
        return SKImage.FromTexture(
            context,
            backend,
            GRSurfaceOrigin.TopLeft,
            SKColorType.Bgra8888,
            SKAlphaType.Premul,
            BitmapColorSpace.Srgb.SKColorSpace,
            static state => IOSurfaceInterop.ReleaseObject((IntPtr)state),
            texture
        );
    }

    private SKImage? CreateMappedImage(out IDisposable? cleanup)
    {
        cleanup = null;
        uint seed = 0;
        if (IOSurfaceInterop.IOSurfaceLock(_surface, IOSurfaceInterop.LockReadOnly, &seed) != 0)
        {
            return null;
        }

        var info = new SKImageInfo(
            _width,
            _height,
            SKColorType.Bgra8888,
            SKAlphaType.Premul,
            BitmapColorSpace.Srgb.SKColorSpace
        );
        using var pixmap = new SKPixmap(info, (IntPtr)IOSurfaceInterop.IOSurfaceGetBaseAddress(_surface), _rowBytes);
        SKImage? image = SKImage.FromPixels(pixmap);
        if (image is null)
        {
            IOSurfaceInterop.IOSurfaceUnlock(_surface, IOSurfaceInterop.LockReadOnly, &seed);
            return null;
        }

        cleanup = new Unlock(this, seed);
        return image;
    }

    public override void Dispose()
    {
        IntPtr surface = Interlocked.Exchange(ref _surface, IntPtr.Zero);
        if (surface != IntPtr.Zero)
        {
            IOSurfaceInterop.CFRelease(surface);
        }
    }

    private sealed class Unlock(MetalIOSurfaceTexture owner, uint seed) : IDisposable
    {
        public void Dispose()
        {
            uint value = seed;
            if (owner._surface != IntPtr.Zero)
            {
                IOSurfaceInterop.IOSurfaceUnlock(owner._surface, IOSurfaceInterop.LockReadOnly, &value);
            }
        }
    }
}
