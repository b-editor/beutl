using Beutl.Graphics.Backend;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Abstract base class for render pass nodes.
/// Provides common functionality for geometry, lighting, shadow, and post-process passes.
/// </summary>
public abstract class GraphicsNode3D : RenderNode3D
{
    protected GraphicsNode3D(IGraphicsContext context, IShaderCompiler shaderCompiler)
        : base(context)
    {
        ShaderCompiler = shaderCompiler ?? throw new ArgumentNullException(nameof(shaderCompiler));
    }

    protected IShaderCompiler ShaderCompiler { get; }

    /// <summary>
    /// Gets the render pass for this node.
    /// </summary>
    public IRenderPass3D? RenderPass { get; protected set; }

    /// <summary>
    /// Gets the framebuffer for this node.
    /// </summary>
    public IFramebuffer3D? Framebuffer { get; protected set; }

    private protected ITexture2D CreateAttachment(int width, int height, TextureFormat format, int sampleCount) =>
        sampleCount > 1
            ? Context.CreateTexture2D(width, height, format, sampleCount)
            : Context.CreateTexture2D(width, height, format);

    private protected IRenderPass3D CreateAttachmentPass(
        IReadOnlyList<TextureFormat> colorFormats,
        TextureFormat? depthFormat,
        int sampleCount,
        AttachmentLoadOp colorLoadOp = AttachmentLoadOp.Clear,
        AttachmentLoadOp depthLoadOp = AttachmentLoadOp.Clear
    ) =>
        sampleCount > 1
            ? Context.CreateRenderPass3D(colorFormats, depthFormat, colorLoadOp, depthLoadOp, sampleCount)
            : Context.CreateRenderPass3D(colorFormats, depthFormat, colorLoadOp, depthLoadOp);

    // A vertex-input-free pipeline on RenderPass that samples one texture at binding 0, with its descriptor set.
    private protected (IPipeline3D Pipeline, IDescriptorSet Descriptors) CreateSingleTexturePipeline(
        string vertexShader,
        string fragmentShader,
        PipelineOptions options
    ) => CreateTexturePipeline(RenderPass!, vertexShader, fragmentShader, options, textureCount: 1);

    // The same for another render pass and for textures at bindings 0 to textureCount - 1.
    private protected (IPipeline3D Pipeline, IDescriptorSet Descriptors) CreateTexturePipeline(
        IRenderPass3D renderPass,
        string vertexShader,
        string fragmentShader,
        PipelineOptions options,
        uint textureCount
    )
    {
        var vertexSpirv = ShaderCompiler.CompileToSpirv(vertexShader, ShaderStage.Vertex);
        var fragmentSpirv = ShaderCompiler.CompileToSpirv(fragmentShader, ShaderStage.Fragment);

        var descriptorBindings = new DescriptorBinding[textureCount];
        for (uint i = 0; i < textureCount; i++)
            descriptorBindings[i] = new(i, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment);

        IPipeline3D pipeline = Context.CreatePipeline3D(
            renderPass,
            vertexSpirv,
            fragmentSpirv,
            descriptorBindings,
            VertexInputDescription.Empty,
            options
        );

        var poolSizes = new DescriptorPoolSize[] { new(DescriptorType.CombinedImageSampler, textureCount) };

        try
        {
            return (pipeline, Context.CreateDescriptorSet(pipeline, poolSizes));
        }
        catch
        {
            pipeline.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Begins the render pass with the specified clear colors.
    /// </summary>
    protected void BeginPass(Span<Color> clearColors, float clearDepth = 1.0f)
    {
        RenderPass?.Begin(Framebuffer!, clearColors, clearDepth);
    }

    /// <summary>
    /// Ends the render pass.
    /// </summary>
    protected void EndPass()
    {
        RenderPass?.End();
    }

    /// <summary>
    /// Begins the render pass and returns a scope that ends it on every path out of the body.
    /// </summary>
    /// <remarks>
    /// The pass records into the context-wide batch and holds a render-pass scope on it, so a body that
    /// throws would otherwise leave the batch with an unterminated render pass and divert every later
    /// transfer in the process to its own submission.
    /// </remarks>
    protected PassScope UsePass(scoped Span<Color> clearColors, float clearDepth = 1.0f)
    {
        BeginPass(clearColors, clearDepth);
        return new PassScope(this);
    }

    /// <summary>Ends the render pass begun by <see cref="UsePass"/>.</summary>
    protected readonly ref struct PassScope(GraphicsNode3D owner)
    {
        public void Dispose() => owner.EndPass();
    }

    /// <summary>
    /// Prepares the framebuffer for sampling by other passes.
    /// </summary>
    public void PrepareForSampling()
    {
        Framebuffer?.PrepareForSampling();
    }
}
