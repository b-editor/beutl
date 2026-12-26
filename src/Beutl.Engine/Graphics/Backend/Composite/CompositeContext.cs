using Beutl.Graphics.Backend.Metal;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics3D;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using SkiaSharp;

namespace Beutl.Graphics.Backend.Composite;

internal sealed class CompositeContext : IGraphicsContext
{
    private bool _disposed;

    public CompositeContext(VulkanInstance vulkanInstance, VulkanPhysicalDeviceInfo physicalDevice)
    {
        // Skia renders through Metal here, because the macOS libSkiaSharp is built without Vulkan, and only a device
        // MoltenVK drives has a Metal device behind it. A context on any other driver, SwiftShader for one, would have
        // no Skia GPU context, so the device is refused before anything is created on it and GraphicsContextFactory
        // falls back to CPU rendering instead.
        if (!physicalDevice.IsMoltenVK)
        {
            throw new NotSupportedException(
                $"{physicalDevice.Name} is not driven by MoltenVK, and Skia on macOS renders only through Metal."
            );
        }

        Vulkan = new VulkanContext(vulkanInstance, physicalDevice);
        try
        {
            Metal = new MetalContext(ExportMetalDevice(Vulkan));
        }
        catch
        {
            // The factory falls back to CPU rendering on this failure and does not retry, so nothing else would
            // release the Vulkan device.
            Vulkan.Dispose();
            throw;
        }

        Timeline = MetalVulkanTimeline.TryCreate(Metal, Vulkan);
    }

    // Textures and shared events cross between Skia and Vulkan, so Skia has to render on the GPU Vulkan selected, which
    // on a Mac with two GPUs need not be the system default. A device that cannot say which it is gets refused.
    internal static unsafe IntPtr ExportMetalDevice(VulkanContext vulkan)
    {
        ExtMetalObjects metalObjects = GetMetalObjects(vulkan);

        var deviceInfo = new ExportMetalDeviceInfoEXT { SType = StructureType.ExportMetalDeviceInfoExt };
        var objectsInfo = new ExportMetalObjectsInfoEXT
        {
            SType = StructureType.ExportMetalObjectsInfoExt,
            PNext = &deviceInfo,
        };
        metalObjects.ExportMetalObjects(vulkan.Device, &objectsInfo);

        return deviceInfo.MtlDevice != IntPtr.Zero
            ? deviceInfo.MtlDevice
            : throw new NotSupportedException("The Vulkan device did not report the Metal device behind it.");
    }

    // The constructor refuses a device without the extension, so everything built on a context can count on it.
    internal static ExtMetalObjects GetMetalObjects(VulkanContext vulkan)
    {
        if (!vulkan.Vk.TryGetDeviceExtension(vulkan.Instance, vulkan.Device, out ExtMetalObjects metalObjects))
        {
            throw new NotSupportedException(
                "VK_EXT_metal_objects is not available, so the Metal device behind the Vulkan device is not known."
            );
        }

        return metalObjects;
    }

    public GraphicsBackend Backend => GraphicsBackend.Metal;

    public GRContext SkiaContext => Metal.SkiaContext;

    public MetalContext Metal { get; }

    public VulkanContext Vulkan { get; }

    /// <summary>Gets the GPU-side ordering between Skia's Metal queue and the Vulkan queue, when the device has one.</summary>
    internal MetalVulkanTimeline? Timeline { get; }

    public bool Supports3DRendering => Vulkan.Supports3DRendering;

    public int MaxAttachmentDimension => Vulkan.MaxAttachmentDimension;

    public int MaxCubeFaceDimension => Vulkan.MaxCubeFaceDimension;

    public int GetSupportedSampleCount(int requested, IReadOnlyList<TextureFormat> formats) =>
        Vulkan.GetSupportedSampleCount(requested, formats);

    /// <inheritdoc cref="VulkanContext.MaxImageDimension2D"/>
    internal int MaxImageDimension2D => Vulkan.MaxImageDimension2D;

    public ITexture2D CreateTexture2D(int width, int height, TextureFormat format)
    {
        if (!format.IsDepthFormat())
        {
            // The Metal texture is built first and MoltenVK aborts the process on an over-limit extent, so
            // the refusal cannot be left to the Vulkan path this shares its limits with.
            Vulkan.ThrowIfCannotMakeAttachableImage(MaxImageDimension2D, width, height);

            var texture = MetalVulkanTexture2D.Create(Metal, Timeline, Vulkan, width, height, format);
            VulkanContext.RecordTextureAllocation(format);
            return texture;
        }

        return Vulkan.CreateTexture2D(width, height, format);
    }

    public ITexture2D CreateTexture2D(int width, int height, TextureFormat format, int sampleCount) =>
        sampleCount == 1
            ? CreateTexture2D(width, height, format)
            : Vulkan.CreateTexture2D(width, height, format, sampleCount);

    public ITextureCube CreateTextureCube(int size, TextureFormat format)
    {
        return Vulkan.CreateTextureCube(size, format);
    }

    public ITextureArray CreateTextureArray(int width, int height, uint arraySize, TextureFormat format)
    {
        return Vulkan.CreateTextureArray(width, height, arraySize, format);
    }

    public ITextureCubeArray CreateTextureCubeArray(int size, uint arraySize, TextureFormat format)
    {
        return Vulkan.CreateTextureCubeArray(size, arraySize, format);
    }

    public IBuffer CreateBuffer(ulong size, BufferUsage usage, MemoryProperty memoryProperty)
    {
        return Vulkan.CreateBuffer(size, usage, memoryProperty);
    }

    public IShaderCompiler CreateShaderCompiler()
    {
        return Vulkan.CreateShaderCompiler();
    }

    public IRenderPass3D CreateRenderPass3D(
        IReadOnlyList<TextureFormat> colorFormats,
        TextureFormat? depthFormat,
        AttachmentLoadOp colorLoadOp = AttachmentLoadOp.Clear,
        AttachmentLoadOp depthLoadOp = AttachmentLoadOp.Clear
    )
    {
        return Vulkan.CreateRenderPass3D(colorFormats, depthFormat, colorLoadOp, depthLoadOp);
    }

    public IRenderPass3D CreateRenderPass3D(
        IReadOnlyList<TextureFormat> colorFormats,
        TextureFormat? depthFormat,
        AttachmentLoadOp colorLoadOp,
        AttachmentLoadOp depthLoadOp,
        int sampleCount
    ) => Vulkan.CreateRenderPass3D(colorFormats, depthFormat, colorLoadOp, depthLoadOp, sampleCount);

    public IFramebuffer3D CreateFramebuffer3D(
        IRenderPass3D renderPass,
        IReadOnlyList<ITexture2D> colorTextures,
        ITexture2D? depthTexture
    )
    {
        return Vulkan.CreateFramebuffer3D(renderPass, colorTextures, depthTexture);
    }

    public IPipeline3D CreatePipeline3D(
        IRenderPass3D renderPass,
        byte[] vertexShaderSpirv,
        byte[] fragmentShaderSpirv,
        DescriptorBinding[] descriptorBindings,
        VertexInputDescription vertexInput,
        PipelineOptions? options = null
    )
    {
        return Vulkan.CreatePipeline3D(
            renderPass,
            vertexShaderSpirv,
            fragmentShaderSpirv,
            descriptorBindings,
            vertexInput,
            options
        );
    }

    public IDescriptorSet CreateDescriptorSet(IPipeline3D pipeline, DescriptorPoolSize[] poolSizes)
    {
        return Vulkan.CreateDescriptorSet(pipeline, poolSizes);
    }

    public ISampler CreateSampler(
        SamplerFilter minFilter = SamplerFilter.Linear,
        SamplerFilter magFilter = SamplerFilter.Linear,
        SamplerAddressMode addressModeU = SamplerAddressMode.ClampToEdge,
        SamplerAddressMode addressModeV = SamplerAddressMode.ClampToEdge
    )
    {
        return Vulkan.CreateSampler(minFilter, magFilter, addressModeU, addressModeV);
    }

    public void CopyBuffer(IBuffer source, IBuffer destination, ulong size)
    {
        Vulkan.CopyBuffer(source, destination, size);
    }

    public void CopyTexture(ITexture2D source, ITexture2D destination)
    {
        Vulkan.CopyTexture(source, destination);
    }

    public void CopyTextureToCubeFace(ITexture2D source, ITextureCube destination, int faceIndex)
    {
        Vulkan.CopyTextureToCubeFace(source, destination, faceIndex);
    }

    public void BlitTextureToCubeFace(ITexture2D source, ITextureCube destination, int faceIndex)
    {
        Vulkan.BlitTextureToCubeFace(source, destination, faceIndex);
    }

    public void CopyTextureToArrayLayer(ITexture2D source, ITextureArray destination, int layerIndex)
    {
        Vulkan.CopyTextureToArrayLayer(source, destination, layerIndex);
    }

    public void CopyTextureToCubeArrayFace(
        ITexture2D source,
        ITextureCubeArray destination,
        int arrayIndex,
        int faceIndex
    )
    {
        Vulkan.CopyTextureToCubeArrayFace(source, destination, arrayIndex, faceIndex);
    }

    public void WaitIdle()
    {
        Vulkan.WaitIdle();
        Metal.WaitIdle();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            // Programs that renderers share are keyed by the Metal context but built on the Vulkan device, so they
            // have to go before either is torn down.
            DepthTransformPasses.RetireContextBeforeTeardown(this);
            RenderProgramCaches.RetireContextBeforeTeardown(Metal.SkiaContext);
        }
        finally
        {
            if (Timeline != null)
            {
                // Vulkan first: the Metal waits only finish once the Vulkan signals they wait for have run.
                Vulkan.WaitIdle();
                Metal.WaitForHandOffs();
                Timeline.Dispose();
            }

            Vulkan.Dispose();
            Metal.Dispose();
        }
    }
}
