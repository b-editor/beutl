using Beutl.Graphics.Backend.Composite;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using SkiaSharp;

namespace Beutl.Graphics.Backend.Metal;

internal sealed unsafe class MetalVulkanTexture2D : VulkanTexture2D
{
    private static readonly ILogger s_logger = Log.CreateLogger<MetalVulkanTexture2D>();

    private readonly MetalContext _metalContext;
    private readonly MetalVulkanTimeline? _timeline;
    private readonly IntPtr _metalTexture;

    private MetalVulkanTexture2D(
        MetalContext metalContext,
        MetalVulkanTimeline? timeline,
        VulkanContext vulkanContext,
        int width,
        int height,
        TextureFormat format,
        ImageUsageFlags usage,
        ExportMetalObjectCreateInfoEXT* exportInfo
    )
        : base(vulkanContext, width, height, format, usage, exportInfo)
    {
        _metalContext = metalContext;
        _timeline = timeline;

        _metalTexture = ExportMetalTexture();

        TransitionTo(SkiaInteropLayout);
    }

    public static MetalVulkanTexture2D Create(
        MetalContext metalContext,
        MetalVulkanTimeline? timeline,
        VulkanContext vulkanContext,
        int width,
        int height,
        TextureFormat format
    )
    {
        // Only vkCreateImage reads the export request, inside the base constructor, so it lives on this frame
        // and nothing is left to free when construction throws.
        var exportInfo = new ExportMetalObjectCreateInfoEXT
        {
            SType = StructureType.ExportMetalObjectCreateInfoExt,
            ExportObjectType = ExportMetalObjectTypeFlagsEXT.TextureBitExt,
            PNext = null,
        };
        return new MetalVulkanTexture2D(
            metalContext,
            timeline,
            vulkanContext,
            width,
            height,
            format,
            ColorTextureUsage,
            &exportInfo
        );
    }

    public override SKSurface CreateSkiaSurface()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_metalTexture == IntPtr.Zero)
        {
            s_logger.LogWarning("Cannot create SkiaSurface: Metal texture handle is null");
            throw new InvalidOperationException("Metal texture handle is null");
        }

        var textureInfo = new GRMtlTextureInfo(_metalTexture);
        var backendTexture = new GRBackendTexture(_width, _height, false, textureInfo);

        SKSurface surface = SKSurface.Create(
            _metalContext.SkiaContext,
            backendTexture,
            GRSurfaceOrigin.TopLeft,
            1,
            _format.ToSkiaColorType(),
            SKColorSpace.CreateSrgbLinear()
        );
        return surface;
    }

    protected override void SubmitForSkia(bool requireCompletion)
    {
        // MoltenVK and Skia's Metal queue share no submission order. Without a shared timeline, or for a CPU
        // reader, the backend work has to finish before Skia touches the texture.
        if (_timeline is null || requireCompletion)
        {
            _context.FlushCommands(waitForCompletion: true);
            return;
        }

        _timeline.OrderVulkanWorkBeforeSkia();
    }

    // A Vulkan pass that reads what Skia drew waits for Skia on the CPU; see MetalVulkanTimeline for why.
    internal override bool OrdersSkiaWritesOnGpu => false;

    public override void PrepareForSkiaRendering()
    {
        // Metal Skia surfaces do not hold a Vulkan GRBackendTexture handle, so consecutive Skia
        // draws stay on Skia's Metal queue without a Vulkan transition or synchronous Skia flush.
        if (RequiresSkiaFlushForBackendInterop)
        {
            MarkContentsUnknown();
            return;
        }

        base.PrepareForSkiaRendering();
    }

    public override void TransitionTo(ImageLayout layout)
    {
        if (RequiresSkiaFlushForBackendInterop)
        {
            // Flush any deferred Skia draw/clear on the separate Metal queue before MoltenVK
            // transitions or writes this shared MTLTexture.
            _metalContext.SkiaContext.Flush(submit: true, synchronous: true);
        }

        base.TransitionTo(layout);
    }

    private IntPtr ExportMetalTexture()
    {
        ExtMetalObjects metalObjects = CompositeContext.GetMetalObjects(_context);

        var exportTextureInfo = new ExportMetalTextureInfoEXT
        {
            SType = StructureType.ExportMetalTextureInfoExt,
            Image = _image,
            ImageView = _imageView,
            BufferView = default,
            Plane = ImageAspectFlags.ColorBit,
        };

        var exportInfo = new ExportMetalObjectsInfoEXT
        {
            SType = StructureType.ExportMetalObjectsInfoExt,
            PNext = &exportTextureInfo,
        };

        metalObjects.ExportMetalObjects(_context.Device, &exportInfo);

        return exportTextureInfo.MtlTexture;
    }
}
