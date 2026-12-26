using System;
using System.Runtime.InteropServices;
using Silk.NET.Vulkan;
using SkiaSharp;

namespace Beutl.Graphics.Backend.Vulkan;

internal unsafe class VulkanTexture2D : ITexture2D, ITransparentClearableTexture, IVulkanContextResource
{
    protected readonly VulkanContext _context;
    protected readonly Silk.NET.Vulkan.Image _image;
    protected readonly DeviceMemory _memory;
    protected readonly ImageView _imageView;
    private readonly ImageView _sampledDepthView;
    protected readonly int _width;
    protected readonly int _height;
    protected readonly TextureFormat _format;
    protected readonly ulong _allocationSize;

    public VulkanContext OwnerContext => _context;
    protected ImageLayout _currentLayout = ImageLayout.Undefined;
    private TextureAccessDomain _accessDomain;
    private GRBackendTexture? _skiaBackendTexture;
    private bool _hasTransparentContents;
    protected bool _disposed;

    public VulkanTexture2D(
        VulkanContext context,
        int width,
        int height,
        TextureFormat format,
        ImageUsageFlags usage,
        int sampleCount = 1
    )
        : this(context, width, height, format, usage, null, sampleCount) { }

    // A graph subresource owns only its view; its parent owns the shared image and memory.
    protected VulkanTexture2D(
        VulkanContext context,
        int width,
        int height,
        TextureFormat format,
        Silk.NET.Vulkan.Image image,
        ImageView view,
        ImageUsageFlags usage
    )
    {
        _context = context;
        _width = width;
        _height = height;
        _format = format;
        _image = image;
        _imageView = view;
        Usage = usage;
    }

    protected VulkanTexture2D(
        VulkanContext context,
        int width,
        int height,
        TextureFormat format,
        ImageUsageFlags usage,
        void* pNext,
        int sampleCount = 1
    )
    {
        _context = context;
        _width = width;
        _height = height;
        _format = format;
        Usage = usage;
        SampleCount = sampleCount;

        var vk = context.Vk;
        var device = context.Device;

        _image = context.CreateTextureImage(
            format,
            width,
            height,
            arrayLayers: 1,
            usage,
            flags: 0,
            pNext,
            "image",
            samples: (SampleCountFlags)SampleCount
        );

        _memory = context.AllocateAndBindImageMemory(_image, "image", out ulong allocationSize);
        _allocationSize = allocationSize;

        Result result = context.TryCreateSingleLayerView(_image, format, arrayLayer: 0, out _imageView);
        if (result == Result.Success && SampleCount > 1 && format.HasStencil())
        {
            // A sampled depth/stencil view must select just one aspect.
            result = context.TryCreateImageView(
                _image,
                format,
                ImageViewType.Type2D,
                0,
                1,
                out _sampledDepthView,
                aspectMask: ImageAspectFlags.DepthBit
            );
            if (result != Result.Success)
                vk.DestroyImageView(device, _imageView, null);
        }

        if (result != Result.Success)
        {
            vk.DestroyImage(device, _image, null);
            vk.FreeMemory(device, _memory, null);
            throw new InvalidOperationException($"Failed to create Vulkan image view: {result}");
        }
    }

    public int Width => _width;

    public int Height => _height;

    public TextureFormat Format => _format;

    public int SampleCount { get; } = 1;

    internal ImageUsageFlags Usage { get; }

    public IntPtr NativeHandle => (IntPtr)_image.Handle;

    public IntPtr NativeViewHandle => (IntPtr)_imageView.Handle;

    public Silk.NET.Vulkan.Image ImageHandle => _image;

    public ImageView ImageViewHandle => _imageView;

    internal ImageView SampledImageViewHandle => _sampledDepthView.Handle != 0 ? _sampledDepthView : _imageView;

    internal void ThrowIfMultisampled(string operation)
    {
        if (SampleCount > 1)
            throw new NotSupportedException($"{operation} cannot use a multisampled texture.");
    }

    public void Upload(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfMultisampled(nameof(Upload));

        TransitionTo(ImageLayout.TransferDstOptimal);

        _context.UploadToImageLayer(
            data,
            _image,
            ImageAspectFlags.ColorBit,
            destinationArrayLayer: 0,
            (uint)_width,
            (uint)_height
        );

        TransitionTo(ImageLayout.ShaderReadOnlyOptimal);
        _hasTransparentContents = false;
    }

    public byte[] DownloadPixels()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfMultisampled(nameof(DownloadPixels));

        ImageLayout previousLayout = _currentLayout;
        TransitionTo(ImageLayout.TransferSrcOptimal);

        int bytesPerPixel = _format.BytesPerTexel();

        ulong bufferSize = (ulong)(_width * _height * bytesPerPixel);
        var pixelData = new byte[bufferSize];

        using var stagingBuffer = new VulkanBuffer(
            _context,
            bufferSize,
            BufferUsage.TransferDestination,
            MemoryProperty.HostVisible | MemoryProperty.HostCoherent
        );

        _context.RecordCommands(cmd =>
        {
            var region = new BufferImageCopy
            {
                BufferOffset = 0,
                BufferRowLength = 0,
                BufferImageHeight = 0,
                ImageSubresource = new ImageSubresourceLayers
                {
                    AspectMask = VulkanContext.GetCopyAspectMask(_format),
                    MipLevel = 0,
                    BaseArrayLayer = 0,
                    LayerCount = 1,
                },
                ImageOffset = new Offset3D(0, 0, 0),
                ImageExtent = new Extent3D((uint)_width, (uint)_height, 1),
            };

            // ReSharper disable once AccessToDisposedClosure
            _context.Vk.CmdCopyImageToBuffer(
                cmd,
                _image,
                ImageLayout.TransferSrcOptimal,
                stagingBuffer.Handle,
                1,
                &region
            );
        });

        // Restore the sampled layout in the same batch, then wait before mapping the staging buffer.
        TransitionTo(
            _format.IsDepthFormat() && previousLayout != ImageLayout.Undefined
                ? previousLayout
                : ImageLayout.ShaderReadOnlyOptimal
        );
        _context.FlushCommands(waitForCompletion: true);

        var srcPtr = stagingBuffer.Map();
        Marshal.Copy(srcPtr, pixelData, 0, (int)bufferSize);
        stagingBuffer.Unmap();

        return pixelData;
    }

    /// <summary>
    /// The default usage of renderer-owned color textures, including those shared with Skia.
    /// </summary>
    internal const ImageUsageFlags ColorTextureUsage =
        ImageUsageFlags.ColorAttachmentBit
        | ImageUsageFlags.SampledBit
        | ImageUsageFlags.TransferSrcBit
        | ImageUsageFlags.TransferDstBit;

    /// <summary>
    /// The layout established before handing backend writes to Skia for drawing.
    /// </summary>
    internal const ImageLayout SkiaInteropLayout = ImageLayout.ColorAttachmentOptimal;

    /// <summary>
    /// Builds the description Skia is handed for this image.
    /// </summary>
    /// <remarks>
    /// Subsequent backend transitions update the same mutable state Skia holds. In particular the
    /// allocation clear must replace Undefined before the first Skia access, otherwise Skia is allowed
    /// to discard that clear. The retained backend texture also observes transitions made by Skia.
    /// </remarks>
    internal GRVkImageInfo CreateSkiaImageInfo() =>
        new()
        {
            Image = _image.Handle,
            Alloc = new GRVkAlloc
            {
                Memory = (ulong)_memory.Handle,
                Offset = 0,
                Size = _allocationSize,
            },
            ImageTiling = (uint)ImageTiling.Optimal,
            ImageLayout = (uint)_currentLayout,
            Format = (uint)_format.ToVulkanFormat(),
            ImageUsageFlags = (uint)Usage,
            SampleCount = 1,
            LevelCount = 1,
            CurrentQueueFamily = _context.GraphicsQueueFamilyIndex,
            Protected = false,
            SharingMode = (uint)SharingMode.Exclusive,
        };

    public virtual SKSurface CreateSkiaSurface()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfMultisampled(nameof(CreateSkiaSurface));

        // Copies made by Skia share this handle's mutable Vulkan state. Retain one handle for the
        // texture's lifetime, including when Renderer3D creates a new surface for each frame.
        // Wrapping it as a texture rather than a render target lets Skia sample the surface in place:
        // DrawSurface reads it directly, and a snapshot shares it until the surface is written again.
        _skiaBackendTexture ??= new GRBackendTexture(_width, _height, CreateSkiaImageInfo());

        var grContext = _context.SkiaContext;
        var surface = SKSurface.Create(
            grContext,
            _skiaBackendTexture,
            GRSurfaceOrigin.TopLeft,
            1,
            _format.ToSkiaColorType(),
            SKColorSpace.CreateSrgbLinear()
        );

        if (surface == null)
        {
            throw new InvalidOperationException("Failed to create SkiaSharp surface from Vulkan backend texture");
        }

        // Wrapping records no Skia access and does not submit a pending backend upload. Preserve
        // Vulkan ownership until PrepareForSkiaRendering/Sampling performs that first handoff.
        if (!RequiresVulkanToSkiaHandoff)
            MarkSkiaAccess();
        return surface;
    }

    public void PrepareForRender()
    {
        TransitionTo(ImageLayout.ColorAttachmentOptimal);
        _accessDomain = TextureAccessDomain.Vulkan;
        _hasTransparentContents = false;
    }

    public void PrepareForSampling()
    {
        TransitionTo(ImageLayout.ShaderReadOnlyOptimal);
        _accessDomain = TextureAccessDomain.Vulkan;
    }

    public bool RequiresSkiaFlushForBackendInterop => _accessDomain == TextureAccessDomain.Skia;

    protected bool RequiresVulkanToSkiaHandoff => _accessDomain == TextureAccessDomain.Vulkan;

    public virtual void PrepareForSkiaRendering()
    {
        ThrowIfMultisampled(nameof(PrepareForSkiaRendering));

        // Consecutive Skia draws need neither a backend barrier nor a flush of Skia's task graph.
        if (_skiaBackendTexture != null && _accessDomain == TextureAccessDomain.Skia)
        {
            _hasTransparentContents = false;
            return;
        }

        bool requiresSubmission = _currentLayout != SkiaInteropLayout || RequiresVulkanToSkiaHandoff;
        TransitionTo(SkiaInteropLayout);
        if (requiresSubmission)
        {
            SubmitForSkia(requireCompletion: false);
        }
        MarkSkiaAccess();
        _hasTransparentContents = false;
    }

    public virtual void PrepareForSkiaSampling(bool requireCompletion)
    {
        ThrowIfMultisampled(nameof(PrepareForSkiaSampling));

        if (RequiresVulkanToSkiaHandoff)
        {
            SubmitForSkia(requireCompletion);
        }
        MarkSkiaAccess();
    }

    /// <summary>Submits the backend work Skia is about to consume.</summary>
    /// <remarks>
    /// Skia shares this texture's Vulkan queue, so submission order carries the hand-off; only a CPU reader
    /// needs the work finished.
    /// </remarks>
    protected virtual void SubmitForSkia(bool requireCompletion)
    {
        _context.FlushCommands(requireCompletion);
    }

    /// <summary>Gets whether a backend pass can read what Skia drew here without the CPU waiting for Skia.</summary>
    /// <remarks>
    /// Skia submits to this texture's own Vulkan queue, so submitting Skia's work first is enough: the layout
    /// barrier <see cref="PrepareForSampling"/> records reaches back over every earlier submission on the queue to
    /// Skia's colour-attachment writes.
    /// </remarks>
    internal virtual bool OrdersSkiaWritesOnGpu => true;

    protected void MarkSkiaAccess()
    {
        _accessDomain = TextureAccessDomain.Skia;
    }

    bool ITransparentClearableTexture.HasTransparentContents => _hasTransparentContents;

    void ITransparentClearableTexture.ClearToTransparent()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfMultisampled(nameof(ITransparentClearableTexture.ClearToTransparent));
        if (_format.IsDepthFormat())
        {
            throw new InvalidOperationException(
                "A depth texture cannot be initialized with a transparent color clear."
            );
        }
        if (_hasTransparentContents)
            return;

        TransitionTo(ImageLayout.TransferDstOptimal);
        _context.RecordCommands(commandBuffer =>
        {
            var range = new ImageSubresourceRange
            {
                AspectMask = _format.GetAspectMask(),
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = 1,
            };
            var transparent = new ClearColorValue(0, 0, 0, 0);
            _context.Vk.CmdClearColorImage(
                commandBuffer,
                _image,
                ImageLayout.TransferDstOptimal,
                &transparent,
                1,
                &range
            );
        });
        _accessDomain = TextureAccessDomain.Vulkan;
        _hasTransparentContents = true;
    }

    internal void MarkContentsUnknown()
    {
        _hasTransparentContents = false;
    }

    void ITransparentClearableTexture.MarkContentsTransparent()
    {
        _hasTransparentContents = true;
    }

    public virtual void TransitionTo(ImageLayout layout)
    {
        if (_skiaBackendTexture != null && _accessDomain == TextureAccessDomain.Skia)
        {
            // Snapshot and readback can change the source layout too. Flush before reading its
            // state, then enqueue our commands after Skia's submission on the shared Vulkan queue.
            _context.SkiaContext.Flush(submit: true, synchronous: false);
            _currentLayout = SkiaVulkanInterop.GetImageLayout(_skiaBackendTexture);
        }

        if (_currentLayout == layout)
        {
            _accessDomain = TextureAccessDomain.Vulkan;
            return;
        }

        _context.TransitionImageLayout(_image, _currentLayout, layout, _format.GetAspectMask());
        _currentLayout = layout;
        if (_skiaBackendTexture != null)
            SkiaVulkanInterop.SetImageLayout(_skiaBackendTexture, layout);
        _accessDomain = TextureAccessDomain.Vulkan;
    }

    public virtual void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _skiaBackendTexture?.Dispose();
        _skiaBackendTexture = null;

        ImageView imageView = _imageView;
        ImageView sampledDepthView = _sampledDepthView;
        Silk.NET.Vulkan.Image image = _image;
        DeviceMemory memory = _memory;
        _context.DeferRelease(() =>
        {
            // Only the shared context's canvases and reclaim queue wait for Skia's queued work before a texture goes.
            if (
                _context.SkiaContextOrNull is { } skia
                && !ReferenceEquals(GraphicsContextFactory.SharedContext, _context)
            )
            {
                skia.Flush(true, true);
                ImmediateCanvas.RecordFlush(ImmediateCanvasFlushKind.TextureRelease);
            }

            var vk = _context.Vk;
            var device = _context.Device;

            if (sampledDepthView.Handle != 0)
                vk.DestroyImageView(device, sampledDepthView, null);
            vk.DestroyImageView(device, imageView, null);
            vk.DestroyImage(device, image, null);
            vk.FreeMemory(device, memory, null);
        });
    }
}

internal enum TextureAccessDomain : byte
{
    None,
    Skia,
    Vulkan,
}
