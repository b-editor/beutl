using Beutl.Graphics.Backend;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Captures the current scene color into a single-sample texture for refraction, averaging MSAA samples, with copies
/// at a quarter and a sixteenth of the size for wide blurs.
/// </summary>
internal sealed class BackgroundCapturePass : GraphicsNode3D
{
    private (IPipeline3D Pipeline, IDescriptorSet Descriptors, bool Multisampled)? _pipeline;
    private ISampler? _sampler;
    private ITexture2D? _boundInput;
    private readonly List<DownsampledLevel> _levels = [];
    private ITexture2D[] _fullSizeOnly = [];
    private ITexture2D[] _allLevels = [];

    public BackgroundCapturePass(IGraphicsContext context, IShaderCompiler shaderCompiler)
        : base(context, shaderCompiler)
    {
    }

    public ITexture2D? OutputTexture { get; private set; }

    /// <summary>
    /// Gets the captured color at full size, followed by a quarter and a sixteenth of it when the last capture made them.
    /// </summary>
    public ITexture2D[] Levels { get; private set; } = [];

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

        DisposeLevels();
        Framebuffer?.Dispose();
        RenderPass?.Dispose();
        OutputTexture?.Dispose();
        _sampler?.Dispose();
        DisposePipeline();

        OutputTexture = Context.CreateTexture2D(width, height, TextureFormat.RGBA16Float);
        RenderPass = Context.CreateRenderPass3D([TextureFormat.RGBA16Float], depthFormat: null);
        Framebuffer = Context.CreateFramebuffer3D(RenderPass, [OutputTexture], depthTexture: null);
        _sampler = Context.CreateSampler(
            SamplerFilter.Linear,
            SamplerFilter.Linear,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge);

        ITexture2D source = OutputTexture;
        for (int i = 0; i < 2; i++)
        {
            ITexture2D texture = Context.CreateTexture2D(
                (source.Width + 3) / 4, (source.Height + 3) / 4, TextureFormat.RGBA16Float);
            var level = new DownsampledLevel(texture);
            _levels.Add(level);
            level.Framebuffer = Context.CreateFramebuffer3D(RenderPass, [texture], depthTexture: null);
            (level.Pipeline, level.Descriptors) = CreateSingleTexturePipeline(
                CaptureVertexShader, DownsampleFragmentShader, PipelineOptions.Fullscreen);
            level.Descriptors.UpdateTexture(0, source, _sampler);
            source = texture;
        }

        _fullSizeOnly = [OutputTexture];
        _allLevels = [OutputTexture, .. _levels.Select(level => level.Texture)];
    }

    private (IPipeline3D Pipeline, IDescriptorSet Descriptors) GetOrCreatePipeline(bool multisampled)
    {
        if (_pipeline is { } current && current.Multisampled == multisampled)
            return (current.Pipeline, current.Descriptors);

        DisposePipeline();
        var (pipeline, descriptors) = CreateSingleTexturePipeline(
            CaptureVertexShader,
            multisampled ? MultisampleCaptureFragmentShader : CaptureFragmentShader,
            PipelineOptions.Fullscreen);
        _pipeline = (pipeline, descriptors, multisampled);
        return (pipeline, descriptors);
    }

    public void Execute(ITexture2D inputTexture, bool downsample)
    {
        if (Framebuffer == null || RenderPass == null || _sampler == null)
            return;

        (IPipeline3D pipeline, IDescriptorSet descriptors) =
            GetOrCreatePipeline(inputTexture.SampleCount > 1);
        // A capture recorded earlier in the frame still reads this set, so it is written only for another input.
        if (!ReferenceEquals(inputTexture, _boundInput))
        {
            descriptors.UpdateTexture(0, inputTexture, _sampler);
            _boundInput = inputTexture;
        }

        Draw(RenderPass, Framebuffer, pipeline, descriptors);
        Levels = downsample ? _allLevels : _fullSizeOnly;
        if (!downsample)
            return;

        foreach (DownsampledLevel level in _levels)
            Draw(RenderPass, level.Framebuffer!, level.Pipeline!, level.Descriptors!);
    }

    private static void Draw(
        IRenderPass3D renderPass, IFramebuffer3D framebuffer, IPipeline3D pipeline, IDescriptorSet descriptors)
    {
        Span<Color> clearColors = [new Color(0, 0, 0, 0)];
        renderPass.Begin(framebuffer, clearColors);
        try
        {
            renderPass.BindPipeline(pipeline);
            renderPass.BindDescriptorSet(pipeline, descriptors);
            renderPass.Draw(3);
        }
        finally
        {
            renderPass.End();
        }

        framebuffer.PrepareForSampling();
    }

    protected override void OnDispose()
    {
        DisposeLevels();
        DisposeResources([_pipeline?.Descriptors, _pipeline?.Pipeline, _sampler, Framebuffer, RenderPass, OutputTexture]);
    }

    private void DisposeLevels()
    {
        DisposeResources([.. _levels.SelectMany(level => level.Resources)]);
        _levels.Clear();
        Levels = [];
    }

    private void DisposePipeline()
    {
        DisposeResources([_pipeline?.Descriptors, _pipeline?.Pipeline]);
        _pipeline = null;
        _boundInput = null;
    }

    private sealed class DownsampledLevel(ITexture2D texture)
    {
        public ITexture2D Texture { get; } = texture;

        public IFramebuffer3D? Framebuffer { get; set; }

        public IPipeline3D? Pipeline { get; set; }

        public IDescriptorSet? Descriptors { get; set; }

        public IDisposable?[] Resources => [Descriptors, Pipeline, Framebuffer, Texture];
    }

    private const string DownsampleFragmentShader = """
        #version 450

        layout(location = 0) in vec2 fragTexCoord;

        layout(binding = 0) uniform sampler2D inputTexture;

        layout(location = 0) out vec4 outColor;

        void main() {
            ivec2 last = textureSize(inputTexture, 0) - 1;
            ivec2 origin = ivec2(gl_FragCoord.xy) * 4;
            vec4 sum = vec4(0.0);
            for (int y = 0; y < 4; y++) {
                for (int x = 0; x < 4; x++) {
                    sum += texelFetch(inputTexture, min(origin + ivec2(x, y), last), 0);
                }
            }
            outColor = sum / 16.0;
        }
        """;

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
