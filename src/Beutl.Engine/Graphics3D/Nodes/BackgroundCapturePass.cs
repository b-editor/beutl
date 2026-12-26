using System.Numerics;
using Beutl.Graphics.Backend;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Captures the current scene color into a single-sample texture for refraction, averaging MSAA samples, and makes
/// copies at a quarter and a sixteenth of the size for wide blurs.
/// </summary>
internal sealed class BackgroundCapturePass : GraphicsNode3D
{
    private (IPipeline3D Pipeline, IDescriptorSet Descriptors, bool Multisampled)? _pipeline;
    private ISampler? _sampler;
    private ITexture2D? _boundInput;
    private readonly List<DownsampledLevel> _levels = [];
    private IRenderPass3D? _downsamplePass;
    private ITexture2D? _levelsPosition;

    public BackgroundCapturePass(IGraphicsContext context, IShaderCompiler shaderCompiler)
        : base(context, shaderCompiler) { }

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
            SamplerAddressMode.ClampToEdge
        );
    }

    private void EnsureLevels(ITexture2D positionTexture)
    {
        if (ReferenceEquals(_levelsPosition, positionTexture))
            return;

        DisposeLevels();
        _downsamplePass = Context.CreateRenderPass3D(
            [TextureFormat.RGBA16Float, TextureFormat.R32Float],
            depthFormat: null
        );
        ITexture2D color = OutputTexture!;
        ITexture2D depth = positionTexture;
        for (int i = 0; i < 2; i++)
        {
            var level = new DownsampledLevel();
            _levels.Add(level);
            int width = (color.Width + 3) / 4;
            int height = (color.Height + 3) / 4;
            level.Color = Context.CreateTexture2D(width, height, TextureFormat.RGBA16Float);
            level.NearestDepth = Context.CreateTexture2D(width, height, TextureFormat.R32Float);
            level.Framebuffer = Context.CreateFramebuffer3D(
                _downsamplePass,
                [level.Color, level.NearestDepth],
                depthTexture: null
            );
            (level.Pipeline, level.Descriptors) = CreateTexturePipeline(
                _downsamplePass,
                CaptureVertexShader,
                DownsampleFragmentShader(fromPosition: i == 0, positionTexture.SampleCount > 1),
                PipelineOptions.Fullscreen,
                textureCount: 2
            );
            level.Descriptors.UpdateTexture(0, color, _sampler!);
            level.Descriptors.UpdateTexture(1, depth, _sampler!);
            color = level.Color;
            depth = level.NearestDepth;
        }

        _levelsPosition = positionTexture;
    }

    private (IPipeline3D Pipeline, IDescriptorSet Descriptors) GetOrCreatePipeline(bool multisampled)
    {
        if (_pipeline is { } current && current.Multisampled == multisampled)
            return (current.Pipeline, current.Descriptors);

        DisposePipeline();
        var (pipeline, descriptors) = CreateSingleTexturePipeline(
            CaptureVertexShader,
            multisampled ? MultisampleCaptureFragmentShader : CaptureFragmentShader,
            PipelineOptions.Fullscreen
        );
        _pipeline = (pipeline, descriptors, multisampled);
        return (pipeline, descriptors);
    }

    public void Execute(ITexture2D inputTexture)
    {
        if (Framebuffer == null || RenderPass == null || _sampler == null)
            return;

        (IPipeline3D pipeline, IDescriptorSet descriptors) = GetOrCreatePipeline(inputTexture.SampleCount > 1);
        // A capture recorded earlier in the frame still reads this set, so it is written only for another input.
        if (!ReferenceEquals(inputTexture, _boundInput))
        {
            descriptors.UpdateTexture(0, inputTexture, _sampler);
            _boundInput = inputTexture;
        }

        Draw(RenderPass, Framebuffer, pipeline, descriptors, [default]);
    }

    /// <summary>
    /// Makes smaller copies of the last capture. Each also holds how near the nearest opaque surface in a texel is, as
    /// its color is of no use to glass that lies behind that surface.
    /// </summary>
    /// <returns>The colors at a quarter and a sixteenth of the size, then the depths in the same order.</returns>
    public ITexture2D[] Downsample(ITexture2D positionTexture, in Matrix4x4 viewMatrix)
    {
        EnsureLevels(positionTexture);
        var viewDepth = new Vector4(viewMatrix.M13, viewMatrix.M23, viewMatrix.M33, viewMatrix.M43);
        foreach (DownsampledLevel level in _levels)
        {
            Draw(
                _downsamplePass!,
                level.Framebuffer!,
                level.Pipeline!,
                level.Descriptors!,
                [default, default],
                viewDepth
            );
        }

        return [.. _levels.Select(level => level.Color!), .. _levels.Select(level => level.NearestDepth!)];
    }

    private static void Draw(
        IRenderPass3D renderPass,
        IFramebuffer3D framebuffer,
        IPipeline3D pipeline,
        IDescriptorSet descriptors,
        Span<Color> clearColors,
        Vector4? pushConstants = null
    )
    {
        renderPass.Begin(framebuffer, clearColors);
        try
        {
            renderPass.BindPipeline(pipeline);
            renderPass.BindDescriptorSet(pipeline, descriptors);
            if (pushConstants is { } constants)
                renderPass.SetPushConstants(constants);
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
        DisposeResources([
            _pipeline?.Descriptors,
            _pipeline?.Pipeline,
            _sampler,
            Framebuffer,
            RenderPass,
            OutputTexture,
        ]);
    }

    private void DisposeLevels()
    {
        DisposeResources([.. _levels.SelectMany(level => level.Resources), _downsamplePass]);
        _levels.Clear();
        _downsamplePass = null;
        _levelsPosition = null;
    }

    private void DisposePipeline()
    {
        DisposeResources([_pipeline?.Descriptors, _pipeline?.Pipeline]);
        _pipeline = null;
        _boundInput = null;
    }

    private sealed class DownsampledLevel
    {
        public ITexture2D? Color { get; set; }

        public ITexture2D? NearestDepth { get; set; }

        public IFramebuffer3D? Framebuffer { get; set; }

        public IPipeline3D? Pipeline { get; set; }

        public IDescriptorSet? Descriptors { get; set; }

        public IDisposable?[] Resources => [Descriptors, Pipeline, Framebuffer, Color, NearestDepth];
    }

    private static string DownsampleFragmentShader(bool fromPosition, bool multisampledPosition) => $$"""
        #version 450
        #define FROM_POSITION {{(fromPosition ? 1 : 0)}}
        #define MULTISAMPLED_POSITION {{(multisampledPosition ? 1 : 0)}}

        layout(location = 0) in vec2 fragTexCoord;

        layout(binding = 0) uniform sampler2D inputTexture;
        #if FROM_POSITION && MULTISAMPLED_POSITION
        layout(binding = 1) uniform sampler2DMS opaqueTexture;
        #else
        layout(binding = 1) uniform sampler2D opaqueTexture;
        #endif

        layout(push_constant) uniform PushConstants {
            vec4 viewDepth;
        } pc;

        layout(location = 0) out vec4 outColor;
        layout(location = 1) out float outNearestDepth;

        const float NOTHING = 1e30;

        #if FROM_POSITION
        float positionDepth(vec4 position) {
            return position.a < 0.5 ? NOTHING : -dot(pc.viewDepth, vec4(position.xyz, 1.0));
        }
        #endif

        float nearestDepth(ivec2 pixel) {
        #if FROM_POSITION && MULTISAMPLED_POSITION
            float nearest = NOTHING;
            int count = textureSamples(opaqueTexture);
            for (int i = 0; i < count; i++) {
                nearest = min(nearest, positionDepth(texelFetch(opaqueTexture, pixel, i)));
            }
            return nearest;
        #elif FROM_POSITION
            return positionDepth(texelFetch(opaqueTexture, pixel, 0));
        #else
            return texelFetch(opaqueTexture, pixel, 0).r;
        #endif
        }

        void main() {
            ivec2 last = textureSize(inputTexture, 0) - 1;
            ivec2 origin = ivec2(gl_FragCoord.xy) * 4;
            vec4 sum = vec4(0.0);
            float nearest = NOTHING;
            for (int y = 0; y < 4; y++) {
                for (int x = 0; x < 4; x++) {
                    ivec2 pixel = min(origin + ivec2(x, y), last);
                    sum += texelFetch(inputTexture, pixel, 0);
                    nearest = min(nearest, nearestDepth(pixel));
                }
            }
            outColor = sum / 16.0;
            outNearestDepth = nearest;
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
