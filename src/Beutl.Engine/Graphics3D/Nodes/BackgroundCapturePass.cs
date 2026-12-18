using Beutl.Graphics.Backend;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Captures the current scene color into a single-sample texture for refraction, averaging MSAA samples.
/// </summary>
internal sealed class BackgroundCapturePass : GraphicsNode3D
{
    private (IPipeline3D Pipeline, IDescriptorSet Descriptors, bool Multisampled)? _pipeline;
    private ISampler? _sampler;

    public BackgroundCapturePass(IGraphicsContext context, IShaderCompiler shaderCompiler)
        : base(context, shaderCompiler)
    {
    }

    public ITexture2D? OutputTexture { get; private set; }

    protected override void OnInitialize(int width, int height)
    {
        CreateResources(width, height);
    }

    protected override void OnResize(int width, int height)
    {
        CreateResources(width, height);
    }

    private void CreateResources(int width, int height)
    {
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);
        BeginReplacingResources();

        Framebuffer?.Dispose();
        RenderPass?.Dispose();
        OutputTexture?.Dispose();
        DisposePipeline();

        OutputTexture = Context.CreateTexture2D(width, height, TextureFormat.RGBA16Float);
        RenderPass = Context.CreateRenderPass3D([TextureFormat.RGBA16Float], depthFormat: null);
        Framebuffer = Context.CreateFramebuffer3D(RenderPass, [OutputTexture], depthTexture: null);
        _sampler = Context.CreateSampler(
            SamplerFilter.Linear,
            SamplerFilter.Linear,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge);
    }

    private (IPipeline3D Pipeline, IDescriptorSet Descriptors) GetOrCreatePipeline(bool multisampled)
    {
        if (_pipeline is { } current && current.Multisampled == multisampled)
            return (current.Pipeline, current.Descriptors);

        DisposeResources([_pipeline?.Descriptors, _pipeline?.Pipeline]);
        _pipeline = null;
        var (pipeline, descriptors) = CreateSingleTexturePipeline(
            CaptureVertexShader,
            multisampled ? MultisampleCaptureFragmentShader : CaptureFragmentShader,
            PipelineOptions.Fullscreen);
        _pipeline = (pipeline, descriptors, multisampled);
        return (pipeline, descriptors);
    }

    public void Execute(ITexture2D inputTexture)
    {
        if (Framebuffer == null || RenderPass == null || _sampler == null)
            return;

        (IPipeline3D pipeline, IDescriptorSet descriptors) =
            GetOrCreatePipeline(inputTexture.SampleCount > 1);
        descriptors.UpdateTexture(0, inputTexture, _sampler);

        Span<Color> clearColors = [new Color(0, 0, 0, 0)];
        using (UsePass(clearColors))
        {
            RenderPass.BindPipeline(pipeline);
            RenderPass.BindDescriptorSet(pipeline, descriptors);
            RenderPass.Draw(3);
        }
    }

    protected override void OnDispose()
    {
        DisposeResources([_pipeline?.Descriptors, _pipeline?.Pipeline, _sampler, Framebuffer, RenderPass, OutputTexture]);
    }

    private void DisposePipeline()
    {
        DisposeResources([_pipeline?.Descriptors, _pipeline?.Pipeline]);
        _pipeline = null;
    }

    private static string CaptureVertexShader => """
        #version 450

        layout(location = 0) out vec2 fragTexCoord;

        void main() {
            vec2 positions[3] = vec2[](
                vec2(-1.0, -1.0),
                vec2(3.0, -1.0),
                vec2(-1.0, 3.0)
            );

            vec2 texCoords[3] = vec2[](
                vec2(0.0, 0.0),
                vec2(2.0, 0.0),
                vec2(0.0, 2.0)
            );

            gl_Position = vec4(positions[gl_VertexIndex], 0.0, 1.0);
            fragTexCoord = texCoords[gl_VertexIndex];
        }
        """;

    private static string CaptureFragmentShader => """
        #version 450

        layout(location = 0) in vec2 fragTexCoord;

        layout(binding = 0) uniform sampler2D inputTexture;

        layout(location = 0) out vec4 outColor;

        void main() {
            outColor = texture(inputTexture, fragTexCoord);
        }
        """;

    private const string MultisampleCaptureFragmentShader = """
        #version 450

        layout(location = 0) in vec2 fragTexCoord;

        layout(binding = 0) uniform sampler2DMS inputTexture;

        layout(location = 0) out vec4 outColor;

        void main() {
            ivec2 size = textureSize(inputTexture);
            ivec2 pixel = clamp(ivec2(fragTexCoord * vec2(size)), ivec2(0), size - 1);
            int count = textureSamples(inputTexture);
            vec4 sum = vec4(0.0);
            for (int i = 0; i < count; i++) {
                sum += texelFetch(inputTexture, pixel, i);
            }
            outColor = sum / float(count);
        }
        """;
}
