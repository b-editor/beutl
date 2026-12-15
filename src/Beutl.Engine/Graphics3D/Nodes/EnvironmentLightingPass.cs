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

    private const int FaceCount = 6;

    private readonly IRenderPass3D _captureRenderPass;

    private ITexture2D[]? _captureFaces;
    private IFramebuffer3D[]? _captureFramebuffers;
    private ITextureCube? _captureCube;

    private ITexture2D[]? _irradianceFaces;
    private IFramebuffer3D[]? _irradianceFramebuffers;
    private ITextureCube? _irradianceCube;

    private ITexture2D[]? _prefilterFaces;
    private IFramebuffer3D[]? _prefilterFramebuffers;
    private ITextureCubeArray? _prefilteredCubeArray;

    private ISampler? _sampler;
    private IPipeline3D? _irradiancePipeline;
    private IDescriptorSet? _irradianceDescriptors;
    private IPipeline3D? _prefilterPipeline;
    private IDescriptorSet? _prefilterDescriptors;

    private Skybox3D.Resource? _lastSkybox;
    private int _lastVersion;
    private TextureInput[] _lastInputs = [];
    private bool _hasKey;
    private bool _hasEnvironment;

    public EnvironmentLightingPass(
        IGraphicsContext context, IShaderCompiler shaderCompiler, IRenderPass3D captureRenderPass)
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

            _captureFaces = new ITexture2D[FaceCount];
            _captureFramebuffers = new IFramebuffer3D[FaceCount];
            for (int face = 0; face < FaceCount; face++)
            {
                ITexture2D texture = Context.CreateTexture2D(CaptureSize, CaptureSize, TextureFormat.RGBA16Float);
                _captureFaces[face] = texture;
                _captureFramebuffers[face] = Context.CreateFramebuffer3D(_captureRenderPass, [texture], depthTexture: null);
            }
            _captureCube = Context.CreateTextureCube(CaptureSize, TextureFormat.RGBA16Float);

            _irradianceFaces = new ITexture2D[FaceCount];
            _irradianceFramebuffers = new IFramebuffer3D[FaceCount];
            for (int face = 0; face < FaceCount; face++)
            {
                ITexture2D texture = Context.CreateTexture2D(IrradianceSize, IrradianceSize, TextureFormat.RGBA16Float);
                _irradianceFaces[face] = texture;
                _irradianceFramebuffers[face] = Context.CreateFramebuffer3D(RenderPass, [texture], depthTexture: null);
            }
            _irradianceCube = Context.CreateTextureCube(IrradianceSize, TextureFormat.RGBA16Float);

            _prefilterFaces = new ITexture2D[FaceCount];
            _prefilterFramebuffers = new IFramebuffer3D[FaceCount];
            for (int face = 0; face < FaceCount; face++)
            {
                ITexture2D texture = Context.CreateTexture2D(PrefilteredSize, PrefilteredSize, TextureFormat.RGBA16Float);
                _prefilterFaces[face] = texture;
                _prefilterFramebuffers[face] = Context.CreateFramebuffer3D(RenderPass, [texture], depthTexture: null);
            }
            _prefilteredCubeArray = Context.CreateTextureCubeArray(
                PrefilteredSize, RoughnessLevels, TextureFormat.RGBA16Float);

            _sampler = MaterialGpuResources.CreateLinearClampSampler(Context);

            byte[] vertexSpirv = ShaderCompiler.CompileToSpirv(FullscreenVertexShader, ShaderStage.Vertex);
            _irradiancePipeline = Context.CreatePipeline3D(
                RenderPass,
                vertexSpirv,
                ShaderCompiler.CompileToSpirv(IrradianceFragmentShader, ShaderStage.Fragment),
                [new DescriptorBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)],
                VertexInputDescription.Empty,
                PipelineOptions.Fullscreen);
            _irradianceDescriptors = Context.CreateDescriptorSet(
                _irradiancePipeline,
                [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1)]);

            _prefilterPipeline = Context.CreatePipeline3D(
                RenderPass,
                vertexSpirv,
                ShaderCompiler.CompileToSpirv(PrefilterFragmentShader, ShaderStage.Fragment),
                [new DescriptorBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)],
                VertexInputDescription.Empty,
                PipelineOptions.Fullscreen);
            _prefilterDescriptors = Context.CreateDescriptorSet(
                _prefilterPipeline,
                [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1)]);

            _irradianceDescriptors.UpdateTextureCube(0, _captureCube, _sampler);
            _prefilterDescriptors.UpdateTextureCube(0, _captureCube, _sampler);
        }
        catch
        {
            DisposeAll();
            throw;
        }
    }

    protected override void OnResize(int width, int height)
    {
    }

    /// <summary>
    /// Updates the captured environment when the skybox changed and returns the lighting maps,
    /// or null when the skybox has no content to capture.
    /// </summary>
    public (ITextureCubeArray Prefiltered, ITextureCube Irradiance)? Update(
        Skybox3D.Resource skybox, float surfaceDensity)
    {
        if (_captureCube is null || _irradianceCube is null || _prefilteredCubeArray is null)
            return null;

        TextureInput[] inputs = BuildInputs(skybox, surfaceDensity);
        bool unchanged = _hasKey
            && ReferenceEquals(_lastSkybox, skybox)
            && _lastVersion == skybox.Version
            && InputsEqual(_lastInputs, inputs);
        if (unchanged)
            return _hasEnvironment ? (_prefilteredCubeArray, _irradianceCube) : null;

        _hasKey = true;
        _lastSkybox = skybox;
        _lastVersion = skybox.Version;
        _lastInputs = inputs;

        if (!Capture(skybox, surfaceDensity))
        {
            _hasEnvironment = false;
            return null;
        }

        CaptureCount++;
        RenderIrradiance();
        RenderPrefiltered();
        _hasEnvironment = true;
        return (_prefilteredCubeArray, _irradianceCube);
    }

    private TextureInput[] BuildInputs(Skybox3D.Resource skybox, float surfaceDensity)
    {
        List<TextureSource.Resource> sources = [.. skybox.EnumerateTextureSources()];
        if (sources.Count == 0)
            return [];

        var inputs = new TextureInput[sources.Count];
        for (int i = 0; i < sources.Count; i++)
        {
            TextureSource.Resource source = sources[i];
            ITexture2D? texture = source.GetTexture(Context, surfaceDensity);
            NestedRenderTargetBinding? binding = null;
            if (source is IRecordedTextureSource recorded)
                NestedRenderTargetBindingScope.TryGet(recorded, out binding);

            inputs[i] = new TextureInput(source, source.Version, texture, binding);
        }

        return inputs;
    }

    private static bool InputsEqual(TextureInput[] previous, TextureInput[] current)
    {
        if (previous.Length != current.Length)
            return false;

        for (int i = 0; i < previous.Length; i++)
        {
            if (!previous[i].Equals(current[i]))
                return false;
        }

        return true;
    }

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

    private void RenderIrradiance()
    {
        ITexture2D[] faces = _irradianceFaces!;
        IFramebuffer3D[] framebuffers = _irradianceFramebuffers!;
        for (int face = 0; face < FaceCount; face++)
        {
            RenderFace(framebuffers[face], _irradiancePipeline!, _irradianceDescriptors!, new IrradiancePushConstants
            {
                FaceMatrix = GetFaceMatrix(face),
            });
            Context.CopyTextureToCubeFace(faces[face], _irradianceCube!, face);
        }
    }

    private void RenderPrefiltered()
    {
        ITexture2D[] faces = _prefilterFaces!;
        IFramebuffer3D[] framebuffers = _prefilterFramebuffers!;
        for (int level = 0; level < RoughnessLevels; level++)
        {
            float roughness = (float)level / (RoughnessLevels - 1);
            for (int face = 0; face < FaceCount; face++)
            {
                RenderFace(framebuffers[face], _prefilterPipeline!, _prefilterDescriptors!, new PrefilterPushConstants
                {
                    FaceMatrix = GetFaceMatrix(face),
                    Roughness = roughness,
                });
                Context.CopyTextureToCubeArrayFace(faces[face], _prefilteredCubeArray!, level, face);
            }
        }
    }

    private void RenderFace<T>(IFramebuffer3D framebuffer, IPipeline3D pipeline,
        IDescriptorSet descriptors, T pushConstants)
        where T : unmanaged
    {
        Span<Color> clearColors = [];
        RenderPass!.Begin(framebuffer, clearColors);
        try
        {
            RenderPass.BindPipeline(pipeline);
            RenderPass.BindDescriptorSet(pipeline, descriptors);
            RenderPass.SetPushConstants(pushConstants);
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
        ITexture2D[] captureFaces = _captureFaces ?? [];
        IFramebuffer3D[] captureFramebuffers = _captureFramebuffers ?? [];
        ITexture2D[] irradianceFaces = _irradianceFaces ?? [];
        IFramebuffer3D[] irradianceFramebuffers = _irradianceFramebuffers ?? [];
        ITexture2D[] prefilterFaces = _prefilterFaces ?? [];
        IFramebuffer3D[] prefilterFramebuffers = _prefilterFramebuffers ?? [];

        _captureFaces = null;
        _captureFramebuffers = null;
        _irradianceFaces = null;
        _irradianceFramebuffers = null;
        _prefilterFaces = null;
        _prefilterFramebuffers = null;

        ITextureCube? captureCube = _captureCube;
        ITextureCube? irradianceCube = _irradianceCube;
        ITextureCubeArray? prefilteredCubeArray = _prefilteredCubeArray;
        _captureCube = null;
        _irradianceCube = null;
        _prefilteredCubeArray = null;

        ISampler? sampler = _sampler;
        IPipeline3D? irradiancePipeline = _irradiancePipeline;
        IDescriptorSet? irradianceDescriptors = _irradianceDescriptors;
        IPipeline3D? prefilterPipeline = _prefilterPipeline;
        IDescriptorSet? prefilterDescriptors = _prefilterDescriptors;
        _sampler = null;
        _irradiancePipeline = null;
        _irradianceDescriptors = null;
        _prefilterPipeline = null;
        _prefilterDescriptors = null;

        IRenderPass3D? renderPass = RenderPass;
        RenderPass = null;

        DisposeResources(
        [
            .. captureFramebuffers,
            .. irradianceFramebuffers,
            .. prefilterFramebuffers,
            irradianceDescriptors,
            irradiancePipeline,
            prefilterDescriptors,
            prefilterPipeline,
            sampler,
            prefilteredCubeArray,
            irradianceCube,
            captureCube,
            .. captureFaces,
            .. irradianceFaces,
            .. prefilterFaces,
            renderPass,
        ]);
    }

    private readonly struct TextureInput(
        TextureSource.Resource source, int version, ITexture2D? texture, NestedRenderTargetBinding? binding)
        : IEquatable<TextureInput>
    {
        private readonly TextureSource.Resource _source = source;
        private readonly int _version = version;
        private readonly ITexture2D? _texture = texture;
        private readonly NestedRenderTargetBinding? _binding = binding;

        public bool Equals(TextureInput other)
            => ReferenceEquals(_source, other._source)
               && _version == other._version
               && ReferenceEquals(_texture, other._texture)
               && ReferenceEquals(_binding, other._binding);

        public override bool Equals(object? obj) => obj is TextureInput other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_source, _version, _texture, _binding);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IrradiancePushConstants
    {
        public Matrix4x4 FaceMatrix;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrefilterPushConstants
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

    private const string IrradianceFragmentShader = """
        #version 450
        layout(location = 0) in vec2 ndc;
        layout(location = 0) out vec4 outColor;

        layout(binding = 0) uniform samplerCube capturedEnvironment;

        layout(push_constant) uniform PushConstants {
            mat4 faceMatrix;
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
            const int GRID = 64;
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
        const uint SAMPLE_COUNT = 256u;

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
