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
/// The frame owns the handle it was given, and closes it when it is disposed. The texture is opened as an image on each draw, and
/// the image goes with what Skia makes of it once Skia is done with it, so nothing here depends on the context that was current
/// when the frame was fetched.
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

    private nint _handle;
    private readonly int _width;
    private readonly int _height;

    private VulkanWin32SharedTexture(nint handle, int width, int height)
    {
        _handle = handle;
        _width = width;
        _height = height;
    }

    /// <summary>
    /// Takes <paramref name="texture"/>'s handle: it is closed here when the frame is not made. The texture is opened once to see that
    /// the renderer's device can (it may be on another adapter than the browser's), and not kept: each draw opens it again.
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

        if (!vulkan.TryOpenWin32Image(handle, texture.Width, texture.Height, out VulkanContext.ImportedImage probe, out string? failure))
        {
            s_logger.LogWarning("A Direct3D 11 texture of the HTML renderer could not be opened by this device: {Reason}", failure);
            CloseHandle(handle);
            return null;
        }

        vulkan.DestroyImportedImage(probe);
        return new VulkanWin32SharedTexture(handle, texture.Width, texture.Height);
    }

    public override int Width => _width;

    public override int Height => _height;

    public override long ByteCount => (long)_width * _height * 4;

    public override SKImage? CreateImage(GRRecordingContext? context, out IDisposable? cleanup)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        cleanup = null;
        if (GraphicsContextFactory.SharedContext is not VulkanContext vulkan)
        {
            return null;
        }

        if (context is GRContext gpu && ReferenceEquals(vulkan.SkiaContextOrNull, gpu))
        {
            return CreateGpuImage(vulkan, gpu);
        }

        return CreateReadbackImage(vulkan);
    }

    private SKImage? CreateGpuImage(VulkanContext vulkan, GRContext gpu)
    {
        if (!vulkan.TryOpenWin32Image(_handle, _width, _height, out VulkanContext.ImportedImage imported, out string? failure))
        {
            s_logger.LogWarning("A Direct3D 11 texture could not be opened for drawing: {Reason}", failure);
            return null;
        }

        vulkan.PrepareImportedImageForSampling(imported);

        using var backend = new GRBackendTexture(_width, _height, vulkan.CreateImportedImageInfo(imported));
        SKImage? image = SKImage.FromTexture(
            gpu,
            backend,
            GRSurfaceOrigin.TopLeft,
            SKColorType.Bgra8888,
            SKAlphaType.Premul,
            BitmapColorSpace.Srgb.SKColorSpace,
            static state => ((ImportRelease)state).Run(),
            new ImportRelease(vulkan, imported));
        if (image is null)
        {
            vulkan.ReleaseImportedImage(imported);
        }

        return image;
    }

    // For a canvas that draws on the CPU: the image is made on the GPU, where it is, and read into memory.
    private SKImage? CreateReadbackImage(VulkanContext vulkan)
    {
        SKImage? result = null;
        void Read()
        {
            if (vulkan.SkiaContextOrNull is not { } gpu)
            {
                return;
            }

            using SKImage? image = CreateGpuImage(vulkan, gpu);
            if (image is null)
            {
                return;
            }

            var info = new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Premul, BitmapColorSpace.Srgb.SKColorSpace);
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
        }
    }

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern int CloseHandle(nint handle);

    private sealed class ImportRelease(VulkanContext vulkan, VulkanContext.ImportedImage imported)
    {
        public void Run() => vulkan.ReleaseImportedImage(imported);
    }
}
