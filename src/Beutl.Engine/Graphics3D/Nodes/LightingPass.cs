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
    private IPipeline3D? _softPipeline;
    private IDescriptorSet? _descriptorSet;
    private IDescriptorSet? _softDescriptorSet;
    private bool _useSoftShadowKernel;
    private IBuffer? _cameraUniformBuffer;
    private IBuffer? _lightsBuffer;
    private IBuffer? _shadowBuffer;
    private ISampler? _gBufferSampler;
    private ISampler? _shadowSampler;

    private ITextureArray? _dummyShadowArray;
    private ITextureCubeArray? _dummyShadowCubeArray;
    private ITexture2D? _dummySkybox;
    private ITexture2D? _boundSkybox;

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
        _softPipeline?.Dispose();
        _descriptorSet?.Dispose();
        _softDescriptorSet?.Dispose();
        _cameraUniformBuffer?.Dispose();
        _lightsBuffer?.Dispose();
        _shadowBuffer?.Dispose();
        _gBufferSampler?.Dispose();
        _shadowSampler?.Dispose();
        _dummyShadowArray?.Dispose();
        _dummyShadowCubeArray?.Dispose();
        _dummySkybox?.Dispose();
        _boundSkybox = null;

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

        _dummyShadowArray = Context.CreateTextureArray(1, 1, ShadowManager.MaxShadowMaps2D, TextureFormat.Depth32Float);
        _dummyShadowCubeArray = Context.CreateTextureCubeArray(1, ShadowManager.MaxShadowMapsCube, TextureFormat.Depth32Float);
        // The descriptor is always bound. The shader only reads the image when a skybox was rendered.
        _dummySkybox = Context.CreateTexture2D(1, 1, TextureFormat.BGRA8Unorm);
        _dummySkybox.PrepareForSampling();

        _cameraUniformBuffer = MaterialGpuResources.CreateUniformBuffer<LightingPassUBO>(Context);

        _lightsBuffer = MaterialGpuResources.CreateUniformBuffer<LightsBufferData>(Context);

        _shadowBuffer = MaterialGpuResources.CreateUniformBuffer<ShadowUBO>(Context);

        var vertexSpirv = ShaderCompiler.CompileToSpirv(LightingVertexShader, ShaderStage.Vertex);

        // Descriptor bindings: 4 G-Buffer samplers, 3 uniform buffers, 2 shadow samplers and the skybox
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
            new(9, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)  // Skybox
        };

        var poolSizes = new DescriptorPoolSize[]
        {
            new(DescriptorType.CombinedImageSampler, 7),  // 4 G-Buffer + 2 shadow + skybox
            new(DescriptorType.UniformBuffer, 3)          // Camera + Lights + Shadow
        };

        // The default pipeline keeps the pre-softness shader verbatim so default scenes render
        // byte-identically; softness or a non-standard resolution selects the soft kernel.
        var fragmentSpirv = ShaderCompiler.CompileToSpirv(
            LightingFragmentShader(_depthTexture.SampleCount > 1, softShadows: false), ShaderStage.Fragment);
        (_pipeline, _descriptorSet) = CreatePipelineVariant(
            vertexSpirv, fragmentSpirv, descriptorBindings, poolSizes);

        var softFragmentSpirv = ShaderCompiler.CompileToSpirv(
            LightingFragmentShader(_depthTexture.SampleCount > 1, softShadows: true), ShaderStage.Fragment);
        (_softPipeline, _softDescriptorSet) = CreatePipelineVariant(
            vertexSpirv, softFragmentSpirv, descriptorBindings, poolSizes);
    }

    private (IPipeline3D Pipeline, IDescriptorSet DescriptorSet) CreatePipelineVariant(
        byte[] vertexSpirv,
        byte[] fragmentSpirv,
        DescriptorBinding[] descriptorBindings,
        DescriptorPoolSize[] poolSizes)
    {
        IPipeline3D? pipeline = null;
        IDescriptorSet? descriptorSet = null;
        try
        {
            // Use fullscreen pipeline (no vertex input, no depth test)
            pipeline = Context.CreatePipeline3D(
                RenderPass!,
                vertexSpirv,
                fragmentSpirv,
                descriptorBindings,
                VertexInputDescription.Empty,
                PipelineOptions.Fullscreen);

            descriptorSet = Context.CreateDescriptorSet(pipeline, poolSizes);
            descriptorSet.UpdateBuffer(4, _cameraUniformBuffer!);
            descriptorSet.UpdateBuffer(5, _lightsBuffer!);
            descriptorSet.UpdateBuffer(6, _shadowBuffer!);
            descriptorSet.UpdateTextureArray(7, _dummyShadowArray!, _shadowSampler!);
            descriptorSet.UpdateTextureCubeArray(8, _dummyShadowCubeArray!, _shadowSampler!);
            descriptorSet.UpdateTexture(9, _dummySkybox!, _gBufferSampler!);
            return (pipeline, descriptorSet);
        }
        catch (Exception failure)
        {
            try
            {
                RenderNode3D.DisposeResources([descriptorSet, pipeline]);
            }
            catch (Exception disposal)
            {
                throw new AggregateException(failure, disposal);
            }

            throw;
        }
    }

    /// <summary>
    /// Binds the G-Buffer textures from the geometry pass.
    /// </summary>
    public void BindGBuffer(GeometryPass geometryPass)
    {
        if (_descriptorSet == null || _softDescriptorSet == null || _gBufferSampler == null)
            return;

        UpdateGBuffer(_descriptorSet);
        UpdateGBuffer(_softDescriptorSet);

        void UpdateGBuffer(IDescriptorSet descriptorSet)
        {
            descriptorSet.UpdateTexture(0, geometryPass.PositionTexture!, _gBufferSampler);
            descriptorSet.UpdateTexture(1, geometryPass.NormalMetallicTexture!, _gBufferSampler);
            descriptorSet.UpdateTexture(2, geometryPass.AlbedoRoughnessTexture!, _gBufferSampler);
            descriptorSet.UpdateTexture(3, geometryPass.EmissionAOTexture!, _gBufferSampler);
        }
    }

    /// <summary>
    /// Binds shadow maps from the shadow manager.
    /// </summary>
    internal void BindShadowMaps(ShadowManager shadowManager)
    {
        _useSoftShadowKernel = shadowManager.RequiresSoftShadowKernel();
        if (_descriptorSet == null || _softDescriptorSet == null || _shadowSampler == null)
            return;

        UpdateShadowMaps(_descriptorSet);
        UpdateShadowMaps(_softDescriptorSet);

        void UpdateShadowMaps(IDescriptorSet descriptorSet)
        {
            var shadowMapArray = shadowManager.ShadowMapArray;
            if (shadowMapArray != null && shadowManager.ActiveShadowCount2D > 0)
            {
                descriptorSet.UpdateTextureArray(7, shadowMapArray, _shadowSampler);
            }
            else if (_dummyShadowArray != null)
            {
                descriptorSet.UpdateTextureArray(7, _dummyShadowArray, _shadowSampler);
            }

            var shadowMapCubeArray = shadowManager.ShadowMapCubeArray;
            if (shadowMapCubeArray != null && shadowManager.ActiveShadowCountCube > 0)
            {
                descriptorSet.UpdateTextureCubeArray(8, shadowMapCubeArray, _shadowSampler);
            }
            else if (_dummyShadowCubeArray != null)
            {
                descriptorSet.UpdateTextureCubeArray(8, _dummyShadowCubeArray, _shadowSampler);
            }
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
        => Execute(camera, lightDataList, backgroundColor, ambientColor, ambientIntensity, shadowData, skybox: null);

    internal void Execute(
        Camera.Camera3D.Resource camera,
        IReadOnlyList<LightData> lightDataList,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        ShadowUBO? shadowData,
        ITexture2D? skybox)
    {
        IPipeline3D? pipeline = _useSoftShadowKernel ? _softPipeline : _pipeline;
        IDescriptorSet? descriptorSet = _useSoftShadowKernel ? _softDescriptorSet : _descriptorSet;
        if (Framebuffer == null || RenderPass == null || pipeline == null || descriptorSet == null)
            return;

        if (!ReferenceEquals(skybox, _boundSkybox))
        {
            _descriptorSet!.UpdateTexture(9, skybox ?? _dummySkybox!, _gBufferSampler!);
            _softDescriptorSet!.UpdateTexture(9, skybox ?? _dummySkybox!, _gBufferSampler!);
            _boundSkybox = skybox;
        }

        var ubo = new LightingPassUBO
        {
            CameraPosition = camera.Position,
            AmbientColor = ambientColor.ToLinearPremultiplied().AsVector3() * ambientIntensity,
            BackgroundColor = backgroundColor.ToLinearPremultiplied(),
            HasSkybox = skybox is null ? 0 : 1,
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
            RenderPass.BindPipeline(pipeline);
            RenderPass.BindDescriptorSet(pipeline, descriptorSet);

            RenderPass.Draw(3);
        }
    }

    protected override void OnDispose()
    {
        DisposeResources([_descriptorSet, _softDescriptorSet, _pipeline, _softPipeline, _lightsBuffer,
            _cameraUniformBuffer, _shadowBuffer, _gBufferSampler, _shadowSampler, _dummyShadowArray,
            _dummyShadowCubeArray, _dummySkybox, Framebuffer, RenderPass, OutputTexture]);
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

    private static string LightingFragmentShader(bool multisampled, bool softShadows) => $$"""
        #version 450
        #define MULTISAMPLED {{(multisampled ? 1 : 0)}}
        #define SOFT_SHADOWS {{(softShadows ? 1 : 0)}}

        const float PI = 3.14159265359;
        const int MAX_LIGHTS = 8;
        const int MAX_SHADOWS = 8;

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

        #if SOFT_SHADOWS
        struct ShadowInfo {
            mat4 lightViewProjection;   // 64 bytes, offset 0
            vec3 lightPosition;         // 12 bytes, offset 64
            float farPlane;             // 4 bytes, offset 76
            float bias;                 // 4 bytes, offset 80
            float normalBias;           // 4 bytes, offset 84
            int shadowMapIndex;         // 4 bytes, offset 88
            int shadowType;             // 4 bytes, offset 92
            float shadowStrength;       // 4 bytes, offset 96
            float softness;             // 4 bytes, offset 100
            // Padding to 128 bytes (std140 alignment)
            float _pad2;                // 4 bytes, offset 104
            float _pad3;                // 4 bytes, offset 108
            float _pad4;                // 4 bytes, offset 112
            float _pad5;                // 4 bytes, offset 116
            float _pad6;                // 4 bytes, offset 120
            float _pad7;                // 4 bytes, offset 124
        };  // Total: 128 bytes

        #else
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
            float _pad1;                // 4 bytes, offset 100
            float _pad2;                // 4 bytes, offset 104
            float _pad3;                // 4 bytes, offset 108
            float _pad4;                // 4 bytes, offset 112
            float _pad5;                // 4 bytes, offset 116
            float _pad6;                // 4 bytes, offset 120
            float _pad7;                // 4 bytes, offset 124
        };  // Total: 128 bytes

        #endif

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
            float _pad1;
            vec3 ambientColor;
            int hasSkybox;
            vec4 backgroundColor;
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

        layout(location = 0) out vec4 outColor;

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

        #if SOFT_SHADOWS
        // Shadow calculation for 2D shadow maps (directional/spot lights)
        float calculateShadow2D(int shadowIdx, vec3 worldPos, vec3 N) {
            if (shadowIdx < 0 || shadowIdx >= MAX_SHADOWS) return 1.0;

            ShadowInfo info = shadowData.shadows[shadowIdx];
            if (info.shadowType != SHADOW_2D) return 1.0;

            // Normal offset bias: move sample position along normal to avoid self-shadowing
            vec3 offsetPos = worldPos + N * info.normalBias;

            if (info.softness > 1.0) {
                // Extra blur samples neighboring surface points, so lift the receiver with the same radius.
                float extraRadius = (info.softness - 1.0) / 2048.0;
                vec4 baseClip = info.lightViewProjection * vec4(worldPos, 1.0);
                vec3 up = abs(N.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
                vec3 tangent = normalize(cross(up, N));
                vec3 bitangent = cross(N, tangent);
                vec4 tangentClip = info.lightViewProjection * vec4(worldPos + tangent, 1.0);
                vec4 bitangentClip = info.lightViewProjection * vec4(worldPos + bitangent, 1.0);
                vec2 baseUv = baseClip.xy / baseClip.w;
                vec2 tangentUv = tangentClip.xy / tangentClip.w;
                vec2 bitangentUv = bitangentClip.xy / bitangentClip.w;
                float uvPerWorld = 0.5 * max(length(tangentUv - baseUv), length(bitangentUv - baseUv));
                float worldPerUv = 1.0 / max(uvPerWorld, 1e-8);
                offsetPos = worldPos + N * (info.normalBias + extraRadius * worldPerUv);
            }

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

            // PCF kernel whose radius is softness texels of a Standard 2048 px map.
            float texel = 1.0 / float(textureSize(shadowMapArray, 0).x);
            float radius = info.softness / 2048.0;
            int steps = clamp(int(ceil(radius / texel - 0.001)), 0, 6);
            float spacing = steps > 0 ? radius / float(steps) : 0.0;
            float shadow = 0.0;
            for (int x = -steps; x <= steps; ++x) {
                for (int y = -steps; y <= steps; ++y) {
                    float pcfDepth = texture(
                        shadowMapArray,
                        vec3(projCoords.xy + vec2(float(x), float(y)) * spacing, layerIndex)).r;
                    shadow += (currentDepth - bias > pcfDepth) ? 0.0 : 1.0;
                }
            }
            int sampleCount = 2 * steps + 1;
            shadow /= float(sampleCount * sampleCount);

            // Apply shadow strength (0 = no shadow effect, 1 = full shadow)
            return mix(1.0, shadow, info.shadowStrength);
        }

        #else
        // Shadow calculation for 2D shadow maps (directional/spot lights)
        float calculateShadow2D(int shadowIdx, vec3 worldPos, vec3 N) {
            if (shadowIdx < 0 || shadowIdx >= MAX_SHADOWS) return 1.0;

            ShadowInfo info = shadowData.shadows[shadowIdx];
            if (info.shadowType != SHADOW_2D) return 1.0;

            // Normal offset bias: move sample position along normal to avoid self-shadowing
            vec3 offsetPos = worldPos + N * info.normalBias;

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

            // PCF 3x3 for soft shadows
            float shadow = 0.0;
            vec2 texelSize = 1.0 / textureSize(shadowMapArray, 0).xy;
            for (int x = -1; x <= 1; ++x) {
                for (int y = -1; y <= 1; ++y) {
                    float pcfDepth = texture(shadowMapArray, vec3(projCoords.xy + vec2(x, y) * texelSize, layerIndex)).r;
                    shadow += (currentDepth - bias > pcfDepth) ? 0.0 : 1.0;
                }
            }
            shadow /= 9.0;

            // Apply shadow strength (0 = no shadow effect, 1 = full shadow)
            return mix(1.0, shadow, info.shadowStrength);
        }

        #endif

        #if SOFT_SHADOWS
        // Shadow calculation for cube shadow maps (point lights)
        // Supports multiple point lights via samplerCubeArray, PCF soft shadows, and normal bias
        float calculateShadowCube(int shadowIdx, vec3 worldPos, vec3 N) {
            if (shadowIdx < 0 || shadowIdx >= MAX_SHADOWS) return 1.0;

            ShadowInfo info = shadowData.shadows[shadowIdx];
            if (info.shadowType != SHADOW_CUBE) return 1.0;

            // Apply normal bias: offset position along normal to reduce self-shadowing
            float baseDepth = length(worldPos - info.lightPosition);
            vec3 offsetPos = worldPos + N * info.normalBias;
            if (info.softness > 1.0) {
                // Extra blur scales with the distance to the light; lift the receiver by the same radius.
                offsetPos += N * ((info.softness - 1.0) * baseDepth * (2.0 / 1024.0));
            }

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

            // Disk radius scales with distance for consistent soft shadow width. Softness above 1 is an
            // angle of softness * 2 / 1024 across a face, the same angular radius at every cube resolution.
            float baseRadius = (1.0 + (currentDepth / info.farPlane)) * 0.02 * min(info.softness, 1.0);
            float extraRadius = max(info.softness - 1.0, 0.0) * currentDepth * (2.0 / 1024.0);

            int layerIndex = info.shadowMapIndex;
            float shadow = 0.0;

            if (extraRadius > 0.0) {
                // Seven rotated sets with distinct radial steps fill the wider disk; only softness above 1 pays.
                vec3 rotationAxis = normalize(fragToLight);
                int sampleCount = 0;
                for (int set = 0; set < 7; ++set) {
                    float angle = float(set) * (6.2831853 / 7.0);
                    float c = cos(angle);
                    float s = sin(angle);
                    for (int i = 0; i < 20; ++i) {
                        int spreadIndex = set * 20 + i;
                        float spread = sqrt((float(spreadIndex) + 0.5) / 140.0);
                        vec3 offset = sampleOffsetDirections[i];
                        offset = offset * c + cross(rotationAxis, offset) * s
                            + rotationAxis * dot(rotationAxis, offset) * (1.0 - c);
                        vec3 sampleDir = fragToLight + offset * (baseRadius + extraRadius * spread);
                        float closestDepth = texture(shadowMapCubeArray, vec4(sampleDir, layerIndex)).r;
                        closestDepth *= info.farPlane;
                        shadow += (currentDepth - bias > closestDepth) ? 0.0 : 1.0;
                        sampleCount++;
                    }
                }
                shadow /= float(sampleCount);
            } else {
                for (int i = 0; i < 20; ++i) {
                    float spread = sqrt((float(i) + 0.5) / 20.0);
                    vec3 sampleDir = fragToLight + sampleOffsetDirections[i] * (baseRadius + extraRadius * spread);
                    float closestDepth = texture(shadowMapCubeArray, vec4(sampleDir, layerIndex)).r;
                    closestDepth *= info.farPlane;
                    shadow += (currentDepth - bias > closestDepth) ? 0.0 : 1.0;
                }
                shadow /= 20.0;
            }

            return mix(1.0, shadow, info.shadowStrength);
        }

        #else
        // Shadow calculation for cube shadow maps (point lights)
        // Supports multiple point lights via samplerCubeArray, PCF soft shadows, and normal bias
        float calculateShadowCube(int shadowIdx, vec3 worldPos, vec3 N) {
            if (shadowIdx < 0 || shadowIdx >= MAX_SHADOWS) return 1.0;

            ShadowInfo info = shadowData.shadows[shadowIdx];
            if (info.shadowType != SHADOW_CUBE) return 1.0;

            // Apply normal bias: offset position along normal to reduce self-shadowing
            vec3 offsetPos = worldPos + N * info.normalBias;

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

            // Disk radius scales with distance for consistent soft shadow width
            float diskRadius = (1.0 + (currentDepth / info.farPlane)) * 0.02;

            int layerIndex = info.shadowMapIndex;
            float shadow = 0.0;

            for (int i = 0; i < 20; ++i) {
                vec3 sampleDir = fragToLight + sampleOffsetDirections[i] * diskRadius;
                float closestDepth = texture(shadowMapCubeArray, vec4(sampleDir, layerIndex)).r;
                closestDepth *= info.farPlane;
                shadow += (currentDepth - bias > closestDepth) ? 0.0 : 1.0;
            }
            shadow /= 20.0;

            return mix(1.0, shadow, info.shadowStrength);
        }

        #endif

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

        vec4 shade(vec4 positionSample, vec4 normalMetallicSample, vec4 albedoRoughnessSample, vec4 emissionAOSample) {
            vec3 worldPos = positionSample.rgb;
            vec3 N = normalize(normalMetallicSample.rgb * 2.0 - 1.0);
            float metallic = normalMetallicSample.a;
            vec3 albedo = albedoRoughnessSample.rgb;
            float roughness = max(albedoRoughnessSample.a, 0.04);
            vec3 emission = emissionAOSample.rgb;
            float ao = emissionAOSample.a;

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

            // Final color
            vec3 color = ambient + Lo + emission;

            return vec4(color, 1.0);
        }

        #if MULTISAMPLED
        vec4 shadeSample(ivec2 pixel, int sampleIndex, vec4 position, vec4 normalMetallic) {
            return shade(position, normalMetallic,
                texelFetch(gAlbedoRoughness, pixel, sampleIndex), texelFetch(gEmissionAO, pixel, sampleIndex));
        }
        #endif

        vec4 effectiveBackground() {
            if (camera.hasSkybox == 0) return camera.backgroundColor;
            vec4 sky = texelFetch(skyBackground, ivec2(gl_FragCoord.xy), 0);
            return sky + camera.backgroundColor * (1.0 - sky.a);
        }

        void writeBackground() {
            if (camera.hasSkybox == 0) discard;
            outColor = effectiveBackground();
        }

        void main() {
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
                    outColor = shade(firstPosition, firstNormal, firstAlbedoRoughness, firstEmissionAO);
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
                    sum += shadeSample(pixel, i, position, texelFetch(gNormalMetallic, pixel, i));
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
                texture(gAlbedoRoughness, fragTexCoord), texture(gEmissionAO, fragTexCoord));
        #endif
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct LightingPassUBO
    {
        public Vector3 CameraPosition;
        private float _pad1;
        public Vector3 AmbientColor;
        public int HasSkybox;
        public Vector4 BackgroundColor;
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
