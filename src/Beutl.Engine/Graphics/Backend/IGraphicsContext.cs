using System.Collections.Generic;
using Beutl.Graphics3D;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Backend;

public interface IGraphicsContext : IDisposable
{
    GraphicsBackend Backend { get; }

    GRContext SkiaContext { get; }

    /// <summary>
    /// Gets a value indicating whether 3D rendering is supported.
    /// </summary>
    bool Supports3DRendering { get; }

    /// <summary>
    /// Gets the largest square this device can both sample and attach, in pixels.
    /// </summary>
    /// <remarks>
    /// An intermediate render target is drawn into and then sampled, so it has to satisfy the device's
    /// framebuffer limit as well as its image limit, and those are not the same number. Working density is
    /// reduced to keep a buffer inside this; a fixed ceiling would ask a smaller device for an attachment it
    /// cannot make.
    /// </remarks>
    int MaxAttachmentDimension { get; }

    /// <summary>
    /// Gets the largest cube face this device can create and sample, in pixels.
    /// </summary>
    /// <remarks>
    /// A cube image answers to its own limit rather than to <see cref="MaxAttachmentDimension"/>, and a
    /// device may set the two differently. A pass that renders a cube through per-face 2D attachments has to
    /// fit both. Every allocation a context makes is refused before the driver sees an extent past the
    /// limit for its kind, because the drivers do not refuse it themselves.
    /// </remarks>
    int MaxCubeFaceDimension { get; }

    /// <summary>
    /// Gets the largest sample count at or below <paramref name="requested"/> supported by every listed
    /// format for use as both an attachment and a sampled image.
    /// </summary>
    /// <param name="requested">The upper bound for the sample count.</param>
    /// <param name="formats">The formats that must all support the returned sample count.</param>
    /// <returns>A power of two, or 1 when multisampling is unavailable or no formats are supplied.</returns>
    int GetSupportedSampleCount(int requested, IReadOnlyList<TextureFormat> formats) => 1;

    /// <summary>
    /// Creates a 2D texture.
    /// </summary>
    /// <param name="width">The width of the texture.</param>
    /// <param name="height">The height of the texture.</param>
    /// <param name="format">The texture format.</param>
    ITexture2D CreateTexture2D(int width, int height, TextureFormat format);

    /// <summary>
    /// Creates a 2D texture for rendering and sampling with the specified sample count.
    /// </summary>
    /// <param name="width">The width of the texture.</param>
    /// <param name="height">The height of the texture.</param>
    /// <param name="format">The texture format.</param>
    /// <param name="sampleCount">A power of two from 1 through 64.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sampleCount"/> is invalid.</exception>
    /// <exception cref="NotSupportedException">The backend cannot create the requested multisampled texture.</exception>
    ITexture2D CreateTexture2D(int width, int height, TextureFormat format, int sampleCount)
    {
        AttachmentSampleCount.Validate(sampleCount);
        if (sampleCount != 1)
            throw new NotSupportedException("This backend does not support multisampled textures.");

        return CreateTexture2D(width, height, format);
    }

    /// <summary>
    /// Creates a cube map texture (for point light shadow maps).
    /// </summary>
    /// <param name="size">The size (width and height) of each cube face.</param>
    /// <param name="format">The texture format.</param>
    ITextureCube CreateTextureCube(int size, TextureFormat format);

    /// <summary>
    /// Creates a 2D texture array (for multiple shadow maps).
    /// </summary>
    /// <param name="width">The width of each layer.</param>
    /// <param name="height">The height of each layer.</param>
    /// <param name="arraySize">The number of layers in the array.</param>
    /// <param name="format">The texture format.</param>
    ITextureArray CreateTextureArray(int width, int height, uint arraySize, TextureFormat format);

    /// <summary>
    /// Creates a cube map texture array (for multiple point light shadow maps).
    /// </summary>
    /// <param name="size">The size (width and height) of each cube face.</param>
    /// <param name="arraySize">The number of cube maps in the array.</param>
    /// <param name="format">The texture format.</param>
    ITextureCubeArray CreateTextureCubeArray(int size, uint arraySize, TextureFormat format);

    /// <summary>
    /// Creates a new GPU buffer.
    /// </summary>
    IBuffer CreateBuffer(ulong size, BufferUsage usage, MemoryProperty memoryProperty);

    /// <summary>
    /// Creates a new shader compiler.
    /// </summary>
    /// <returns>
    /// A fresh caller-owned compiler. The caller must dispose it after use when the returned implementation also
    /// implements <see cref="IDisposable"/>.
    /// </returns>
    IShaderCompiler CreateShaderCompiler();

    /// <summary>
    /// Creates a new render pass with multiple color attachments and an optional depth attachment.
    /// </summary>
    /// <param name="colorFormats">Formats for each color attachment.</param>
    /// <param name="depthFormat">Format for the depth attachment, or <see langword="null"/> for a color-only pass.</param>
    /// <param name="colorLoadOp">The load operation for color attachments.</param>
    /// <param name="depthLoadOp">The load operation for the depth attachment; ignored when <paramref name="depthFormat"/> is null.</param>
    IRenderPass3D CreateRenderPass3D(
        IReadOnlyList<TextureFormat> colorFormats,
        TextureFormat? depthFormat,
        AttachmentLoadOp colorLoadOp = AttachmentLoadOp.Clear,
        AttachmentLoadOp depthLoadOp = AttachmentLoadOp.Clear
    );

    /// <summary>
    /// Creates a 3D render pass whose attachments all have the specified sample count.
    /// </summary>
    /// <param name="colorFormats">Formats for each color attachment.</param>
    /// <param name="depthFormat">Format for the depth attachment, or <see langword="null"/> for a color-only pass.</param>
    /// <param name="colorLoadOp">The load operation for color attachments.</param>
    /// <param name="depthLoadOp">The load operation for the depth attachment, if present.</param>
    /// <param name="sampleCount">A power of two from 1 through 64.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sampleCount"/> is invalid.</exception>
    /// <exception cref="NotSupportedException">The backend cannot create the requested multisampled pass.</exception>
    IRenderPass3D CreateRenderPass3D(
        IReadOnlyList<TextureFormat> colorFormats,
        TextureFormat? depthFormat,
        AttachmentLoadOp colorLoadOp,
        AttachmentLoadOp depthLoadOp,
        int sampleCount
    )
    {
        AttachmentSampleCount.Validate(sampleCount);
        if (sampleCount != 1)
            throw new NotSupportedException("This backend does not support multisampled render passes.");

        return CreateRenderPass3D(colorFormats, depthFormat, colorLoadOp, depthLoadOp);
    }

    /// <summary>
    /// Creates a new 3D framebuffer with multiple color attachments.
    /// </summary>
    /// <param name="renderPass">The render pass to use with this framebuffer.</param>
    /// <param name="colorTextures">The color attachment textures.</param>
    /// <param name="depthTexture">The depth attachment texture, or <see langword="null"/> for a color-only framebuffer.</param>
    /// <exception cref="InvalidOperationException">An attachment exceeds the device's framebuffer limits.</exception>
    IFramebuffer3D CreateFramebuffer3D(
        IRenderPass3D renderPass,
        IReadOnlyList<ITexture2D> colorTextures,
        ITexture2D? depthTexture
    );

    /// <summary>
    /// Creates a new 3D pipeline.
    /// </summary>
    /// <param name="renderPass">The render pass for the pipeline.</param>
    /// <param name="vertexShaderSpirv">The compiled vertex shader SPIR-V bytecode.</param>
    /// <param name="fragmentShaderSpirv">The compiled fragment shader SPIR-V bytecode.</param>
    /// <param name="descriptorBindings">The descriptor bindings for the pipeline.</param>
    /// <param name="vertexInput">The vertex input description. Use VertexInputDescription.Empty for fullscreen passes.</param>
    /// <param name="options">
    /// Pipeline options, including specialization constants and fixed-function state. If null, uses
    /// <see cref="PipelineOptions.Default"/>. Specialization constants are captured during this call and form
    /// part of the created pipeline's identity.
    /// </param>
    /// <returns>A new pipeline instance.</returns>
    IPipeline3D CreatePipeline3D(
        IRenderPass3D renderPass,
        byte[] vertexShaderSpirv,
        byte[] fragmentShaderSpirv,
        DescriptorBinding[] descriptorBindings,
        VertexInputDescription vertexInput,
        PipelineOptions? options = null
    );

    /// <summary>
    /// Creates a new descriptor set.
    /// </summary>
    IDescriptorSet CreateDescriptorSet(IPipeline3D pipeline, DescriptorPoolSize[] poolSizes);

    /// <summary>
    /// Creates a new texture sampler.
    /// </summary>
    /// <param name="minFilter">The minification filter.</param>
    /// <param name="magFilter">The magnification filter.</param>
    /// <param name="addressModeU">The address mode for U coordinate.</param>
    /// <param name="addressModeV">The address mode for V coordinate.</param>
    ISampler CreateSampler(
        SamplerFilter minFilter = SamplerFilter.Linear,
        SamplerFilter magFilter = SamplerFilter.Linear,
        SamplerAddressMode addressModeU = SamplerAddressMode.ClampToEdge,
        SamplerAddressMode addressModeV = SamplerAddressMode.ClampToEdge
    );

    /// <summary>
    /// Copies data between two buffers.
    /// </summary>
    void CopyBuffer(IBuffer source, IBuffer destination, ulong size);

    /// <summary>
    /// Copies texture data from source to destination.
    /// </summary>
    /// <param name="source">The source texture.</param>
    /// <param name="destination">The destination texture.</param>
    void CopyTexture(ITexture2D source, ITexture2D destination);

    /// <summary>
    /// Copies a 2D texture to a specific face of a cube map.
    /// </summary>
    /// <param name="source">The source 2D texture.</param>
    /// <param name="destination">The destination cube map texture.</param>
    /// <param name="faceIndex">The cube face index (0=+X, 1=-X, 2=+Y, 3=-Y, 4=+Z, 5=-Z).</param>
    void CopyTextureToCubeFace(ITexture2D source, ITextureCube destination, int faceIndex);

    /// <summary>
    /// Transfers a single-sample color texture into one cube face, scaling and converting formats when needed.
    /// </summary>
    /// <param name="source">The source texture.</param>
    /// <param name="destination">The destination cube map.</param>
    /// <param name="faceIndex">The face index (0=+X, 1=-X, 2=+Y, 3=-Y, 4=+Z, 5=-Z).</param>
    void BlitTextureToCubeFace(ITexture2D source, ITextureCube destination, int faceIndex)
    {
        if (
            source.Width != destination.Size
            || source.Height != destination.Size
            || source.Format != destination.Format
        )
            throw new NotSupportedException("This backend cannot scale or convert a cube face transfer.");

        CopyTextureToCubeFace(source, destination, faceIndex);
    }

    /// <summary>
    /// Copies a 2D texture to a specific layer of a texture array.
    /// </summary>
    /// <param name="source">The source 2D texture.</param>
    /// <param name="destination">The destination texture array.</param>
    /// <param name="layerIndex">The layer index in the array.</param>
    void CopyTextureToArrayLayer(ITexture2D source, ITextureArray destination, int layerIndex);

    /// <summary>
    /// Copies a 2D texture to a specific face of a cube map in a cube array.
    /// </summary>
    /// <param name="source">The source 2D texture.</param>
    /// <param name="destination">The destination cube map array texture.</param>
    /// <param name="arrayIndex">The array index of the cube map.</param>
    /// <param name="faceIndex">The cube face index (0=+X, 1=-X, 2=+Y, 3=-Y, 4=+Z, 5=-Z).</param>
    void CopyTextureToCubeArrayFace(ITexture2D source, ITextureCubeArray destination, int arrayIndex, int faceIndex);

    void WaitIdle();
}
