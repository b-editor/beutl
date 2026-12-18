using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>Computes screen-space ambient occlusion from the G-Buffer position and normal attachments.</summary>
internal sealed class AmbientOcclusionPass : GraphicsNode3D
{
    private readonly ITexture2D _positionTexture;
    private readonly ITexture2D _normalMetallicTexture;

    private IPipeline3D? _occlusionPipeline;
    private IDescriptorSet? _occlusionDescriptors;
    private IPipeline3D? _blurPipeline;
    private IDescriptorSet? _blurDescriptors;
    private ISampler? _sampler;
    private IBuffer? _uniformBuffer;
    private ITexture2D? _occlusionTexture;
    private IFramebuffer3D? _occlusionFramebuffer;

    public AmbientOcclusionPass(
        IGraphicsContext context,
        IShaderCompiler shaderCompiler,
        ITexture2D positionTexture,
        ITexture2D normalMetallicTexture)
        : base(context, shaderCompiler)
    {
        _positionTexture = positionTexture ?? throw new ArgumentNullException(nameof(positionTexture));
        _normalMetallicTexture = normalMetallicTexture ?? throw new ArgumentNullException(nameof(normalMetallicTexture));
    }

    public ITexture2D? OutputTexture { get; private set; }

    protected override void OnInitialize(int width, int height)
    {
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);
        OutputTexture = Context.CreateTexture2D(width, height, TextureFormat.R8Unorm);
        _occlusionTexture = Context.CreateTexture2D(width, height, TextureFormat.R8Unorm);
        RenderPass = Context.CreateRenderPass3D([TextureFormat.R8Unorm], depthFormat: null);
        Framebuffer = Context.CreateFramebuffer3D(RenderPass, [OutputTexture], depthTexture: null);
        _occlusionFramebuffer = Context.CreateFramebuffer3D(RenderPass, [_occlusionTexture], depthTexture: null);
        _sampler = Context.CreateSampler(
            SamplerFilter.Nearest,
            SamplerFilter.Nearest,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge);
        _uniformBuffer = MaterialGpuResources.CreateUniformBuffer<AmbientOcclusionUBO>(Context);

        bool multisampled = _positionTexture.SampleCount > 1;
        (_occlusionPipeline, _occlusionDescriptors) = CreatePassPipeline(
            OcclusionFragmentShader(multisampled),
            [
                new DescriptorBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                new DescriptorBinding(1, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                new DescriptorBinding(2, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment),
            ],
            [
                new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 2),
                new DescriptorPoolSize(DescriptorType.UniformBuffer, 1),
            ]);
        _occlusionDescriptors.UpdateTexture(0, _positionTexture, _sampler);
        _occlusionDescriptors.UpdateTexture(1, _normalMetallicTexture, _sampler);
        _occlusionDescriptors.UpdateBuffer(2, _uniformBuffer);

        (_blurPipeline, _blurDescriptors) = CreatePassPipeline(
            BlurFragmentShader(multisampled),
            [
                new DescriptorBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                new DescriptorBinding(1, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                new DescriptorBinding(2, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                new DescriptorBinding(3, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment),
            ],
            [
                new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 3),
                new DescriptorPoolSize(DescriptorType.UniformBuffer, 1),
            ]);
        _blurDescriptors.UpdateTexture(0, _occlusionTexture, _sampler);
        _blurDescriptors.UpdateTexture(1, _positionTexture, _sampler);
        _blurDescriptors.UpdateTexture(2, _normalMetallicTexture, _sampler);
        _blurDescriptors.UpdateBuffer(3, _uniformBuffer);
    }

    protected override void OnResize(int width, int height)
    {
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);
        BeginReplacingResources();
        OnDispose();
        OnInitialize(width, height);
    }

    private (IPipeline3D Pipeline, IDescriptorSet Descriptors) CreatePassPipeline(
        string fragmentShader,
        DescriptorBinding[] bindings,
        DescriptorPoolSize[] poolSizes)
    {
        byte[] vertexSpirv = ShaderCompiler.CompileToSpirv(VertexShader, ShaderStage.Vertex);
        byte[] fragmentSpirv = ShaderCompiler.CompileToSpirv(fragmentShader, ShaderStage.Fragment);
        IPipeline3D pipeline = Context.CreatePipeline3D(
            RenderPass!,
            vertexSpirv,
            fragmentSpirv,
            bindings,
            VertexInputDescription.Empty,
            PipelineOptions.Fullscreen);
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

    public void Execute(Camera3D.Resource camera, float aspectRatio, float radius)
    {
        if (Framebuffer == null || RenderPass == null || _occlusionFramebuffer == null || _uniformBuffer == null
            || _occlusionPipeline == null || _occlusionDescriptors == null
            || _blurPipeline == null || _blurDescriptors == null)
            return;
        if (!float.IsFinite(radius) || radius <= 0f)
            return;

        var ubo = new AmbientOcclusionUBO
        {
            View = camera.GetViewMatrix(),
            Projection = camera.GetProjectionMatrix(aspectRatio),
            Radius = radius,
        };
        _uniformBuffer.Upload(new ReadOnlySpan<AmbientOcclusionUBO>(ref ubo));

        Span<Color> noClear = [];
        RenderPass.Begin(_occlusionFramebuffer, noClear);
        try
        {
            RenderPass.BindPipeline(_occlusionPipeline);
            RenderPass.BindDescriptorSet(_occlusionPipeline, _occlusionDescriptors);
            RenderPass.Draw(3);
        }
        finally
        {
            RenderPass.End();
        }

        _occlusionFramebuffer.PrepareForSampling();

        RenderPass.Begin(Framebuffer, noClear);
        try
        {
            RenderPass.BindPipeline(_blurPipeline);
            RenderPass.BindDescriptorSet(_blurPipeline, _blurDescriptors);
            RenderPass.Draw(3);
        }
        finally
        {
            RenderPass.End();
        }
    }

    protected override void OnDispose()
    {
        DisposeResources([_occlusionDescriptors, _occlusionPipeline, _blurDescriptors, _blurPipeline,
            _uniformBuffer, _sampler, _occlusionFramebuffer, _occlusionTexture, Framebuffer, RenderPass, OutputTexture]);
        _occlusionDescriptors = null;
        _occlusionPipeline = null;
        _blurDescriptors = null;
        _blurPipeline = null;
        _uniformBuffer = null;
        _sampler = null;
        _occlusionFramebuffer = null;
        _occlusionTexture = null;
        Framebuffer = null;
        RenderPass = null;
        OutputTexture = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AmbientOcclusionUBO
    {
        public Matrix4x4 View;
        public Matrix4x4 Projection;
        public float Radius;
        private float _pad1;
        private float _pad2;
        private float _pad3;
    }

    private const string VertexShader = """
        #version 450

        void main() {
            vec2 positions[3] = vec2[](vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
            gl_Position = vec4(positions[gl_VertexIndex], 0.0, 1.0);
        }
        """;

    private static string OcclusionFragmentShader(bool multisampled) => $$"""
        #version 450
        #define MULTISAMPLED {{(multisampled ? 1 : 0)}}

        #if MULTISAMPLED
        #define GBUFFER_SAMPLER sampler2DMS
        #define TEXTURE_SIZE_2D(tex) textureSize(tex)
        #else
        #define GBUFFER_SAMPLER sampler2D
        #define TEXTURE_SIZE_2D(tex) textureSize(tex, 0)
        #endif

        layout(binding = 0) uniform GBUFFER_SAMPLER gPosition;
        layout(binding = 1) uniform GBUFFER_SAMPLER gNormalMetallic;
        layout(binding = 2) uniform AmbientOcclusionUBO {
            mat4 view;
            mat4 projection;
            float radius;
            float _pad1;
            float _pad2;
            float _pad3;
        } ao;

        layout(location = 0) out vec4 outColor;

        #if MULTISAMPLED
        int findCoveredSample(ivec2 pixel) {
            int count = textureSamples(gPosition);
            if (texelFetch(gPosition, pixel, 0).a >= 0.5) return 0;
            for (int i = 1; i < count; i++) {
                if (texelFetch(gPosition, pixel, i).a >= 0.5) return i;
            }
            return -1;
        }

        vec4 readPosition(ivec2 pixel, out int sampleIndex) {
            sampleIndex = findCoveredSample(pixel);
            return sampleIndex < 0 ? vec4(0.0) : texelFetch(gPosition, pixel, sampleIndex);
        }

        vec4 readNormal(ivec2 pixel, int sampleIndex) {
            return sampleIndex < 0 ? vec4(0.0) : texelFetch(gNormalMetallic, pixel, sampleIndex);
        }
        #else
        vec4 readPosition(ivec2 pixel, out int sampleIndex) {
            sampleIndex = 0;
            return texelFetch(gPosition, pixel, 0);
        }

        vec4 readNormal(ivec2 pixel, int sampleIndex) {
            return texelFetch(gNormalMetallic, pixel, 0);
        }
        #endif

        void main() {
            ivec2 pixel = ivec2(gl_FragCoord.xy);
            int centerSample;
            vec4 positionSample = readPosition(pixel, centerSample);
            if (positionSample.a < 0.5) {
                outColor = vec4(1.0, 0.0, 0.0, 1.0);
                return;
            }

            vec3 p = positionSample.rgb;
            vec3 N = normalize(readNormal(pixel, centerSample).rgb * 2.0 - 1.0);
            ivec2 size = TEXTURE_SIZE_2D(gPosition);
            vec2 sizeF = vec2(size);
            vec4 viewP = ao.view * vec4(p, 1.0);
            float shadedDepth = -viewP.z;

            vec3 up = abs(N.z) < 0.999 ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
            vec3 tangent = normalize(cross(up, N));
            vec3 bitangent = cross(N, tangent);

            float radius = ao.radius;
            vec4 clipCenter = ao.projection * viewP;
            if (clipCenter.w > 1e-5) {
                float probeRadius = min(radius, max(shadedDepth * 0.5, 1e-3));
                vec4 clipT = ao.projection * (viewP + ao.view * vec4(tangent * probeRadius, 0.0));
                vec4 clipU = ao.projection * (viewP + ao.view * vec4(bitangent * probeRadius, 0.0));
                if (clipT.w > 1e-5 && clipU.w > 1e-5) {
                    vec2 ndcCenter = clipCenter.xy / clipCenter.w;
                    vec2 offsetT = (clipT.xy / clipT.w - ndcCenter) * 0.5 * sizeF;
                    vec2 offsetU = (clipU.xy / clipU.w - ndcCenter) * 0.5 * sizeF;
                    float projectedRadius = max(length(offsetT), length(offsetU)) * (radius / probeRadius);
                    float limit = 0.5 * length(sizeF);
                    if (projectedRadius > limit && projectedRadius > 0.0) {
                        radius *= limit / projectedRadius;
                    }
                }
            }

            float bias = max(0.025 * radius,
                0.002 * max(max(abs(p.x), abs(p.y)), max(abs(p.z), length(viewP))));
            float rotation = fract(float((pixel.x & 3) + (pixel.y & 3) * 4) * 0.61803398875) * 6.28318530718;
            float c = cos(rotation);
            float s = sin(rotation);
            vec3 T = tangent * c + bitangent * s;
            vec3 B = -tangent * s + bitangent * c;

            float occluded = 0.0;
            for (int i = 0; i < 16; i++) {
                float fi = float(i);
                float t = (fi + 0.5) / 16.0;
                float radial = sqrt(t);
                float theta = fi * 2.399963229728653 + rotation;
                float lengthFactor = mix(0.05, 1.0, fract((fi + 0.5) * 0.754877666 + 0.3));
                vec3 local = vec3(cos(theta) * radial, sin(theta) * radial, sqrt(max(1.0 - t, 0.0)));
                vec3 direction = normalize(T * local.x + B * local.y + N * local.z);
                vec3 samplePos = p + direction * (radius * lengthFactor);
                vec4 sampleView = ao.view * vec4(samplePos, 1.0);
                vec4 clip = ao.projection * sampleView;
                if (clip.w <= 0.0) continue;

                vec2 uv = clip.xy / clip.w * 0.5 + 0.5;
                if (uv.x < 0.0 || uv.x >= 1.0 || uv.y < 0.0 || uv.y >= 1.0) continue;

                ivec2 samplePixel = clamp(ivec2(floor(uv * sizeF)), ivec2(0), size - 1);
                int occluderSample;
                vec4 occluder = readPosition(samplePixel, occluderSample);
                if (occluder.a < 0.5) continue;

                float sampleDepth = -sampleView.z;
                float occluderDepth = -(ao.view * vec4(occluder.rgb, 1.0)).z;
                if (occluderDepth >= sampleDepth - bias) continue;

                float weight = 1.0 - smoothstep(0.0, radius, abs(shadedDepth - occluderDepth));
                occluded += weight;
            }

            float aoValue = 1.0 - occluded / 16.0;
            outColor = vec4(aoValue, 0.0, 0.0, 1.0);
        }
        """;

    private static string BlurFragmentShader(bool multisampled) => $$"""
        #version 450
        #define MULTISAMPLED {{(multisampled ? 1 : 0)}}

        #if MULTISAMPLED
        #define GBUFFER_SAMPLER sampler2DMS
        #define TEXTURE_SIZE_2D(tex) textureSize(tex)
        #else
        #define GBUFFER_SAMPLER sampler2D
        #define TEXTURE_SIZE_2D(tex) textureSize(tex, 0)
        #endif

        layout(binding = 0) uniform sampler2D occlusionTexture;
        layout(binding = 1) uniform GBUFFER_SAMPLER gPosition;
        layout(binding = 2) uniform GBUFFER_SAMPLER gNormalMetallic;
        layout(binding = 3) uniform AmbientOcclusionUBO {
            mat4 view;
            mat4 projection;
            float radius;
            float _pad1;
            float _pad2;
            float _pad3;
        } ao;

        layout(location = 0) out vec4 outColor;

        #if MULTISAMPLED
        int findCoveredSample(ivec2 pixel) {
            int count = textureSamples(gPosition);
            if (texelFetch(gPosition, pixel, 0).a >= 0.5) return 0;
            for (int i = 1; i < count; i++) {
                if (texelFetch(gPosition, pixel, i).a >= 0.5) return i;
            }
            return -1;
        }

        vec4 readPosition(ivec2 pixel, out int sampleIndex) {
            sampleIndex = findCoveredSample(pixel);
            return sampleIndex < 0 ? vec4(0.0) : texelFetch(gPosition, pixel, sampleIndex);
        }

        vec4 readNormal(ivec2 pixel, int sampleIndex) {
            return sampleIndex < 0 ? vec4(0.0) : texelFetch(gNormalMetallic, pixel, sampleIndex);
        }
        #else
        vec4 readPosition(ivec2 pixel, out int sampleIndex) {
            sampleIndex = 0;
            return texelFetch(gPosition, pixel, 0);
        }

        vec4 readNormal(ivec2 pixel, int sampleIndex) {
            return texelFetch(gNormalMetallic, pixel, 0);
        }
        #endif

        void main() {
            ivec2 pixel = ivec2(gl_FragCoord.xy);
            ivec2 size = TEXTURE_SIZE_2D(gPosition);
            int centerSample;
            vec4 centerPos = readPosition(pixel, centerSample);
            if (centerPos.a < 0.5) {
                outColor = vec4(1.0, 0.0, 0.0, 1.0);
                return;
            }

            vec3 centerNormal = normalize(readNormal(pixel, centerSample).rgb * 2.0 - 1.0);
            float centerDepth = -(ao.view * vec4(centerPos.rgb, 1.0)).z;
            float radius = max(ao.radius, 1e-4);
            float sum = 0.0;
            float weightSum = 0.0;

            for (int y = -2; y <= 1; y++) {
                for (int x = -2; x <= 1; x++) {
                    ivec2 neighbor = pixel + ivec2(x, y);
                    if (neighbor.x < 0 || neighbor.y < 0 || neighbor.x >= size.x || neighbor.y >= size.y) continue;

                    int neighborSample;
                    vec4 neighborPos = readPosition(neighbor, neighborSample);
                    if (neighborPos.a < 0.5) continue;

                    float neighborDepth = -(ao.view * vec4(neighborPos.rgb, 1.0)).z;
                    if (abs(neighborDepth - centerDepth) > radius) continue;

                    vec3 neighborNormal = normalize(readNormal(neighbor, neighborSample).rgb * 2.0 - 1.0);
                    if (dot(centerNormal, neighborNormal) < 0.9) continue;

                    sum += texelFetch(occlusionTexture, neighbor, 0).r;
                    weightSum += 1.0;
                }
            }

            float value = weightSum > 0.0 ? sum / weightSum : 1.0;
            outColor = vec4(value, 0.0, 0.0, 1.0);
        }
        """;
}
