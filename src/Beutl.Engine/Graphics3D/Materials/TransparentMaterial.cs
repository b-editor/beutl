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
    /// Gets the index of refraction for fresnel effect (1.0-2.5).
    /// Higher values increase edge reflection.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TransparentMaterial_IndexOfRefraction), ResourceType = typeof(GraphicsStrings))]
    [Range(1f, 2.5f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> IndexOfRefraction { get; } = Property.CreateAnimatable(1.5f);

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
        private const int EnvironmentFlag = 8;

        private readonly MaterialPipelineState[] _pipelineStates = [new(), new()];
        private IRenderPass3D? _pipelineRenderPass;

        protected internal override IPipeline3D? Pipeline => _pipelineStates[CurrentVariant].Pipeline;

        // Test seam: only the draw-binding reuse tests read this.
        internal MaterialDrawBindingPool? DrawBindings => _pipelineStates[CurrentVariant].DrawBindings;

        private int CurrentVariant => IsDoubleSided ? DoubleSidedVariantBit : 0;

        protected internal override IEnumerable<TextureSource.Resource> EnumerateTextureSources()
        {
            if (ColorMap is not null)
                yield return ColorMap;
        }

        public override bool IsTransparent => true;

        protected internal override bool IsDoubleSided => DoubleSided;

        // Reflections stay visible at zero opacity, but not once the color is fully transparent.
        protected internal override bool IsInvisible => Color.A == 0;

        public override void EnsurePipeline(RenderContext3D context)
        {
            int variant = CurrentVariant;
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

            state.Build<TransparentMaterialUBO>(
                context,
                VertexShaderSource,
                FragmentShaderSource(variant),
                textureCount: 3,
                options,
                [[255, 255, 255, 255]]);
            state.CreateEnvironmentFallbacks(context.GraphicsContext);

            IsPipelineInitialized = true;
        }

        public override void Bind(RenderContext3D context, Object3D.Resource obj, Matrix4x4 worldMatrix)
        {
            int variant = CurrentVariant;
            MaterialPipelineState state = _pipelineStates[variant];
            if (!state.IsBuilt)
                return;

            var renderPass = context.RenderPass;
            var graphicsContext = context.GraphicsContext;

            ITexture2D? colorTex = MaterialGpuResources.ResolveColorMap(context, ColorMap, out bool colorFromPart);
            int hasTexture = (colorTex != null ? 1 : 0) | (colorFromPart ? 2 : 0)
                | (context.ReadsPartColorMapWhereCovered ? 4 : 0);
            ITextureCubeArray? environmentPrefiltered = context.EnvironmentPrefiltered;
            ITextureCube? environmentIrradiance = context.EnvironmentIrradiance;
            bool hasEnvironment = environmentPrefiltered is not null && environmentIrradiance is not null;
            if (hasEnvironment)
                hasTexture |= EnvironmentFlag;

            // Recorded draws must retain immutable bindings until the backend completes them.
            MaterialDrawBindings bindings = state.DrawBindings.Acquire();

            state.UpdateColorMap(graphicsContext, bindings, 1, colorTex, colorFromPart);
            state.UpdateEnvironmentTextures(bindings, environmentPrefiltered, environmentIrradiance);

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
            public Matrix4x4 Model;          // 64 bytes
            public Matrix4x4 View;           // 64 bytes
            public Matrix4x4 Projection;     // 64 bytes
            public Vector4 CameraPosition;   // 16 bytes
            public Vector4 BaseColor;        // 16 bytes
            public Vector4 AmbientColor;     // 16 bytes
            public float Opacity;            // 4 bytes
            public float IndexOfRefraction;  // 4 bytes
            public float Roughness;          // 4 bytes
            // 4 bytes, bit flags: 1=color map, 2=the map is the part's, whose alpha is coverage, 4=and is always read
            // where the part covers the pixel, 8=environment maps
            public int HasTexture;
            public float EnvironmentIntensity;
            private int _pad1;
            private int _pad2;
            private int _pad3;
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
                int _pad1;
                int _pad2;
                int _pad3;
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
            layout(location = 3) out vec3 fragViewDir;
            layout(location = 4) centroid out vec2 fragCoveredTexCoord;

            void main() {
                vec4 worldPos = material.model * vec4(inPosition, 1.0);
                gl_Position = material.projection * material.view * worldPos;

                fragWorldPos = worldPos.xyz;
                fragNormal = mat3(transpose(inverse(material.model))) * inNormal;
                fragTexCoord = inTexCoord;
                fragCoveredTexCoord = inTexCoord;
                fragViewDir = normalize(material.cameraPosition.xyz - worldPos.xyz);
            }
            """;

        /// <summary>
        /// Fragment shader for transparent forward rendering with fresnel effect.
        /// </summary>
        private static string FragmentShaderSource(int variant) => $$"""
            #version 450
            #define DOUBLE_SIDED {{((variant & DoubleSidedVariantBit) != 0 ? 1 : 0)}}

            layout(location = 0) in vec3 fragWorldPos;
            layout(location = 1) in vec3 fragNormal;
            layout(location = 2) in vec2 fragTexCoord;
            layout(location = 3) in vec3 fragViewDir;
            layout(location = 4) centroid in vec2 fragCoveredTexCoord;

            {{MaterialUboSource}}

            layout(binding = 1) uniform sampler2D colorMap;
            layout(binding = 2) uniform samplerCubeArray environmentPrefiltered;
            layout(binding = 3) uniform samplerCube environmentIrradiance;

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
                vec3 V = normalize(fragViewDir);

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
                outColor = vec4((ambient + diffuse) * coverage + (specular + reflection) * baseColor.a, coverage * baseColor.a);
            }
            """;
    }
}
