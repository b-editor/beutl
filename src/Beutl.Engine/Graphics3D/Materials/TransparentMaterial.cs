using System;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Engine;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Textures;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics3D.Materials;

/// <summary>
/// A transparent material with fresnel effect and simple lighting for forward rendering.
/// </summary>
[Display(Name = nameof(GraphicsStrings.TransparentMaterial), ResourceType = typeof(GraphicsStrings))]
public sealed partial class TransparentMaterial : Material3D
{
    public TransparentMaterial()
    {
        ScanProperties<TransparentMaterial>();
    }

    /// <summary>
    /// Gets the base color of the material.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Color), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> Color { get; } = Property.CreateAnimatable(Colors.White);

    /// <summary>
    /// Gets the opacity of the material (0-1).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Opacity), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> Opacity { get; } = Property.CreateAnimatable(0.5f);

    /// <summary>
    /// Gets the color map texture.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TransparentMaterial_ColorMap), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextureSource?> ColorMap { get; } = Property.CreateExpression<TextureSource?>(null);

    /// <summary>
    /// Gets the index of refraction (1.0-2.5). Higher values increase edge reflection
    /// and bend light when there is thickness.
    /// </summary>
    [Display(
        Name = nameof(GraphicsStrings.TransparentMaterial_IndexOfRefraction),
        ResourceType = typeof(GraphicsStrings)
    )]
    [Range(1f, 2.5f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> IndexOfRefraction { get; } = Property.CreateAnimatable(1.5f);

    /// <summary>
    /// Gets how far light travels inside the material. Above 0, the scene behind it is refracted.
    /// </summary>
    [Display(
        Name = nameof(GraphicsStrings.TransparentMaterial_Thickness),
        Description = nameof(GraphicsStrings.TransparentMaterial_Thickness_Description),
        ResourceType = typeof(GraphicsStrings)
    )]
    [Range(0f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Thickness { get; } = Property.CreateAnimatable(0f);

    /// <summary>
    /// Gets the roughness of the material (0-1).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TransparentMaterial_Roughness), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> Roughness { get; } = Property.CreateAnimatable(0.1f);

    /// <summary>
    /// Gets whether both sides of a surface are drawn.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_DoubleSided), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> DoubleSided { get; } = Property.CreateAnimatable(false);

    public partial class Resource
    {
        private const int DoubleSidedVariantBit = 1;
        private const int RefractingVariantBit = 2;
        private const int MultisampledPositionVariantBit = 4;
        private const int EnvironmentFlag = 8;
        private const int DownsampledBackgroundFlag = 16;

        // Below this the blur is so narrow that its samples lie next to each other.
        private const float NarrowBlurRoughness = 0.2f;

        private readonly MaterialPipelineState[] _pipelineStates =
        [
            new(),
            new(),
            new(),
            new(),
            new(),
            new(),
            new(),
            new(),
        ];
        private IRenderPass3D? _pipelineRenderPass;
        private int _currentVariant;

        protected internal override IPipeline3D? Pipeline => _pipelineStates[_currentVariant].Pipeline;

        // Test seam: only the draw-binding reuse tests read this.
        internal MaterialDrawBindingPool? DrawBindings => _pipelineStates[_currentVariant].DrawBindings;

        internal override bool RefractsBackground => Thickness > 0f && IndexOfRefraction > 1f;

        internal override bool BlursBackground => RefractsBackground && Roughness > NarrowBlurRoughness;

        private int SelectVariant(RenderContext3D context)
        {
            int variant = IsDoubleSided ? DoubleSidedVariantBit : 0;
            if (RefractsBackground && context.CapturedBackground is not null && context.OpaquePosition is not null)
            {
                variant |= RefractingVariantBit;
                if (context.OpaquePositionSampleCount > 1)
                    variant |= MultisampledPositionVariantBit;
            }

            return variant;
        }

        protected internal override IEnumerable<TextureSource.Resource> EnumerateTextureSources()
        {
            if (ColorMap is not null)
                yield return ColorMap;
        }

        public override bool IsTransparent => true;

        protected internal override bool WritesDepth => RefractsBackground;

        protected internal override bool IsDoubleSided => DoubleSided;

        // Reflections stay visible at zero opacity, but not once the color is fully transparent.
        protected internal override bool IsInvisible => Color.A == 0;

        public override void EnsurePipeline(RenderContext3D context)
        {
            int variant = SelectVariant(context);
            _currentVariant = variant;
            MaterialPipelineState state = _pipelineStates[variant];
            if (IsPipelineInitialized && state.IsBuiltFor(context.RenderPass))
                return;

            if (!ReferenceEquals(_pipelineRenderPass, context.RenderPass))
            {
                PostDispose(true);
                IsPipelineInitialized = false;
                _pipelineRenderPass = context.RenderPass;
            }
            else
            {
                // A build that failed halfway leaves resources behind.
                state.Dispose();
            }

            PipelineOptions options = PipelineOptions.Transparent;
            if ((variant & DoubleSidedVariantBit) != 0)
                options.CullMode = CullMode.None;
            if ((variant & RefractingVariantBit) != 0)
            {
                // The surface replaces what is behind it, so the nearest one of a mesh has to win.
                options.BlendEnabled = false;
                options.DepthWriteEnabled = true;
            }

            uint textureCount = (variant & RefractingVariantBit) != 0 ? 9u : 3u;
            state.Build<TransparentMaterialUBO>(
                context,
                VertexShaderSource,
                FragmentShaderSource(variant),
                textureCount,
                options,
                [
                    [255, 255, 255, 255],
                ]
            );
            state.CreateEnvironmentFallbacks(context.GraphicsContext);

            IsPipelineInitialized = true;
        }

        public override void Bind(RenderContext3D context, Object3D.Resource obj, Matrix4x4 worldMatrix)
        {
            int variant = SelectVariant(context);
            _currentVariant = variant;
            MaterialPipelineState state = _pipelineStates[variant];
            if (!state.IsBuilt)
                return;

            var renderPass = context.RenderPass;
            var graphicsContext = context.GraphicsContext;

            ITexture2D? colorTex = MaterialGpuResources.ResolveColorMap(context, ColorMap, out bool colorFromPart);
            int hasTexture =
                (colorTex != null ? 1 : 0) | (colorFromPart ? 2 : 0) | (context.ReadsPartColorMapWhereCovered ? 4 : 0);
            ITextureCubeArray? environmentPrefiltered = context.EnvironmentPrefiltered;
            ITextureCube? environmentIrradiance = context.EnvironmentIrradiance;
            bool hasEnvironment = environmentPrefiltered is not null && environmentIrradiance is not null;
            if (hasEnvironment)
                hasTexture |= EnvironmentFlag;
            if (context.DownsampledBackground is not null)
                hasTexture |= DownsampledBackgroundFlag;

            // Recorded draws must retain immutable bindings until the backend completes them.
            MaterialDrawBindings bindings = state.DrawBindings.Acquire();

            state.UpdateColorMap(graphicsContext, bindings, 1, colorTex, colorFromPart);
            state.UpdateEnvironmentTextures(bindings, environmentPrefiltered, environmentIrradiance);
            if ((variant & RefractingVariantBit) != 0)
            {
                ITexture2D background = context.CapturedBackground!;
                state.UpdateClampTexture(bindings, 4, background);
                state.UpdateClampTexture(bindings, 5, context.OpaquePosition!);
                for (int i = 0; i < 4; i++)
                    state.UpdateClampTexture(bindings, 6 + i, context.DownsampledBackground?[i] ?? background);
            }

            var ubo = new TransparentMaterialUBO
            {
                Model = worldMatrix,
                View = context.ViewMatrix,
                Projection = context.ProjectionMatrix,
                CameraPosition = new Vector4(context.CameraPosition, 1.0f),
                BaseColor = Color.ToLinearPremultiplied(),
                AmbientColor = new Vector4(context.AmbientColor, 1.0f),
                Opacity = Opacity,
                IndexOfRefraction = IndexOfRefraction,
                Roughness = Roughness,
                Thickness = Thickness,
                HasTexture = hasTexture,
                EnvironmentIntensity = hasEnvironment ? context.EnvironmentIntensity : 0f,
                Lights = LightsBufferData.FromLights(context.Lights),
            };

            state.DrawBindings.UploadAndBind(bindings, in ubo, renderPass, state.Pipeline);
        }

        partial void PostDispose(bool disposing)
        {
            IsPipelineInitialized = false;
            _pipelineRenderPass = null;
            foreach (MaterialPipelineState state in _pipelineStates)
                state.Dispose();
        }

        /// <summary>
        /// Uniform buffer object for transparent material (forward rendering).
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct TransparentMaterialUBO
        {
            public Matrix4x4 Model; // 64 bytes
            public Matrix4x4 View; // 64 bytes
            public Matrix4x4 Projection; // 64 bytes
            public Vector4 CameraPosition; // 16 bytes
            public Vector4 BaseColor; // 16 bytes
            public Vector4 AmbientColor; // 16 bytes
            public float Opacity; // 4 bytes
            public float IndexOfRefraction; // 4 bytes
            public float Roughness; // 4 bytes

            // 4 bytes, bit flags: 1=color map, 2=the map is the part's, whose alpha is coverage, 4=and is always read
            // where the part covers the pixel, 8=environment maps, 16=smaller copies of the background
            public int HasTexture;
            public float EnvironmentIntensity;
            public float Thickness;
            private int _pad1;
            private int _pad2;
            public LightsBufferData Lights;
        }

        // Both stages bind this block at descriptor binding 0, so they must declare the same fields in
        // the same order as TransparentMaterialUBO.
        private static string MaterialUboSource => $$"""
            {{LightingShaderSource.LightTypes}}
            {{LightingShaderSource.LightStruct}}
            layout(binding = 0) uniform MaterialUBO {
                mat4 model;
                mat4 view;
                mat4 projection;
                vec4 cameraPosition;
                vec4 baseColor;
                vec4 ambientColor;
                float opacity;
                float ior;
                float roughness;
                int hasTexture;
                float environmentIntensity;
                float thickness;
                int _pad1;
                int _pad2;
                int lightCount;
                int _pad4;
                int _pad5;
                int _pad6;
                Light lights[MAX_LIGHTS];
            } material;
            """;

        /// <summary>
        /// Vertex shader for transparent forward rendering.
        /// </summary>
        private static string VertexShaderSource => $$"""
            #version 450

            layout(location = 0) in vec3 inPosition;
            layout(location = 1) in vec3 inNormal;
            layout(location = 2) in vec2 inTexCoord;
            layout(location = 3) in vec4 inTangent;

            {{MaterialUboSource}}

            layout(location = 0) out vec3 fragWorldPos;
            layout(location = 1) out vec3 fragNormal;
            layout(location = 2) out vec2 fragTexCoord;
            layout(location = 3) centroid out vec2 fragCoveredTexCoord;

            void main() {
                vec4 worldPos = material.model * vec4(inPosition, 1.0);
                gl_Position = material.projection * material.view * worldPos;

                fragWorldPos = worldPos.xyz;
                fragNormal = mat3(transpose(inverse(material.model))) * inNormal;
                fragTexCoord = inTexCoord;
                fragCoveredTexCoord = inTexCoord;
            }
            """;

        /// <summary>
        /// Fragment shader for transparent forward rendering with fresnel effect.
        /// </summary>
        private static string FragmentShaderSource(int variant) => $$"""
            #version 450
            #define DOUBLE_SIDED {{((variant & DoubleSidedVariantBit) != 0 ? 1 : 0)}}
            #define REFRACTING {{((variant & RefractingVariantBit) != 0 ? 1 : 0)}}
            #define MULTISAMPLED_POSITION {{((variant & MultisampledPositionVariantBit) != 0 ? 1 : 0)}}

            layout(location = 0) in vec3 fragWorldPos;
            layout(location = 1) in vec3 fragNormal;
            layout(location = 2) in vec2 fragTexCoord;
            layout(location = 3) centroid in vec2 fragCoveredTexCoord;

            {{MaterialUboSource}}

            layout(binding = 1) uniform sampler2D colorMap;
            layout(binding = 2) uniform samplerCubeArray environmentPrefiltered;
            layout(binding = 3) uniform samplerCube environmentIrradiance;

            #if REFRACTING
            layout(binding = 4) uniform sampler2D backgroundTexture;
            #if MULTISAMPLED_POSITION
            layout(binding = 5) uniform sampler2DMS gPosition;
            #else
            layout(binding = 5) uniform sampler2D gPosition;
            #endif
            layout(binding = 6) uniform sampler2D backgroundQuarter;
            layout(binding = 7) uniform sampler2D backgroundSixteenth;
            layout(binding = 8) uniform sampler2D nearestQuarter;
            layout(binding = 9) uniform sampler2D nearestSixteenth;

            bool isNearer(vec4 opaque, float depth) {
                return opaque.a >= 0.5 && -(material.view * vec4(opaque.xyz, 1.0)).z < depth;
            }

            bool opaqueIsNearer(ivec2 pixel, float depth) {
                pixel = clamp(pixel, ivec2(0), textureSize(backgroundTexture, 0) - 1);
            #if MULTISAMPLED_POSITION
                // The background is the average of the samples, so one of them is enough.
                int count = textureSamples(gPosition);
                for (int i = 0; i < count; i++) {
                    if (isNearer(texelFetch(gPosition, pixel, i), depth)) return true;
                }
                return false;
            #else
                return isNearer(texelFetch(gPosition, pixel, 0), depth);
            #endif
            }

            // The same for all pixels that filtering at a position reads.
            bool opaqueIsNearerAround(vec2 uv, float depth) {
                ivec2 origin = ivec2(floor(uv * vec2(textureSize(backgroundTexture, 0)) - 0.5));
                return opaqueIsNearer(origin, depth) || opaqueIsNearer(origin + ivec2(1, 0), depth)
                    || opaqueIsNearer(origin + ivec2(0, 1), depth) || opaqueIsNearer(origin + ivec2(1, 1), depth);
            }

            // The depth of the nearest opaque surface in the texels that filtering at a position reads.
            float nearestOpaque(sampler2D nearest, vec2 position) {
                ivec2 last = textureSize(nearest, 0) - 1;
                ivec2 origin = ivec2(floor(position - 0.5));
                float depth = texelFetch(nearest, clamp(origin, ivec2(0), last), 0).r;
                depth = min(depth, texelFetch(nearest, clamp(origin + ivec2(1, 0), ivec2(0), last), 0).r);
                depth = min(depth, texelFetch(nearest, clamp(origin + ivec2(0, 1), ivec2(0), last), 0).r);
                return min(depth, texelFetch(nearest, clamp(origin + ivec2(1, 1), ivec2(0), last), 0).r);
            }

            // The coarsest level up to the given one that mixes in nothing nearer than the surface.
            float usableLevel(vec2 uv, float level, float depth) {
                vec2 position = uv * vec2(textureSize(backgroundTexture, 0));
                if (level > 1.0) {
                    if (nearestOpaque(nearestSixteenth, position / 16.0) >= depth) return level;
                    level = 1.0;
                }
                return level > 0.0 && nearestOpaque(nearestQuarter, position / 4.0) >= depth ? level : 0.0;
            }

            // Level 1 and 2 hold the background at a quarter and a sixteenth of the size, rounded up.
            vec4 backgroundAtLevel(vec2 uv, float level) {
                vec2 size = vec2(textureSize(backgroundTexture, 0));
                vec4 quarter = texture(backgroundQuarter, uv * size / (vec2(textureSize(backgroundQuarter, 0)) * 4.0));
                if (level <= 1.0)
                    return mix(texture(backgroundTexture, uv), quarter, level);
                return mix(quarter,
                    texture(backgroundSixteenth, uv * size / (vec2(textureSize(backgroundSixteenth, 0)) * 16.0)), level - 1.0);
            }

            vec4 blurredBackground(vec2 centerUv, vec2 fallbackUv, float radiusHeight, float depth) {
                vec2 size = vec2(textureSize(backgroundTexture, 0));
                if (radiusHeight * size.y < 1.0)
                    return texture(backgroundTexture, centerUv);
                float aspect = size.x / size.y;
                // Read a level as coarse as the distance between the samples, or a fine pattern shows through as grain.
                float spacing = radiusHeight * size.y * 0.35;
                float level = (material.hasTexture & 16) != 0
                    ? clamp(0.5 * log2(max(spacing, 1.0)), 0.0, 2.0)
                    : 0.0;
                vec4 sum = vec4(0.0);
                for (int i = 0; i < 32; i++) {
                    float fi = float(i) + 0.5;
                    float r = sqrt(fi / 32.0) * radiusHeight;
                    float theta = fi * 2.399963229728653;
                    vec2 offset = vec2(cos(theta) / aspect, sin(theta)) * r;
                    vec2 uv = clamp(centerUv + offset, vec2(0.0), vec2(1.0));
                    float usable = usableLevel(uv, level, depth);
                    if (usable == 0.0 && opaqueIsNearer(ivec2(uv * size), depth)) {
                        uv = fallbackUv;
                        usable = usableLevel(uv, level, depth);
                    }
                    sum += backgroundAtLevel(uv, usable);
                }
                return sum / 32.0;
            }
            #endif

            {{MaterialGpuResources.PartColorMapShaderSource}}
            {{LightingShaderSource.LightFunctions}}
            {{LightingShaderSource.EnvironmentFunctions}}

            layout(location = 0) out vec4 outColor;

            // Fresnel-Schlick approximation
            float fresnelSchlick(float cosTheta, float F0) {
                return F0 + (1.0 - F0) * pow(1.0 - cosTheta, 5.0);
            }

            void main() {
                vec3 N = normalize(fragNormal);
                vec3 V = normalize(material.cameraPosition.xyz - fragWorldPos);

            #if DOUBLE_SIDED
                // A mirroring transform reverses the winding but not the normals.
                if (gl_FrontFacing == (determinant(mat3(material.model)) < 0.0)) {
                    N = -N;
                }
            #endif
                
                // Calculate Fresnel base reflectance from IOR
                float F0 = pow((material.ior - 1.0) / (material.ior + 1.0), 2.0);
                
                // Fresnel effect - more reflection at glancing angles
                float NdotV = max(dot(N, V), 0.0);
                float fresnel = fresnelSchlick(NdotV, F0);
                
                // Get base color from texture or uniform
                vec4 texColor = (material.hasTexture & 1) != 0 ? texture(colorMap, fragTexCoord) : vec4(1.0);
                if ((material.hasTexture & 2) != 0) {
                    texColor = partColorMap(colorMap, fragTexCoord, fragCoveredTexCoord, (material.hasTexture & 4) != 0);
                }
                vec4 baseColor = material.baseColor * texColor;
                
                // Ambient lighting
                vec3 ambient = baseColor.rgb * material.ambientColor.rgb;
                if ((material.hasTexture & 8) != 0) {
                    vec4 irradiance = sampleEnvironmentIrradiance(environmentIrradiance, N);
                    ambient = baseColor.rgb * (irradiance.rgb * material.environmentIntensity
                        + material.ambientColor.rgb * (1.0 - irradiance.a));
                }
                
                vec3 diffuse = vec3(0.0);
                vec3 specular = vec3(0.0);
                float shininess = max(2.0 / (material.roughness * material.roughness + 0.001) - 2.0, 1.0);
                for (int i = 0; i < material.lightCount && i < MAX_LIGHTS; i++) {
                    LightSample lightSample = sampleLight(material.lights[i], fragWorldPos);
                    float NdotL = dot(N, lightSample.direction);
                    if (NdotL <= 0.0) continue;

                    diffuse += baseColor.rgb * lightSample.radiance * NdotL;
                    vec3 H = normalize(V + lightSample.direction);
                    float NdotH = max(dot(N, H), 0.0);
                    specular += lightSample.radiance * pow(NdotH, shininess) * fresnel * NdotL;
                }
                
                vec3 reflection = vec3(0.0);
                if ((material.hasTexture & 8) != 0) {
                    float roughness = max(material.roughness, 0.04);
                    vec3 reflected = sampleEnvironmentReflection(
                        environmentPrefiltered, V, N, roughness);
                    vec2 brdf = environmentBrdf(roughness, NdotV);
                    reflection = reflected * (F0 * brdf.x + brdf.y) * material.environmentIntensity;
                }

                // Premultiplied, as the pass blends: the surface's own color fades with the opacity, a highlight does not.
                float coverage = mix(material.opacity, 1.0, fresnel * 0.5);
            #if REFRACTING
                float scale = pow(abs(determinant(mat3(material.model))), 1.0 / 3.0);
                float thickness = material.thickness * scale;
                // The view rays of an orthographic camera are parallel.
                vec3 toCamera = material.projection[3][3] == 1.0
                    ? normalize(vec3(material.view[0][2], material.view[1][2], material.view[2][2]))
                    : V;
                vec3 refracted = refract(-toCamera, N, 1.0 / material.ior);
                vec3 exitPoint = fragWorldPos + refracted * thickness;

                vec4 viewFrom = material.view * vec4(fragWorldPos, 1.0);
                vec4 viewTo = material.view * vec4(exitPoint, 1.0);
                vec4 clipFrom = material.projection * viewFrom;
                vec4 clipTo = material.projection * viewTo;

                vec2 backgroundSize = vec2(textureSize(backgroundTexture, 0));
                vec2 uv0 = gl_FragCoord.xy / backgroundSize;
                vec2 uv1 = uv0;
                float fragDepth = -viewFrom.z;
                if (viewTo.z < 0.0) {
                    vec2 screenFrom = clipFrom.xy / clipFrom.w * 0.5 + 0.5;
                    vec2 screenTo = clipTo.xy / clipTo.w * 0.5 + 0.5;
                    uv1 = clamp(uv0 + (screenTo - screenFrom), vec2(0.0), vec2(1.0));
                    if (opaqueIsNearerAround(uv1, fragDepth))
                        uv1 = uv0;
                }

                vec4 unrefracted = texture(backgroundTexture, uv0);
                vec4 behind = unrefracted;
                if (baseColor.a > 0.0) {
                    float unitInHeight = 0.5 * abs(material.projection[1][1]) / clipFrom.w;
                    float radiusHeight = min(
                        0.5 * material.roughness * material.roughness * thickness * unitInHeight, 0.1);
                    vec4 blurred = blurredBackground(uv1, uv0, radiusHeight, fragDepth);
                    behind = mix(unrefracted, blurred, baseColor.a);
                }

                vec3 surface = (ambient + diffuse) * coverage + (specular + reflection) * baseColor.a;
                float alpha = coverage * baseColor.a;
                outColor = vec4(surface + behind.rgb * (1.0 - alpha), alpha + behind.a * (1.0 - alpha));
                // A hole shows what is behind it, also the far side of the same mesh.
                if (baseColor.a <= 0.0) {
                    discard;
                }
            #else
                outColor = vec4((ambient + diffuse) * coverage + (specular + reflection) * baseColor.a, coverage * baseColor.a);
            #endif
            }
            """;
    }
}
