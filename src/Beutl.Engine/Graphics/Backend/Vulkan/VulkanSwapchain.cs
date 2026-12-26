using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;

namespace Beutl.Graphics.Backend.Vulkan;

using Image = Silk.NET.Vulkan.Image;
using Semaphore = Silk.NET.Vulkan.Semaphore;

/// <summary>
/// Manages a Vulkan swapchain with HDR format negotiation.
/// </summary>
internal sealed unsafe class VulkanSwapchain : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<VulkanSwapchain>();

    private readonly Vk _vk;
    private readonly PhysicalDevice _physicalDevice;
    private readonly Device _device;
    private readonly SurfaceKHR _surface;
    private readonly KhrSwapchain _khrSwapchain;
    private readonly KhrSurface _khrSurface;

    private SwapchainKHR _swapchain;
    private Image[] _images = [];
    private ImageView[] _imageViews = [];
    private Format _format;
    private ColorSpaceKHR _colorSpace;
    private Extent2D _extent;
    private bool _isHdr;
    private bool _disposed;

    public VulkanSwapchain(
        Vk vk,
        Instance instance,
        PhysicalDevice physicalDevice,
        Device device,
        SurfaceKHR surface,
        uint width,
        uint height
    )
    {
        _vk = vk;
        _physicalDevice = physicalDevice;
        _device = device;
        _surface = surface;

        if (!vk.TryGetInstanceExtension(instance, out _khrSurface!))
            throw new InvalidOperationException("VK_KHR_surface extension is not available");

        if (!vk.TryGetDeviceExtension(instance, device, out _khrSwapchain!))
            throw new InvalidOperationException("VK_KHR_swapchain extension is not available");

        Create(width, height, default);
    }

    public bool IsHdr => _isHdr;
    public bool SrgbFormat { get; private set; }

    /// <summary>Whether the swapchain takes linear BT.2020 rather than sRGB-primaried values.</summary>
    public bool IsBt2020 => _colorSpace == ColorSpaceKHR.SpaceBT2020LinearExt;

    public Format Format => _format;
    public Extent2D Extent => _extent;
    public ImageView[] ImageViews => _imageViews;

    /// <summary>Recreates the swapchain at the given size.</summary>
    /// <remarks>The caller must have waited for the device to be idle.</remarks>
    public void Recreate(uint width, uint height)
    {
        var oldSwapchain = _swapchain;
        DestroyImageViews();

        // When a swapchain replaces one with a frame still on its way to the screen, MoltenVK 1.4.0 sets the layer's
        // drawableSize to 1x1 after taking the new size, so every later frame is one pixel stretched over the view.
        // MoltenVK 1.4.2 fixes it, but Silk.NET.MoltenVK.Native 2.23.0 ships 1.4.0. Destroying the old swapchain first
        // does the same to the layer before the new one sets its size.
        if (OperatingSystem.IsMacOS())
        {
            _khrSwapchain.DestroySwapchain(_device, oldSwapchain, null);
            _swapchain = default;
            oldSwapchain = default;
        }

        Create(width, height, oldSwapchain);

        if (oldSwapchain.Handle != 0)
            _khrSwapchain.DestroySwapchain(_device, oldSwapchain, null);
    }

    /// <summary>
    /// Reads the surface's current size, or returns null when the surface cannot be read or reports no size to follow.
    /// </summary>
    public Extent2D? GetSurfaceExtent()
    {
        SurfaceCapabilitiesKHR capabilities;
        if (
            _khrSurface.GetPhysicalDeviceSurfaceCapabilities(_physicalDevice, _surface, &capabilities) != Result.Success
        )
            return null;

        return UsableExtent(capabilities.CurrentExtent);
    }

    /// <summary>
    /// A surface's current extent, or null when the swapchain picks the size instead (0xFFFFFFFF, as on Wayland) or
    /// the surface has none (zero, as while its window is minimized).
    /// </summary>
    internal static Extent2D? UsableExtent(Extent2D current)
    {
        return current.Width is 0 or uint.MaxValue || current.Height is 0 or uint.MaxValue ? null : current;
    }

    public Result AcquireNextImage(Semaphore imageAvailable, Fence fence, out uint imageIndex)
    {
        uint index = 0;
        // A failed Recreate on macOS leaves no swapchain.
        var result =
            _swapchain.Handle == 0
                ? Result.ErrorSurfaceLostKhr
                : _khrSwapchain.AcquireNextImage(_device, _swapchain, ulong.MaxValue, imageAvailable, fence, &index);
        imageIndex = index;
        return result;
    }

    public Result Present(Queue queue, Semaphore renderFinished, uint imageIndex)
    {
        fixed (SwapchainKHR* pSwapchain = &_swapchain)
        {
            var presentInfo = new PresentInfoKHR
            {
                SType = StructureType.PresentInfoKhr,
                WaitSemaphoreCount = 1,
                PWaitSemaphores = &renderFinished,
                SwapchainCount = 1,
                PSwapchains = pSwapchain,
                PImageIndices = &imageIndex,
            };

            return _khrSwapchain.QueuePresent(queue, &presentInfo);
        }
    }

    /// <summary>
    /// Whether the present shader has to encode sRGB itself: a UNORM format stores its output unconverted,
    /// while an SRGB format encodes in hardware, the HDR float format takes linear values, and a linear
    /// color space expects linear components whatever the format.
    /// </summary>
    internal static bool RequiresShaderSrgbEncoding(Format format, ColorSpaceKHR colorSpace)
    {
        if (
            colorSpace
            is ColorSpaceKHR.SpaceExtendedSrgbLinearExt
                or ColorSpaceKHR.SpaceDisplayP3LinearExt
                or ColorSpaceKHR.SpaceBT709LinearExt
                or ColorSpaceKHR.SpaceBT2020LinearExt
                or ColorSpaceKHR.SpaceAdobergbLinearExt
        )
        {
            return false;
        }

        // Silk.NET has no format-property table, so read the numeric type from the name
        // (B8G8R8A8Unorm, A2B10G10R10UnormPack32, ...) rather than listing formats.
        return format.ToString().Contains("Unorm", StringComparison.Ordinal);
    }

    /// <summary>
    /// Alpha that the platform blends with what lies under the view where it can, else opaque. MoltenVK then makes the
    /// CAMetalLayer not opaque, so the UI shows where the present shader draws nothing: around a frame given a
    /// destination. The shader writes an alpha of 0 or 1 alone, so premultiplied and post-multiplied alpha show the same,
    /// and MoltenVK 1.4.0 offers only the latter. A Windows or X11 child window cannot be blended with its parent, so
    /// HdrBitmapView shapes it to the frame instead.
    /// </summary>
    internal static CompositeAlphaFlagsKHR SelectCompositeAlpha(
        CompositeAlphaFlagsKHR supported,
        bool blendsWithUnderlay
    )
    {
        if (blendsWithUnderlay)
        {
            if (supported.HasFlag(CompositeAlphaFlagsKHR.PreMultipliedBitKhr))
                return CompositeAlphaFlagsKHR.PreMultipliedBitKhr;
            if (supported.HasFlag(CompositeAlphaFlagsKHR.PostMultipliedBitKhr))
                return CompositeAlphaFlagsKHR.PostMultipliedBitKhr;
        }

        return CompositeAlphaFlagsKHR.OpaqueBitKhr;
    }

    private void Create(uint width, uint height, SwapchainKHR oldSwapchain)
    {
        SurfaceCapabilitiesKHR capabilities;
        _khrSurface.GetPhysicalDeviceSurfaceCapabilities(_physicalDevice, _surface, &capabilities);

        SelectFormat(out _format, out _colorSpace, out _isHdr);
        SrgbFormat = !RequiresShaderSrgbEncoding(_format, _colorSpace);

        _extent = SelectExtent(capabilities, width, height);

        // One image more than the minimum, so acquiring one rarely waits on the presentation engine.
        uint imageCount = capabilities.MinImageCount + 1;
        if (capabilities.MaxImageCount > 0 && imageCount > capabilities.MaxImageCount)
            imageCount = capabilities.MaxImageCount;

        var presentMode = SelectPresentMode();

        var createInfo = new SwapchainCreateInfoKHR
        {
            SType = StructureType.SwapchainCreateInfoKhr,
            Surface = _surface,
            MinImageCount = imageCount,
            ImageFormat = _format,
            ImageColorSpace = _colorSpace,
            ImageExtent = _extent,
            ImageArrayLayers = 1,
            ImageUsage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferDstBit,
            ImageSharingMode = SharingMode.Exclusive,
            PreTransform = capabilities.CurrentTransform,
            CompositeAlpha = SelectCompositeAlpha(capabilities.SupportedCompositeAlpha, OperatingSystem.IsMacOS()),
            PresentMode = presentMode,
            Clipped = Vk.True,
            OldSwapchain = oldSwapchain,
        };

        SwapchainKHR swapchain;
        var result = _khrSwapchain.CreateSwapchain(_device, &createInfo, null, &swapchain);
        if (result != Result.Success)
            throw new InvalidOperationException($"Failed to create Vulkan swapchain: {result}");

        _swapchain = swapchain;

        uint count = 0;
        _khrSwapchain.GetSwapchainImages(_device, _swapchain, &count, null);
        _images = new Image[count];
        fixed (Image* pImages = _images)
        {
            _khrSwapchain.GetSwapchainImages(_device, _swapchain, &count, pImages);
        }

        _imageViews = new ImageView[_images.Length];
        for (int i = 0; i < _images.Length; i++)
        {
            var viewInfo = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = _images[i],
                ViewType = ImageViewType.Type2D,
                Format = _format,
                Components = new ComponentMapping
                {
                    R = ComponentSwizzle.Identity,
                    G = ComponentSwizzle.Identity,
                    B = ComponentSwizzle.Identity,
                    A = ComponentSwizzle.Identity,
                },
                SubresourceRange = new ImageSubresourceRange
                {
                    AspectMask = ImageAspectFlags.ColorBit,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = 0,
                    LayerCount = 1,
                },
            };

            ImageView view;
            result = _vk.CreateImageView(_device, &viewInfo, null, &view);
            if (result != Result.Success)
                throw new InvalidOperationException($"Failed to create swapchain image view: {result}");

            _imageViews[i] = view;
        }

        s_logger.LogInformation(
            "Created swapchain: {Width}x{Height}, Format={Format}, ColorSpace={ColorSpace}, HDR={IsHdr}, Images={ImageCount}",
            _extent.Width,
            _extent.Height,
            _format,
            _colorSpace,
            _isHdr,
            _images.Length
        );
    }

    private void SelectFormat(out Format format, out ColorSpaceKHR colorSpace, out bool isHdr)
    {
        uint formatCount = 0;
        _khrSurface.GetPhysicalDeviceSurfaceFormats(_physicalDevice, _surface, &formatCount, null);

        var formats = new SurfaceFormatKHR[formatCount];
        fixed (SurfaceFormatKHR* pFormats = formats)
        {
            _khrSurface.GetPhysicalDeviceSurfaceFormats(_physicalDevice, _surface, &formatCount, pFormats);
        }

        foreach (var f in formats)
        {
            s_logger.LogDebug("Available surface format: {Format} / {ColorSpace}", f.Format, f.ColorSpace);
        }

        // On macOS, Core Animation clips EDR content to the layer's color space before it tone maps it (FitToDisplay),
        // and MoltenVK gives an extended linear sRGB swapchain an sRGB layer. A linear BT.2020 one keeps the colors a
        // wide-gamut screen shows, and without the metadata both show the same.
        if (SelectHdrFormat(formats, preferBt2020: OperatingSystem.IsMacOS()) is { } hdr)
        {
            format = hdr.Format;
            colorSpace = hdr.ColorSpace;
            isHdr = true;
            s_logger.LogInformation("Selected HDR format: R16G16B16A16_SFLOAT + {ColorSpace}", colorSpace);
            return;
        }

        foreach (var f in formats)
        {
            if (f.Format == Format.B8G8R8A8Srgb && f.ColorSpace == ColorSpaceKHR.SpaceSrgbNonlinearKhr)
            {
                format = f.Format;
                colorSpace = f.ColorSpace;
                isHdr = false;
                s_logger.LogInformation("Selected SDR format: B8G8R8A8_SRGB + SRGB_NONLINEAR");
                return;
            }
        }

        // Last resort: a pair the present path shows as intended, else the first available format
        if (formats.Length > 0)
        {
            SurfaceFormatKHR fallback = SelectFallbackFormat(formats);
            format = fallback.Format;
            colorSpace = fallback.ColorSpace;
            isHdr = false;
            s_logger.LogInformation("Selected fallback format: {Format} / {ColorSpace}", format, colorSpace);
            return;
        }

        throw new InvalidOperationException("No surface formats available");
    }

    /// <summary>
    /// Picks the half-float pair an HDR swapchain takes: linear BT.2020 when <paramref name="preferBt2020"/> is set and
    /// the surface offers it, else extended linear sRGB, or null when the surface has neither.
    /// </summary>
    internal static SurfaceFormatKHR? SelectHdrFormat(SurfaceFormatKHR[] formats, bool preferBt2020)
    {
        SurfaceFormatKHR? extendedSrgb = null;
        foreach (var f in formats)
        {
            if (f.Format != Format.R16G16B16A16Sfloat)
                continue;

            if (preferBt2020 && f.ColorSpace == ColorSpaceKHR.SpaceBT2020LinearExt)
                return f;

            if (f.ColorSpace == ColorSpaceKHR.SpaceExtendedSrgbLinearExt)
                extendedSrgb ??= f;
        }

        return extendedSrgb;
    }

    /// <summary>
    /// Picks the first pair the present path shows as intended, else the first format listed.
    /// </summary>
    /// <remarks>
    /// The present path writes sRGB-primaried values, either encoded with the sRGB curve (by an SRGB format or
    /// the shader) or left linear, so only color spaces with those primaries and the matching transfer fit.
    /// </remarks>
    internal static SurfaceFormatKHR SelectFallbackFormat(SurfaceFormatKHR[] formats)
    {
        foreach (var f in formats)
        {
            bool? expectsSrgbCurve = f.ColorSpace switch
            {
                ColorSpaceKHR.SpaceSrgbNonlinearKhr or ColorSpaceKHR.SpaceExtendedSrgbNonlinearExt => true,
                ColorSpaceKHR.SpaceExtendedSrgbLinearExt or ColorSpaceKHR.SpaceBT709LinearExt => false,
                _ => null,
            };
            bool writesSrgbCurve =
                f.Format.ToString().Contains("Srgb", StringComparison.Ordinal)
                || RequiresShaderSrgbEncoding(f.Format, f.ColorSpace);
            if (expectsSrgbCurve == writesSrgbCurve)
                return f;
        }

        return formats[0];
    }

    private PresentModeKHR SelectPresentMode()
    {
        uint modeCount = 0;
        _khrSurface.GetPhysicalDeviceSurfacePresentModes(_physicalDevice, _surface, &modeCount, null);

        var modes = new PresentModeKHR[modeCount];
        fixed (PresentModeKHR* pModes = modes)
        {
            _khrSurface.GetPhysicalDeviceSurfacePresentModes(_physicalDevice, _surface, &modeCount, pModes);
        }

        foreach (var mode in modes)
        {
            if (mode == PresentModeKHR.MailboxKhr)
                return PresentModeKHR.MailboxKhr;
        }

        // FIFO is always guaranteed
        return PresentModeKHR.FifoKhr;
    }

    private static Extent2D SelectExtent(SurfaceCapabilitiesKHR capabilities, uint requestedWidth, uint requestedHeight)
    {
        if (capabilities.CurrentExtent.Width != uint.MaxValue)
            return capabilities.CurrentExtent;

        return new Extent2D
        {
            Width = Math.Clamp(requestedWidth, capabilities.MinImageExtent.Width, capabilities.MaxImageExtent.Width),
            Height = Math.Clamp(
                requestedHeight,
                capabilities.MinImageExtent.Height,
                capabilities.MaxImageExtent.Height
            ),
        };
    }

    private void DestroyImageViews()
    {
        foreach (var view in _imageViews)
        {
            if (view.Handle != 0)
                _vk.DestroyImageView(_device, view, null);
        }

        _imageViews = [];
        _images = [];
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        DestroyImageViews();

        if (_swapchain.Handle != 0)
            _khrSwapchain.DestroySwapchain(_device, _swapchain, null);
    }
}
