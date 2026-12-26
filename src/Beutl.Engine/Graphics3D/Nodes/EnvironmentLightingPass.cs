using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Captures the skybox into a world-space cube map, then derives diffuse irradiance and
/// roughness-prefiltered reflection maps for image-based lighting.
/// </summary>
internal sealed class EnvironmentLightingPass : GraphicsNode3D
{
    internal const int CaptureSize = 128;
    internal const int PrefilteredSize = 128;
    internal const int RoughnessLevels = 6;
    internal const int IrradianceSize = 16;

    // Wide filters add up every texel of a box-filtered copy this small, so a bright sun cannot break up into
    // streaks between random samples.
    private const int ReducedSize = 32;

    // From here on the GGX lobe spans several texels of the reduced copy.
    private const float WideRoughness = 0.3f;

    private const int FaceCount = 6;

    private readonly IRenderPass3D _captureRenderPass;

    private ITexture2D[]? _captureFaces;
    private IFramebuffer3D[]? _captureFramebuffers;
    private ITextureCube? _captureCube;

    private ITexture2D[]? _reducedFaces;
    private IFramebuffer3D[]? _reducedFramebuffers;
    private ITextureCube? _reducedCube;
    private IPipeline3D? _reducePipeline;
    private IDescriptorSet? _reduceDescriptors;

    private ITextureCube? _wideCube;

    private ITexture2D[]? _irradianceFaces;
    private IFramebuffer3D[]? _irradianceFramebuffers;
    private ITextureCube? _irradianceCube;

    private ITexture2D[]? _prefilterFaces;
    private IFramebuffer3D[]? _prefilterFramebuffers;
    private ITextureCubeArray? _prefilteredCubeArray;

    private ISampler? _sampler;
    private IPipeline3D? _wideFilterPipeline;
    private IDescriptorSet? _wideFilterDescriptors;
    private IPipeline3D? _prefilterPipeline;
    private IDescriptorSet? _prefilterDescriptors;
    private IDescriptorSet? _enlargeDescriptors;

    private Skybox3D.Resource? _lastSkybox;
    private int _lastVersion;
    private TextureInput[] _lastInputs = [];
    private bool _hasKey;
    private bool _hasEnvironment;

    public EnvironmentLightingPass(
        IGraphicsContext context,
        IShaderCompiler shaderCompiler,
        IRenderPass3D captureRenderPass
    )
        : base(context, shaderCompiler)
    {
        _captureRenderPass = captureRenderPass ?? throw new ArgumentNullException(nameof(captureRenderPass));
    }

    /// <summary>Gets how many times the environment has been captured, for tests.</summary>
    internal int CaptureCount { get; private set; }

    protected override void OnInitialize(int width, int height)
    {
        DeviceExtentLimits.ThrowIfCannotAttachCubeFaces(Context, Math.Max(CaptureSize, PrefilteredSize));
        DeviceExtentLimits.ThrowIfCannotAttach(Context, PrefilteredSize, PrefilteredSize);

        try
        {
            RenderPass = Context.CreateRenderPass3D([TextureFormat.RGBA16Float], depthFormat: null);

            CreateFaces(_captureRenderPass, CaptureSize, out _captureFaces, out _captureFramebuffers);
            _captureCube = Context.CreateTextureCube(CaptureSize, TextureFormat.RGBA16Float);

            CreateFaces(RenderPass, ReducedSize, out _reducedFaces, out _reducedFramebuffers);
            _reducedCube = Context.CreateTextureCube(ReducedSize, TextureFormat.RGBA16Float);
            _wideCube = Context.CreateTextureCube(ReducedSize, TextureFormat.RGBA16Float);

            CreateFaces(RenderPass, IrradianceSize, out _irradianceFaces, out _irradianceFramebuffers);
            _irradianceCube = Context.CreateTextureCube(IrradianceSize, TextureFormat.RGBA16Float);

            CreateFaces(RenderPass, PrefilteredSize, out _prefilterFaces, out _prefilterFramebuffers);
            _prefilteredCubeArray = Context.CreateTextureCubeArray(
                PrefilteredSize,
                RoughnessLevels,
                TextureFormat.RGBA16Float
            );

            _sampler = MaterialGpuResources.CreateLinearClampSampler(Context);

            byte[] vertexSpirv = ShaderCompiler.CompileToSpirv(FullscreenVertexShader, ShaderStage.Vertex);
            _reducePipeline = CreateFilterPipeline(vertexSpirv, ReduceFragmentShader);
            _wideFilterPipeline = CreateFilterPipeline(vertexSpirv, WideFilterFragmentShader);
            _prefilterPipeline = CreateFilterPipeline(vertexSpirv, PrefilterFragmentShader);
            _reduceDescriptors = CreateFilterDescriptors(_reducePipeline, _captureCube);
            _wideFilterDescriptors = CreateFilterDescriptors(_wideFilterPipeline, _reducedCube);
            _prefilterDescriptors = CreateFilterDescriptors(_prefilterPipeline, _captureCube);
            _enlargeDescriptors = CreateFilterDescriptors(_prefilterPipeline, _wideCube);
        }
        catch
        {
            DisposeAll();
            throw;
        }
    }

    protected override void OnResize(int width, int height) { }

    // The arrays are assigned before they are filled, so that a failure halfway still disposes what was made.
    private void CreateFaces(
        IRenderPass3D renderPass,
        int size,
        out ITexture2D[] faces,
        out IFramebuffer3D[] framebuffers
    )
    {
        faces = new ITexture2D[FaceCount];
        framebuffers = new IFramebuffer3D[FaceCount];
        for (int face = 0; face < FaceCount; face++)
        {
            faces[face] = Context.CreateTexture2D(size, size, TextureFormat.RGBA16Float);
            framebuffers[face] = Context.CreateFramebuffer3D(renderPass, [faces[face]], depthTexture: null);
        }
    }

    private IPipeline3D CreateFilterPipeline(byte[] vertexSpirv, string fragmentShader) =>
        Context.CreatePipeline3D(
            RenderPass!,
            vertexSpirv,
            ShaderCompiler.CompileToSpirv(fragmentShader, ShaderStage.Fragment),
            [new DescriptorBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)],
            VertexInputDescription.Empty,
            PipelineOptions.Fullscreen
        );

    private IDescriptorSet CreateFilterDescriptors(IPipeline3D pipeline, ITextureCube source)
    {
        IDescriptorSet descriptors = Context.CreateDescriptorSet(
            pipeline,
            [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1)]
        );
        descriptors.UpdateTextureCube(0, source, _sampler!);
        return descriptors;
    }

    /// <summary>
    /// Updates the captured environment when the skybox changed and returns the lighting maps,
    /// or null when the skybox has no content to capture.
    /// </summary>
    public (ITextureCubeArray Prefiltered, ITextureCube Irradiance)? Update(
        Skybox3D.Resource skybox,
        float surfaceDensity
    )
    {
        if (_captureCube is null || _irradianceCube is null || _prefilteredCubeArray is null)
            return null;

        TextureInput[] inputs = GetInputs(skybox, surfaceDensity);
        bool unchanged =
            _hasKey
            && ReferenceEquals(_lastSkybox, skybox)
            && _lastVersion == skybox.CaptureVersion
            && _lastInputs.AsSpan().SequenceEqual(inputs);
        if (unchanged)
            return _hasEnvironment ? (_prefilteredCubeArray, _irradianceCube) : null;

        _hasKey = true;
        _lastSkybox = skybox;
        _lastVersion = skybox.CaptureVersion;
        _lastInputs = inputs;

        if (!Capture(skybox, surfaceDensity))
        {
            _hasEnvironment = false;
            return null;
        }

        CaptureCount++;
        RenderReduced();
        RenderIrradiance();
        RenderPrefiltered();
        _hasEnvironment = true;
        return (_prefilteredCubeArray, _irradianceCube);
    }

    private TextureInput[] GetInputs(Skybox3D.Resource skybox, float surfaceDensity) =>
        [
            .. skybox
                .EnumerateTextureSources()
                .Select(source =>
                {
                    NestedRenderTargetBinding? binding = null;
                    if (source is IRecordedTextureSource recorded)
                        NestedRenderTargetBindingScope.TryGet(recorded, out binding);

                    return new TextureInput(
                        source,
                        source.Version,
                        source.GetTexture(Context, surfaceDensity),
                        binding
                    );
                }),
        ];

    private bool Capture(Skybox3D.Resource skybox, float surfaceDensity)
    {
        ITexture2D[] faces = _captureFaces!;
        IFramebuffer3D[] framebuffers = _captureFramebuffers!;
        Matrix4x4 skyRotation = skybox.GetWorldToEnvironmentRotation();

        for (int face = 0; face < FaceCount; face++)
        {
            Matrix4x4 clipToSky = GetFaceMatrix(face) * skyRotation;
            var draw = skybox.PrepareDraw(Context, ShaderCompiler, _captureRenderPass, clipToSky, surfaceDensity);
            if (draw is not { } prepared)
                return false;

            Span<Color> clearColors = [];
            _captureRenderPass.Begin(framebuffers[face], clearColors);
            try
            {
                _captureRenderPass.BindPipeline(prepared.Pipeline);
                _captureRenderPass.BindDescriptorSet(prepared.Pipeline, prepared.Descriptors);
                _captureRenderPass.Draw(3);
            }
            finally
            {
                _captureRenderPass.End();
            }
        }

        for (int face = 0; face < FaceCount; face++)
            Context.CopyTextureToCubeFace(faces[face], _captureCube!, face);

        return true;
    }

    private void RenderReduced() =>
        RenderCube(_reducedFramebuffers!, _reducedFaces!, _reducePipeline!, _reduceDescriptors!, 0f, _reducedCube!);

    private void RenderIrradiance() =>
        RenderCube(
            _irradianceFramebuffers!,
            _irradianceFaces!,
            _wideFilterPipeline!,
            _wideFilterDescriptors!,
            0f,
            _irradianceCube!
        );

    private void RenderPrefiltered()
    {
        for (int level = 0; level < RoughnessLevels; level++)
        {
            float roughness = (float)level / (RoughnessLevels - 1);
            bool wide = roughness > WideRoughness;
            if (wide)
            {
                // A wide lobe has no detail to lose, so filter it at the reduced size and enlarge the result.
                RenderCube(
                    _reducedFramebuffers!,
                    _reducedFaces!,
                    _wideFilterPipeline!,
                    _wideFilterDescriptors!,
                    roughness,
                    _wideCube!
                );
            }

            for (int face = 0; face < FaceCount; face++)
            {
                RenderFace(
                    _prefilterFramebuffers![face],
                    _prefilterPipeline!,
                    wide ? _enlargeDescriptors! : _prefilterDescriptors!,
                    face,
                    wide ? 0f : roughness
                );
                Context.CopyTextureToCubeArrayFace(_prefilterFaces![face], _prefilteredCubeArray!, level, face);
            }
        }
    }

    private void RenderCube(
        IFramebuffer3D[] framebuffers,
        ITexture2D[] faces,
        IPipeline3D pipeline,
        IDescriptorSet descriptors,
        float roughness,
        ITextureCube destination
    )
    {
        for (int face = 0; face < FaceCount; face++)
        {
            RenderFace(framebuffers[face], pipeline, descriptors, face, roughness);
            Context.CopyTextureToCubeFace(faces[face], destination, face);
        }
    }

    private void RenderFace(
        IFramebuffer3D framebuffer,
        IPipeline3D pipeline,
        IDescriptorSet descriptors,
        int face,
        float roughness
    )
    {
        Span<Color> clearColors = [];
        RenderPass!.Begin(framebuffer, clearColors);
        try
        {
            RenderPass.BindPipeline(pipeline);
            RenderPass.BindDescriptorSet(pipeline, descriptors);
            RenderPass.SetPushConstants(
                new FilterPushConstants { FaceMatrix = GetFaceMatrix(face), Roughness = roughness }
            );
            RenderPass.Draw(3);
        }
        finally
        {
            RenderPass.End();
        }
    }

    /// <summary>
    /// Gets the matrix mapping face coordinates (s right, t down) to world directions for a cube face.
    /// </summary>
    internal static Matrix4x4 GetFaceMatrix(int faceIndex)
    {
        // csharpier-ignore
        return faceIndex switch
        {
            // Row 1 is the derivative by s, row 2 by t, row 3 the constant part and row 4 is zero,
            // so (s, t, 1, 1) * M is the homogeneous direction.
            0 => new Matrix4x4(
                0, 0, -1, 0,
                0, -1, 0, 0,
                1, 0, 0, 0,
                0, 0, 0, 0),
            1 => new Matrix4x4(
                0, 0, 1, 0,
                0, -1, 0, 0,
                -1, 0, 0, 0,
                0, 0, 0, 0),
            2 => new Matrix4x4(
                1, 0, 0, 0,
                0, 0, 1, 0,
                0, 1, 0, 0,
                0, 0, 0, 0),
            3 => new Matrix4x4(
                1, 0, 0, 0,
                0, 0, -1, 0,
                0, -1, 0, 0,
                0, 0, 0, 0),
            4 => new Matrix4x4(
                1, 0, 0, 0,
                0, -1, 0, 0,
                0, 0, 1, 0,
                0, 0, 0, 0),
            5 => new Matrix4x4(
                -1, 0, 0, 0,
                0, -1, 0, 0,
                0, 0, -1, 0,
                0, 0, 0, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(faceIndex)),
        };
    }

    protected override void OnDispose() => DisposeAll();

    private void DisposeAll()
    {
        IDisposable?[] resources =
        [
            .. _captureFramebuffers ?? [],
            .. _reducedFramebuffers ?? [],
            .. _irradianceFramebuffers ?? [],
            .. _prefilterFramebuffers ?? [],
            _reduceDescriptors,
            _wideFilterDescriptors,
            _prefilterDescriptors,
            _enlargeDescriptors,
            _reducePipeline,
            _wideFilterPipeline,
            _prefilterPipeline,
            _sampler,
            _prefilteredCubeArray,
            _irradianceCube,
            _wideCube,
            _reducedCube,
            _captureCube,
            .. _captureFaces ?? [],
            .. _reducedFaces ?? [],
            .. _irradianceFaces ?? [],
            .. _prefilterFaces ?? [],
            RenderPass,
        ];
        _captureFramebuffers = _reducedFramebuffers = _irradianceFramebuffers = _prefilterFramebuffers = null;
        _reduceDescriptors = _wideFilterDescriptors = _prefilterDescriptors = _enlargeDescriptors = null;
        _reducePipeline = _wideFilterPipeline = _prefilterPipeline = null;
        _sampler = null;
        _prefilteredCubeArray = null;
        _irradianceCube = _wideCube = _reducedCube = _captureCube = null;
        _captureFaces = _reducedFaces = _irradianceFaces = _prefilterFaces = null;
        RenderPass = null;
        DisposeResources(resources);
    }

    // A recorded drawable can reuse the same pooled texture with new pixels in the next nested request.
    private readonly record struct TextureInput(
        TextureSource.Resource Source,
        int Version,
        ITexture2D? Texture,
        NestedRenderTargetBinding? Binding
    );

    [StructLayout(LayoutKind.Sequential)]
    private struct FilterPushConstants
    {
        public Matrix4x4 FaceMatrix;
        public float Roughness;
        private float _pad1;
        private float _pad2;
        private float _pad3;
    }

    private const string FullscreenVertexShader = """
        #version 450
        layout(location = 0) out vec2 ndc;

        void main() {
            vec2 positions[3] = vec2[](vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
            ndc = positions[gl_VertexIndex];
            gl_Position = vec4(ndc, 0.0, 1.0);
        }
        """;

    private static string ReduceFragmentShader => $$"""
        #version 450
        layout(location = 0) in vec2 ndc;
        layout(location = 0) out vec4 outColor;

        layout(binding = 0) uniform samplerCube capturedEnvironment;

        layout(push_constant) uniform PushConstants {
            mat4 faceMatrix;
            float roughness;
            float pad1;
            float pad2;
            float pad3;
        } pc;

        vec4 tap(float x, float y) {
            return textureLod(capturedEnvironment, (pc.faceMatrix * vec4(ndc + vec2(x, y), 1.0, 1.0)).xyz, 0.0);
        }

        void main() {
            // Each tap sits on a corner between four source texels, so four taps average the 4x4 block.
            const float d = 2.0 / {{CaptureSize}}.0;
            outColor = 0.25 * (tap(-d, -d) + tap(d, -d) + tap(-d, d) + tap(d, d));
        }
        """;

    // Diffuse light (roughness 0) and reflections off rough surfaces, which differ only in the weight of a direction.
    private static string WideFilterFragmentShader => $$"""
        #version 450
        layout(location = 0) in vec2 ndc;
        layout(location = 0) out vec4 outColor;

        layout(binding = 0) uniform samplerCube capturedEnvironment;

        layout(push_constant) uniform PushConstants {
            mat4 faceMatrix;
            float roughness;
            float pad1;
            float pad2;
            float pad3;
        } pc;

        vec3 faceDirection(int face, float s, float t) {
            if (face == 0) return vec3(1.0, -t, -s);
            if (face == 1) return vec3(-1.0, -t, s);
            if (face == 2) return vec3(s, 1.0, t);
            if (face == 3) return vec3(s, -1.0, -t);
            if (face == 4) return vec3(s, -t, 1.0);
            return vec3(-s, -t, -1.0);
        }

        void main() {
            const int GRID = {{ReducedSize / 2}};
            const float STEP = 2.0 / float(GRID);

            vec3 N = normalize((pc.faceMatrix * vec4(ndc, 1.0, 1.0)).xyz);
            vec4 sum = vec4(0.0);
            float weightSum = 0.0;

            for (int face = 0; face < 6; face++) {
                for (int y = 0; y < GRID; y++) {
                    float t = -1.0 + (float(y) + 0.5) * STEP;
                    for (int x = 0; x < GRID; x++) {
                        float s = -1.0 + (float(x) + 0.5) * STEP;
                        // Midpoints between texel pairs so bilinear filtering averages four texels and covers all.
                        float invLength = inversesqrt(1.0 + s * s + t * t);
                        vec3 dir = faceDirection(face, s, t) * invLength;
                        float weight = max(dot(N, dir), 0.0) * invLength * invLength * invLength;
                        if (pc.roughness > 0.0) {
                            float a = pc.roughness * pc.roughness;
                            float NdotH = dot(N, normalize(N + dir));
                            float d = NdotH * NdotH * (a * a - 1.0) + 1.0;
                            weight *= 1.0 / (d * d);
                        }
                        if (weight > 0.0) {
                            sum += textureLod(capturedEnvironment, dir, 0.0) * weight;
                            weightSum += weight;
                        }
                    }
                }
            }

            outColor = weightSum > 0.0 ? sum / weightSum : vec4(0.0);
        }
        """;

    private const string PrefilterFragmentShader = """
        #version 450
        layout(location = 0) in vec2 ndc;
        layout(location = 0) out vec4 outColor;

        layout(binding = 0) uniform samplerCube capturedEnvironment;

        layout(push_constant) uniform PushConstants {
            mat4 faceMatrix;
            float roughness;
            float pad1;
            float pad2;
            float pad3;
        } pc;

        const float PI = 3.14159265359;
        const uint SAMPLE_COUNT = 128u;

        float radicalInverseVdC(uint bits) {
            bits = (bits << 16u) | (bits >> 16u);
            bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
            bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
            bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
            bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
            return float(bits) * 2.3283064365386963e-10;
        }

        vec2 hammersley(uint i, uint n) {
            return vec2(float(i) / float(n), radicalInverseVdC(i));
        }

        vec3 importanceSampleGGX(vec2 xi, vec3 N, float roughness) {
            float a = roughness * roughness;
            float phi = 2.0 * PI * xi.x;
            float cosTheta = sqrt((1.0 - xi.y) / (1.0 + (a * a - 1.0) * xi.y));
            float sinTheta = sqrt(1.0 - cosTheta * cosTheta);
            vec3 H = vec3(cos(phi) * sinTheta, sin(phi) * sinTheta, cosTheta);
            vec3 up = abs(N.z) < 0.999 ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
            vec3 tangent = normalize(cross(up, N));
            vec3 bitangent = cross(N, tangent);
            return normalize(tangent * H.x + bitangent * H.y + N * H.z);
        }

        void main() {
            vec3 R = normalize((pc.faceMatrix * vec4(ndc, 1.0, 1.0)).xyz);
            if (pc.roughness <= 0.0) {
                outColor = textureLod(capturedEnvironment, R, 0.0);
                return;
            }

            vec3 N = R;
            vec3 V = R;
            vec4 sum = vec4(0.0);
            float totalWeight = 0.0;
            for (uint i = 0u; i < SAMPLE_COUNT; i++) {
                vec3 H = importanceSampleGGX(hammersley(i, SAMPLE_COUNT), N, pc.roughness);
                vec3 L = normalize(2.0 * dot(V, H) * H - V);
                float NdotL = max(dot(N, L), 0.0);
                if (NdotL > 0.0) {
                    sum += textureLod(capturedEnvironment, L, 0.0) * NdotL;
                    totalWeight += NdotL;
                }
            }

            outColor = totalWeight > 0.0 ? sum / totalWeight : textureLod(capturedEnvironment, R, 0.0);
        }
        """;
}
