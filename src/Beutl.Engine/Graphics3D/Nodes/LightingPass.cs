using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Lighting pass for deferred rendering.
/// Samples the G-Buffer and applies PBR lighting to produce the final lit image.
/// Supports shadow mapping for directional, spot, and point lights.
/// </summary>
public sealed class LightingPass : GraphicsNode3D
{
    private readonly ITexture2D _depthTexture;

    private IPipeline3D? _pipeline;
    private IDescriptorSet? _descriptorSet;
    private IBuffer? _cameraUniformBuffer;
    private IBuffer? _lightsBuffer;
    private IBuffer? _shadowBuffer;
    private ISampler? _gBufferSampler;
    private ISampler? _shadowSampler;
    private ISampler? _environmentSampler;

    private ITextureArray? _dummyShadowArray;
    private ITextureCubeArray? _dummyShadowCubeArray;
    private ITexture2D? _dummySkybox;
    private ITexture2D? _dummyAmbientOcclusion;
    private ITextureCubeArray? _dummyEnvironmentPrefiltered;
    private ITextureCube? _dummyEnvironmentIrradiance;
    private ITexture2D? _boundSkybox;
    private ITexture2D? _boundAmbientOcclusion;
    private ITextureCubeArray? _boundEnvironmentPrefiltered;
    private ITextureCube? _boundEnvironmentIrradiance;

    public LightingPass(IGraphicsContext context, IShaderCompiler shaderCompiler, ITexture2D depthTexture)
        : base(context, shaderCompiler)
    {
        _depthTexture = depthTexture ?? throw new ArgumentNullException(nameof(depthTexture));
    }

    /// <summary>
    /// Gets the output texture containing the lit scene.
    /// </summary>
    public ITexture2D? OutputTexture { get; private set; }

    protected override void OnInitialize(int width, int height)
    {
        CreateLightingResources(width, height);
    }

    protected override void OnResize(int width, int height)
    {
        CreateLightingResources(width, height);
    }

    private void CreateLightingResources(int width, int height)
    {
        // This pass allocates the extent it is handed, so the device limit is asked here, before anything
        // is disposed: a refused resize keeps the resources it had.
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);
        BeginReplacingResources();

        Framebuffer?.Dispose();
        RenderPass?.Dispose();
        OutputTexture?.Dispose();
        _pipeline?.Dispose();
        _descriptorSet?.Dispose();
        _cameraUniformBuffer?.Dispose();
        _lightsBuffer?.Dispose();
        _shadowBuffer?.Dispose();
        _gBufferSampler?.Dispose();
        _shadowSampler?.Dispose();
        _environmentSampler?.Dispose();
        _dummyShadowArray?.Dispose();
        _dummyShadowCubeArray?.Dispose();
        _dummySkybox?.Dispose();
        _dummyAmbientOcclusion?.Dispose();
        _dummyEnvironmentPrefiltered?.Dispose();
        _dummyEnvironmentIrradiance?.Dispose();
        _boundSkybox = null;
        _boundAmbientOcclusion = null;
        _boundEnvironmentPrefiltered = null;
        _boundEnvironmentIrradiance = null;

        int sampleCount = _depthTexture.SampleCount;
        OutputTexture = CreateAttachment(width, height, TextureFormat.RGBA16Float, sampleCount);

        // Preserve geometry depth for the transparent pass.
        RenderPass = CreateAttachmentPass(
            [TextureFormat.RGBA16Float],
            TextureFormat.Depth32Float,
            sampleCount,
            AttachmentLoadOp.Clear,  // Clear color for background
            AttachmentLoadOp.Load);  // Preserve depth from GeometryPass

        Framebuffer = Context.CreateFramebuffer3D(
            RenderPass,
            [OutputTexture],
            _depthTexture);

        CreateLightingPipeline();
    }

    private void CreateLightingPipeline()
    {
        _gBufferSampler = Context.CreateSampler(
            SamplerFilter.Nearest,
            SamplerFilter.Nearest,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge);

        // Create sampler for shadow maps (linear filtering for PCF)
        _shadowSampler = Context.CreateSampler(
            SamplerFilter.Linear,
            SamplerFilter.Linear,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge);

        _environmentSampler = Context.CreateSampler(
            SamplerFilter.Linear,
            SamplerFilter.Linear,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge);

        _dummyShadowArray = Context.CreateTextureArray(1, 1, ShadowManager.MaxShadowMaps2D, TextureFormat.Depth32Float);
        _dummyShadowCubeArray = Context.CreateTextureCubeArray(1, ShadowManager.MaxShadowMapsCube, TextureFormat.Depth32Float);
        // The descriptor is always bound. The shader only reads the image when a skybox was rendered.
        _dummySkybox = Context.CreateTexture2D(1, 1, TextureFormat.BGRA8Unorm);
        _dummySkybox.PrepareForSampling();
        // The descriptor is always bound. The shader only reads the image when ambient occlusion is on.
        _dummyAmbientOcclusion = Context.CreateTexture2D(1, 1, TextureFormat.R8Unorm);
        ReadOnlySpan<byte> white = [255];
        _dummyAmbientOcclusion.Upload(white);
        _dummyAmbientOcclusion.PrepareForSampling();
        // The environment descriptors are always bound; the shader skips them unless skyboxFlags has bit 2.
        _dummyEnvironmentPrefiltered = Context.CreateTextureCubeArray(
            1, EnvironmentLightingPass.RoughnessLevels, TextureFormat.RGBA16Float);
        _dummyEnvironmentIrradiance = Context.CreateTextureCube(1, TextureFormat.RGBA16Float);

        _cameraUniformBuffer = MaterialGpuResources.CreateUniformBuffer<LightingPassUBO>(Context);

        _lightsBuffer = MaterialGpuResources.CreateUniformBuffer<LightsBufferData>(Context);

        _shadowBuffer = MaterialGpuResources.CreateUniformBuffer<ShadowUBO>(Context);

        var vertexSpirv = ShaderCompiler.CompileToSpirv(LightingVertexShader, ShaderStage.Vertex);
        var fragmentSpirv = ShaderCompiler.CompileToSpirv(LightingFragmentShader(_depthTexture.SampleCount > 1), ShaderStage.Fragment);

        // Descriptor bindings: 4 G-Buffer samplers, 3 uniform buffers and 6 lighting textures
        var descriptorBindings = new DescriptorBinding[]
        {
            new(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Position
            new(1, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Normal+Metallic
            new(2, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Albedo+Roughness
            new(3, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Emission+AO
            new(4, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment),        // Camera/ambient
            new(5, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment),        // Lights
            new(6, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment),        // Shadow UBO
            new(7, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Shadow map 2D array
            new(8, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Shadow cube map array
            new(9, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Skybox
            new(10, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Environment prefiltered cube array
            new(11, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Environment irradiance cube
            new(12, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)  // Ambient occlusion
        };

        // Use fullscreen pipeline (no vertex input, no depth test)
        _pipeline = Context.CreatePipeline3D(
            RenderPass!,
            vertexSpirv,
            fragmentSpirv,
            descriptorBindings,
            VertexInputDescription.Empty,
            PipelineOptions.Fullscreen);

        var poolSizes = new DescriptorPoolSize[]
        {
            new(DescriptorType.CombinedImageSampler, 10), // 4 G-Buffer + 2 shadow + skybox + 2 environment + AO
            new(DescriptorType.UniformBuffer, 3)          // Camera + Lights + Shadow
        };

        _descriptorSet = Context.CreateDescriptorSet(_pipeline, poolSizes);
        _descriptorSet.UpdateBuffer(4, _cameraUniformBuffer);
        _descriptorSet.UpdateBuffer(5, _lightsBuffer);
        _descriptorSet.UpdateBuffer(6, _shadowBuffer);

        _descriptorSet.UpdateTextureArray(7, _dummyShadowArray, _shadowSampler);
        _descriptorSet.UpdateTextureCubeArray(8, _dummyShadowCubeArray, _shadowSampler);
        _descriptorSet.UpdateTexture(9, _dummySkybox, _gBufferSampler);
        _descriptorSet.UpdateTextureCubeArray(10, _dummyEnvironmentPrefiltered, _environmentSampler);
        _descriptorSet.UpdateTextureCube(11, _dummyEnvironmentIrradiance, _environmentSampler);
        _descriptorSet.UpdateTexture(12, _dummyAmbientOcclusion, _gBufferSampler);
    }

    /// <summary>
    /// Binds the G-Buffer textures from the geometry pass.
    /// </summary>
    public void BindGBuffer(GeometryPass geometryPass)
    {
        if (_descriptorSet == null || _gBufferSampler == null)
            return;

        _descriptorSet.UpdateTexture(0, geometryPass.PositionTexture!, _gBufferSampler);
        _descriptorSet.UpdateTexture(1, geometryPass.NormalMetallicTexture!, _gBufferSampler);
        _descriptorSet.UpdateTexture(2, geometryPass.AlbedoRoughnessTexture!, _gBufferSampler);
        _descriptorSet.UpdateTexture(3, geometryPass.EmissionAOTexture!, _gBufferSampler);
    }

    /// <summary>
    /// Binds shadow maps from the shadow manager.
    /// </summary>
    internal void BindShadowMaps(ShadowManager shadowManager)
    {
        if (_descriptorSet == null || _shadowSampler == null)
            return;

        var shadowMapArray = shadowManager.ShadowMapArray;
        if (shadowMapArray != null && shadowManager.ActiveShadowCount2D > 0)
        {
            _descriptorSet.UpdateTextureArray(7, shadowMapArray, _shadowSampler);
        }
        else if (_dummyShadowArray != null)
        {
            _descriptorSet.UpdateTextureArray(7, _dummyShadowArray, _shadowSampler);
        }

        var shadowMapCubeArray = shadowManager.ShadowMapCubeArray;
        if (shadowMapCubeArray != null && shadowManager.ActiveShadowCountCube > 0)
        {
            _descriptorSet.UpdateTextureCubeArray(8, shadowMapCubeArray, _shadowSampler);
        }
        else if (_dummyShadowCubeArray != null)
        {
            _descriptorSet.UpdateTextureCubeArray(8, _dummyShadowCubeArray, _shadowSampler);
        }
    }

    /// <summary>
    /// Executes the lighting pass.
    /// </summary>
    public void Execute(
        Camera.Camera3D.Resource camera,
        IReadOnlyList<LightData> lightDataList,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        ShadowUBO? shadowData = null)
        => Execute(camera, lightDataList, backgroundColor, ambientColor, ambientIntensity, shadowData,
            skybox: null, environmentPrefiltered: null, environmentIrradiance: null, environmentIntensity: 0f,
            ambientOcclusion: null, ambientOcclusionStrength: 0f);

    internal void Execute(
        Camera.Camera3D.Resource camera,
        IReadOnlyList<LightData> lightDataList,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        ShadowUBO? shadowData,
        ITexture2D? skybox,
        ITextureCubeArray? environmentPrefiltered,
        ITextureCube? environmentIrradiance,
        float environmentIntensity,
        ITexture2D? ambientOcclusion = null,
        float ambientOcclusionStrength = 0f)
    {
        if (Framebuffer == null || RenderPass == null || _pipeline == null || _descriptorSet == null)
            return;

        if (!ReferenceEquals(skybox, _boundSkybox))
        {
            _descriptorSet.UpdateTexture(9, skybox ?? _dummySkybox!, _gBufferSampler!);
            _boundSkybox = skybox;
        }

        if (!ReferenceEquals(environmentPrefiltered, _boundEnvironmentPrefiltered))
        {
            _descriptorSet.UpdateTextureCubeArray(10,
                environmentPrefiltered ?? _dummyEnvironmentPrefiltered!, _environmentSampler!);
            _boundEnvironmentPrefiltered = environmentPrefiltered;
        }

        if (!ReferenceEquals(environmentIrradiance, _boundEnvironmentIrradiance))
        {
            _descriptorSet.UpdateTextureCube(11,
                environmentIrradiance ?? _dummyEnvironmentIrradiance!, _environmentSampler!);
            _boundEnvironmentIrradiance = environmentIrradiance;
        }

        if (!ReferenceEquals(ambientOcclusion, _boundAmbientOcclusion))
        {
            _descriptorSet.UpdateTexture(12,
                ambientOcclusion ?? _dummyAmbientOcclusion!, _gBufferSampler!);
            _boundAmbientOcclusion = ambientOcclusion;
        }

        bool hasEnvironment = environmentPrefiltered is not null && environmentIrradiance is not null;
        var ubo = new LightingPassUBO
        {
            CameraPosition = camera.Position,
            EnvironmentIntensity = hasEnvironment ? environmentIntensity : 0f,
            AmbientColor = ambientColor.ToLinearPremultiplied().AsVector3() * ambientIntensity,
            BackgroundColor = backgroundColor.ToLinearPremultiplied(),
            SkyboxFlags = (skybox is null ? 0 : 1) | (hasEnvironment ? 2 : 0),
            AmbientOcclusionStrength = ambientOcclusion is not null && float.IsFinite(ambientOcclusionStrength)
                && ambientOcclusionStrength > 0f ? ambientOcclusionStrength : 0f,
        };
        _cameraUniformBuffer!.Upload(new ReadOnlySpan<LightingPassUBO>(ref ubo));

        var lightsData = new LightsBufferData { LightCount = lightDataList.Count };
        for (int i = 0; i < Math.Min(lightDataList.Count, RenderContext3D.MaxLights); i++)
        {
            lightsData.SetLight(i, lightDataList[i]);
        }
        _lightsBuffer!.Upload(new ReadOnlySpan<LightsBufferData>(ref lightsData));

        var shadowUbo = shadowData ?? new ShadowUBO();
        _shadowBuffer!.Upload(new ReadOnlySpan<ShadowUBO>(ref shadowUbo));

        Span<Color> clearColors = [backgroundColor];
        using (UsePass(clearColors, 1.0f))
        {
            RenderPass.BindPipeline(_pipeline);
            RenderPass.BindDescriptorSet(_pipeline, _descriptorSet);

            RenderPass.Draw(3);
        }
    }

    protected override void OnDispose()
    {
        DisposeResources([_descriptorSet, _pipeline, _lightsBuffer, _cameraUniformBuffer, _shadowBuffer,
            _gBufferSampler, _shadowSampler, _environmentSampler, _dummyShadowArray, _dummyShadowCubeArray,
            _dummySkybox, _dummyAmbientOcclusion, _dummyEnvironmentPrefiltered, _dummyEnvironmentIrradiance,
            Framebuffer, RenderPass, OutputTexture]);
    }

    private static string LightingVertexShader => """
        #version 450

        // Fullscreen triangle - no vertex input needed
        layout(location = 0) out vec2 fragTexCoord;

        void main() {
            // Generate fullscreen triangle vertices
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

    private static string LightingFragmentShader(bool multisampled) => $$"""
        #version 450
        #define MULTISAMPLED {{(multisampled ? 1 : 0)}}

        const float PI = 3.14159265359;
        const int MAX_LIGHTS = 8;
        const int MAX_SHADOWS = 8;
        // Shadow softness counts in texels of the standard maps.
        const float STANDARD_SHADOW_MAP_SIZE = {{ShadowPass.DefaultShadowMapSize}}.0;
        const float STANDARD_CUBE_FACE_SIZE = {{PointShadowPass.DefaultCubeFaceSize}}.0;
        const int ROUGHNESS_LEVELS = {{EnvironmentLightingPass.RoughnessLevels}};

        // Light types
        const int LIGHT_DIRECTIONAL = 0;
        const int LIGHT_POINT = 1;
        const int LIGHT_SPOT = 2;

        // Shadow types
        const int SHADOW_2D = 1;
        const int SHADOW_CUBE = 2;

        struct Light {
            vec3 positionOrDirection;
            int type;
            vec3 color;
            float intensity;
            vec3 direction;
            float range;
            float constantAtt;
            float linearAtt;
            float quadraticAtt;
            float innerCutoff;
            float outerCutoff;
            int shadowIndex;
            // Padding to 80 bytes (multiple of 16 for std140 array alignment)
            int _pad1;
            int _pad2;
        };

        struct ShadowInfo {
            mat4 lightViewProjection;   // 64 bytes, offset 0
            vec3 lightPosition;         // 12 bytes, offset 64
            float farPlane;             // 4 bytes, offset 76
            float bias;                 // 4 bytes, offset 80
            float normalBias;           // 4 bytes, offset 84
            int shadowMapIndex;         // 4 bytes, offset 88
            int shadowType;             // 4 bytes, offset 92
            float shadowStrength;       // 4 bytes, offset 96
            // Padding to 128 bytes (std140 alignment)
            float softness;             // 4 bytes, offset 100
            float _pad2;                // 4 bytes, offset 104
            float _pad3;                // 4 bytes, offset 108
            float _pad4;                // 4 bytes, offset 112
            float _pad5;                // 4 bytes, offset 116
            float _pad6;                // 4 bytes, offset 120
            float _pad7;                // 4 bytes, offset 124
        };  // Total: 128 bytes

        layout(location = 0) in vec2 fragTexCoord;

        #if MULTISAMPLED
        #define GBUFFER_SAMPLER sampler2DMS
        #else
        #define GBUFFER_SAMPLER sampler2D
        #endif

        layout(binding = 0) uniform GBUFFER_SAMPLER gPosition;
        layout(binding = 1) uniform GBUFFER_SAMPLER gNormalMetallic;
        layout(binding = 2) uniform GBUFFER_SAMPLER gAlbedoRoughness;
        layout(binding = 3) uniform GBUFFER_SAMPLER gEmissionAO;

        layout(binding = 4) uniform CameraUBO {
            vec3 cameraPosition;
            float environmentIntensity;
            vec3 ambientColor;
            int skyboxFlags;
            vec4 backgroundColor;
            float ambientOcclusionStrength;
            float _pad1;
            float _pad2;
            float _pad3;
        } camera;

        layout(binding = 5) uniform LightsUBO {
            int lightCount;
            int _pad1;
            int _pad2;
            int _pad3;
            Light lights[MAX_LIGHTS];
        } lighting;

        layout(binding = 6) uniform ShadowUBO {
            int shadowCount2D;
            int shadowCountCube;
            int _pad1;
            int _pad2;
            ShadowInfo shadows[MAX_SHADOWS];
        } shadowData;

        layout(binding = 7) uniform sampler2DArray shadowMapArray;
        layout(binding = 8) uniform samplerCubeArray shadowMapCubeArray;
        layout(binding = 9) uniform sampler2D skyBackground;
        layout(binding = 10) uniform samplerCubeArray environmentPrefiltered;
        layout(binding = 11) uniform samplerCube environmentIrradiance;
        layout(binding = 12) uniform sampler2D ambientOcclusion;

        layout(location = 0) out vec4 outColor;

        vec2 environmentBrdf(float roughness, float NdotV) {
            const vec4 c0 = vec4(-1.0, -0.0275, -0.572, 0.022);
            const vec4 c1 = vec4(1.0, 0.0425, 1.04, -0.04);
            vec4 r = roughness * c0 + c1;
            float a004 = min(r.x * r.x, exp2(-9.28 * NdotV)) * r.x + r.y;
            return vec2(-1.04, 1.04) * a004 + r.zw;
        }

        // PBR functions
        float DistributionGGX(vec3 N, vec3 H, float roughness) {
            float a = roughness * roughness;
            float a2 = a * a;
            float NdotH = max(dot(N, H), 0.0);
            float NdotH2 = NdotH * NdotH;
            float num = a2;
            float denom = (NdotH2 * (a2 - 1.0) + 1.0);
            denom = PI * denom * denom;
            return num / denom;
        }

        float GeometrySchlickGGX(float NdotV, float roughness) {
            float r = (roughness + 1.0);
            float k = (r * r) / 8.0;
            float num = NdotV;
            float denom = NdotV * (1.0 - k) + k;
            return num / denom;
        }

        float GeometrySmith(vec3 N, vec3 V, vec3 L, float roughness) {
            float NdotV = max(dot(N, V), 0.0);
            float NdotL = max(dot(N, L), 0.0);
            float ggx2 = GeometrySchlickGGX(NdotV, roughness);
            float ggx1 = GeometrySchlickGGX(NdotL, roughness);
            return ggx1 * ggx2;
        }

        vec3 fresnelSchlick(float cosTheta, vec3 F0) {
            return F0 + (1.0 - F0) * pow(clamp(1.0 - cosTheta, 0.0, 1.0), 5.0);
        }

        float calculateAttenuation(float distance, float constant, float linear, float quadratic) {
            return 1.0 / (constant + linear * distance + quadratic * distance * distance);
        }

        vec2 shadowMapUV(ShadowInfo info, vec3 worldPos) {
            vec4 clip = info.lightViewProjection * vec4(worldPos, 1.0);
            return clip.xy / clip.w * 0.5;
        }

        // Shadow calculation for 2D shadow maps (directional/spot lights)
        float calculateShadow2D(int shadowIdx, vec3 worldPos, vec3 N) {
            if (shadowIdx < 0 || shadowIdx >= MAX_SHADOWS) return 1.0;

            ShadowInfo info = shadowData.shadows[shadowIdx];
            if (info.shadowType != SHADOW_2D) return 1.0;

            // Normal offset bias: move sample position along normal to avoid self-shadowing
            float normalOffset = info.normalBias;
            if (info.softness > 1.0) {
                // A wider kernel also reads neighboring points of the same surface. Lift the receiver by the extra
                // radius, so that they do not shadow it.
                vec3 up = abs(N.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
                vec3 tangent = normalize(cross(up, N));
                vec2 uv = shadowMapUV(info, worldPos);
                float uvPerUnit = max(distance(shadowMapUV(info, worldPos + tangent), uv),
                    distance(shadowMapUV(info, worldPos + cross(N, tangent)), uv));
                normalOffset += (info.softness - 1.0) / STANDARD_SHADOW_MAP_SIZE / max(uvPerUnit, 1e-8);
            }
            vec3 offsetPos = worldPos + N * normalOffset;

            vec4 lightSpacePos = info.lightViewProjection * vec4(offsetPos, 1.0);
            vec3 projCoords = lightSpacePos.xyz / lightSpacePos.w;
            // Map xy from NDC [-1,1] to texture [0,1], but z is already [0,1] in Vulkan
            projCoords.xy = projCoords.xy * 0.5 + 0.5;

            // Outside shadow map bounds
            if (projCoords.z > 1.0 || projCoords.x < 0.0 || projCoords.x > 1.0 ||
                projCoords.y < 0.0 || projCoords.y > 1.0) return 1.0;

            float currentDepth = projCoords.z;
            float bias = info.bias;
            int layerIndex = info.shadowMapIndex;

            // The blur radius does not depend on the resolution of the map. At softness 1 and the standard resolution
            // this is a 3x3 kernel of neighboring texels.
            float shadow = 0.0;
            float radius = info.softness / STANDARD_SHADOW_MAP_SIZE;
            int steps = clamp(int(ceil(radius * float(textureSize(shadowMapArray, 0).x) - 0.001)), 0, 6);
            float spacing = radius / float(max(steps, 1));
            for (int x = -steps; x <= steps; ++x) {
                for (int y = -steps; y <= steps; ++y) {
                    float pcfDepth = texture(shadowMapArray, vec3(projCoords.xy + vec2(x, y) * spacing, layerIndex)).r;
                    shadow += (currentDepth - bias > pcfDepth) ? 0.0 : 1.0;
                }
            }
            shadow /= float((2 * steps + 1) * (2 * steps + 1));

            // Apply shadow strength (0 = no shadow effect, 1 = full shadow)
            return mix(1.0, shadow, info.shadowStrength);
        }

        // Shadow calculation for cube shadow maps (point lights)
        // Supports multiple point lights via samplerCubeArray, PCF soft shadows, and normal bias
        float calculateShadowCube(int shadowIdx, vec3 worldPos, vec3 N) {
            if (shadowIdx < 0 || shadowIdx >= MAX_SHADOWS) return 1.0;

            ShadowInfo info = shadowData.shadows[shadowIdx];
            if (info.shadowType != SHADOW_CUBE) return 1.0;

            // Apply normal bias: offset position along normal to reduce self-shadowing
            float extraSoftness = max(info.softness - 1.0, 0.0) * 2.0 / STANDARD_CUBE_FACE_SIZE;
            float normalOffset = info.normalBias + extraSoftness * length(worldPos - info.lightPosition);
            vec3 offsetPos = worldPos + N * normalOffset;

            vec3 fragToLight = offsetPos - info.lightPosition;
            float currentDepth = length(fragToLight);

            // Depth bias
            float bias = info.bias;

            // PCF sampling offsets for cube maps
            // Using 20 samples in a disk pattern around the sample direction
            vec3 sampleOffsetDirections[20] = vec3[](
                vec3( 1,  1,  1), vec3( 1, -1,  1), vec3(-1, -1,  1), vec3(-1,  1,  1),
                vec3( 1,  1, -1), vec3( 1, -1, -1), vec3(-1, -1, -1), vec3(-1,  1, -1),
                vec3( 1,  1,  0), vec3( 1, -1,  0), vec3(-1, -1,  0), vec3(-1,  1,  0),
                vec3( 1,  0,  1), vec3(-1,  0,  1), vec3( 1,  0, -1), vec3(-1,  0, -1),
                vec3( 0,  1,  1), vec3( 0, -1,  1), vec3( 0, -1, -1), vec3( 0,  1, -1)
            );

            // Up to softness 1 the radius is a fixed distance. Beyond it, the rest is an angle, so that it also shows
            // far from the light.
            float baseRadius = (1.0 + (currentDepth / info.farPlane)) * 0.02 * min(info.softness, 1.0);
            float extraRadius = extraSoftness * currentDepth;

            int layerIndex = info.shadowMapIndex;
            float shadow = 0.0;

            // A wide disk needs more samples to stay free of bands: the same directions, turned about the ray.
            int sets = extraRadius > 0.0 ? 7 : 1;
            vec3 axis = fragToLight / currentDepth;
            for (int set = 0; set < sets; ++set) {
                float c = cos(float(set) * 2.0 * PI / 7.0);
                float s = sin(float(set) * 2.0 * PI / 7.0);
                for (int i = 0; i < 20; ++i) {
                    vec3 direction = sampleOffsetDirections[i];
                    direction = direction * c + cross(axis, direction) * s + axis * dot(axis, direction) * (1.0 - c);
                    float spread = sqrt((float(set * 20 + i) + 0.5) / float(sets * 20));
                    vec3 sampleDir = fragToLight + direction * (baseRadius + extraRadius * spread);
                    float closestDepth = texture(shadowMapCubeArray, vec4(sampleDir, layerIndex)).r;
                    closestDepth *= info.farPlane;
                    shadow += (currentDepth - bias > closestDepth) ? 0.0 : 1.0;
                }
            }
            shadow /= float(sets * 20);

            return mix(1.0, shadow, info.shadowStrength);
        }

        vec3 calculateLight(Light light, vec3 worldPos, vec3 N, vec3 V, vec3 F0, vec3 albedo, float metallic, float roughness, bool receiveShadows) {
            vec3 L;
            float attenuation = 1.0;
            float spotEffect = 1.0;

            if (light.type == LIGHT_DIRECTIONAL) {
                L = normalize(-light.positionOrDirection);
            } else {
                vec3 lightToFrag = light.positionOrDirection - worldPos;
                float distance = length(lightToFrag);
                if (distance > light.range) return vec3(0.0);
                L = normalize(lightToFrag);
                attenuation = calculateAttenuation(distance, light.constantAtt, light.linearAtt, light.quadraticAtt);

                if (light.type == LIGHT_SPOT) {
                    float theta = dot(L, normalize(-light.direction));
                    float epsilon = light.innerCutoff - light.outerCutoff;
                    spotEffect = clamp((theta - light.outerCutoff) / epsilon, 0.0, 1.0);
                }
            }

            // Calculate shadow factor
            float shadowFactor = 1.0;
            if (receiveShadows && light.shadowIndex >= 0) {
                if (light.type == LIGHT_POINT) {
                    shadowFactor = calculateShadowCube(light.shadowIndex, worldPos, N);
                } else {
                    shadowFactor = calculateShadow2D(light.shadowIndex, worldPos, N);
                }
            }

            vec3 H = normalize(V + L);
            // Scaled by PI so a white surface facing an intensity-1 light shows its albedo: the Lambert term
            // divides by PI to conserve energy, which would otherwise leave that surface at a third of it.
            vec3 radiance = light.color * light.intensity * attenuation * spotEffect * PI;

            float NDF = DistributionGGX(N, H, roughness);
            float G = GeometrySmith(N, V, L, roughness);
            vec3 F = fresnelSchlick(max(dot(H, V), 0.0), F0);

            vec3 kS = F;
            vec3 kD = vec3(1.0) - kS;
            kD *= 1.0 - metallic;

            vec3 numerator = NDF * G * F;
            float denominator = 4.0 * max(dot(N, V), 0.0) * max(dot(N, L), 0.0) + 0.0001;
            vec3 specular = numerator / denominator;

            float NdotL = max(dot(N, L), 0.0);
            return (kD * albedo / PI + specular) * radiance * NdotL * shadowFactor;
        }

        vec4 shade(vec4 positionSample, vec4 normalMetallicSample, vec4 albedoRoughnessSample, vec4 emissionAOSample, float screenAO) {
            vec3 worldPos = positionSample.rgb;
            vec3 N = normalize(normalMetallicSample.rgb * 2.0 - 1.0);
            float metallic = normalMetallicSample.a;
            vec3 albedo = albedoRoughnessSample.rgb;
            float roughness = max(albedoRoughnessSample.a, 0.04);
            vec3 emission = emissionAOSample.rgb;
            float ao = emissionAOSample.a * screenAO;

            vec3 V = normalize(camera.cameraPosition - worldPos);

            // Calculate reflectance at normal incidence
            vec3 F0 = vec3(0.04);
            F0 = mix(F0, albedo, metallic);

            // Accumulate lighting
            vec3 Lo = vec3(0.0);
            for (int i = 0; i < lighting.lightCount && i < MAX_LIGHTS; i++) {
                Lo += calculateLight(lighting.lights[i], worldPos, N, V, F0, albedo, metallic, roughness, positionSample.a < 1.5);
            }

            // Ambient lighting
            vec3 ambient = camera.ambientColor * albedo * ao;
            if ((camera.skyboxFlags & 2) != 0) {
                float NdotV = max(dot(N, V), 0.0);
                vec3 R = reflect(-V, N);
                vec4 irradiance = textureLod(environmentIrradiance, N, 0.0);
                float level = roughness * float(ROUGHNESS_LEVELS - 1);
                float lower = floor(level);
                float upper = min(lower + 1.0, float(ROUGHNESS_LEVELS - 1));
                vec3 reflected = mix(textureLod(environmentPrefiltered, vec4(R, lower), 0.0).rgb,
                                     textureLod(environmentPrefiltered, vec4(R, upper), 0.0).rgb, level - lower);
                vec3 F = F0 + (max(vec3(1.0 - roughness), F0) - F0) * pow(clamp(1.0 - NdotV, 0.0, 1.0), 5.0);
                vec3 diffuse = (1.0 - F) * (1.0 - metallic) * irradiance.rgb * albedo;
                vec2 brdf = environmentBrdf(roughness, NdotV);
                // The single-scattering term loses the light that bounces between microfacets, which turns rough
                // metal dark. Put it back, tinted by F0 for the extra bounces.
                vec3 multipleScattering = 1.0 + F0 * (1.0 / max(brdf.x + brdf.y, 0.05) - 1.0);
                vec3 specular = reflected * (F0 * brdf.x + brdf.y) * multipleScattering;
                ambient = ((diffuse + specular) * camera.environmentIntensity
                    + camera.ambientColor * albedo * (1.0 - irradiance.a)) * ao;
            }

            // Final color
            vec3 color = ambient + Lo + emission;

            return vec4(color, 1.0);
        }

        #if MULTISAMPLED
        vec4 shadeSample(ivec2 pixel, int sampleIndex, vec4 position, vec4 normalMetallic, float screenAO) {
            return shade(position, normalMetallic,
                texelFetch(gAlbedoRoughness, pixel, sampleIndex), texelFetch(gEmissionAO, pixel, sampleIndex), screenAO);
        }
        #endif

        vec4 effectiveBackground() {
            if ((camera.skyboxFlags & 1) == 0) return camera.backgroundColor;
            vec4 sky = texelFetch(skyBackground, ivec2(gl_FragCoord.xy), 0);
            return sky + camera.backgroundColor * (1.0 - sky.a);
        }

        void writeBackground() {
            if ((camera.skyboxFlags & 1) == 0) discard;
            outColor = effectiveBackground();
        }

        void main() {
            float screenAO = 1.0;
            if (camera.ambientOcclusionStrength > 0.0) {
                screenAO = pow(texelFetch(ambientOcclusion, ivec2(gl_FragCoord.xy), 0).r, camera.ambientOcclusionStrength);
            }
        #if MULTISAMPLED
            ivec2 pixel = ivec2(gl_FragCoord.xy);
            int count = textureSamples(gPosition);
            vec4 firstPosition = texelFetch(gPosition, pixel, 0);
            bool firstCovered = firstPosition.a >= 0.5;
            vec4 firstNormal = firstCovered ? texelFetch(gNormalMetallic, pixel, 0) : vec4(0.0);
            vec4 firstAlbedoRoughness = firstCovered ? texelFetch(gAlbedoRoughness, pixel, 0) : vec4(0.0);
            vec4 firstEmissionAO = firstCovered ? texelFetch(gEmissionAO, pixel, 0) : vec4(0.0);

            // Coplanar fragments can share a position and normal while using different materials.
            int sampleIndex = 1;
            for (; sampleIndex < count; sampleIndex++) {
                if (texelFetch(gPosition, pixel, sampleIndex) != firstPosition
                    || (firstCovered && (texelFetch(gNormalMetallic, pixel, sampleIndex) != firstNormal
                        || texelFetch(gAlbedoRoughness, pixel, sampleIndex) != firstAlbedoRoughness
                        || texelFetch(gEmissionAO, pixel, sampleIndex) != firstEmissionAO))) {
                    break;
                }
            }
            if (sampleIndex == count) {
                if (firstCovered) {
                    outColor = shade(firstPosition, firstNormal, firstAlbedoRoughness, firstEmissionAO, screenAO);
                } else {
                    writeBackground();
                }
                return;
            }

            vec4 sum = vec4(0.0);
            int covered = 0;
            for (int i = 0; i < count; i++) {
                vec4 position = texelFetch(gPosition, pixel, i);
                if (position.a >= 0.5) {
                    sum += shadeSample(pixel, i, position, texelFetch(gNormalMetallic, pixel, i), screenAO);
                    covered++;
                }
            }
            if (covered == 0) {
                writeBackground();
                return;
            }
            if (covered < count) sum += effectiveBackground() * float(count - covered);
            outColor = sum / float(count);
        #else
            vec4 position = texture(gPosition, fragTexCoord);
            if (position.a < 0.5) {
                writeBackground();
                return;
            }
            outColor = shade(position, texture(gNormalMetallic, fragTexCoord),
                texture(gAlbedoRoughness, fragTexCoord), texture(gEmissionAO, fragTexCoord), screenAO);
        #endif
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct LightingPassUBO
    {
        public Vector3 CameraPosition;
        public float EnvironmentIntensity;
        public Vector3 AmbientColor;
        public int SkyboxFlags;
        public Vector4 BackgroundColor;
        public float AmbientOcclusionStrength;
        private float _pad1;
        private float _pad2;
        private float _pad3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LightsBufferData
    {
        public int LightCount;
        private int _pad1;
        private int _pad2;
        private int _pad3;
        private LightData _light0;
        private LightData _light1;
        private LightData _light2;
        private LightData _light3;
        private LightData _light4;
        private LightData _light5;
        private LightData _light6;
        private LightData _light7;

        public void SetLight(int index, LightData light)
        {
            switch (index)
            {
                case 0: _light0 = light; break;
                case 1: _light1 = light; break;
                case 2: _light2 = light; break;
                case 3: _light3 = light; break;
                case 4: _light4 = light; break;
                case 5: _light5 = light; break;
                case 6: _light6 = light; break;
                case 7: _light7 = light; break;
            }
        }
    }
}
