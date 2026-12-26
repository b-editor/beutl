using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Resolves, Y-flips, and linearizes scene depth into a top-down <see cref="TextureFormat.R32Float"/> texture
/// for 2D filter effects and camera depth of field. Far-plane clear pixels are encoded as <c>0.0</c>.
/// </summary>
internal sealed class DepthExportPass(IGraphicsContext context, IShaderCompiler shaderCompiler, ITexture2D sourceDepth)
    : GraphicsNode3D(context, shaderCompiler)
{
    private IPipeline3D? _resolvePipeline;
    private IDescriptorSet? _resolveDescriptors;
    private ISampler? _depthSampler;
    private ITexture2D? _depthAttachment;

    private IPipeline3D? _cardPipeline;
    private MaterialDrawBindingPool? _cardDrawBindings;
    private ISampler? _cardSampler;
    private ITexture2D? _defaultWhiteTexture;

    public ITexture2D? OutputTexture { get; private set; }

    protected override void OnInitialize(int width, int height)
    {
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);
        OutputTexture = Context.CreateTexture2D(width, height, TextureFormat.R32Float);
        _depthAttachment = Context.CreateTexture2D(width, height, TextureFormat.Depth32Float);
        RenderPass = Context.CreateRenderPass3D([TextureFormat.R32Float], TextureFormat.Depth32Float);
        Framebuffer = Context.CreateFramebuffer3D(RenderPass, [OutputTexture], _depthAttachment);

        PipelineOptions options = PipelineOptions.Fullscreen;
        options.DepthTestEnabled = true;
        options.DepthWriteEnabled = true;
        options.DepthCompare = CompareFunction.Always;
        string fragmentShader = sourceDepth.SampleCount > 1 ? MultisampleFragmentShader : SingleSampleFragmentShader;
        (_resolvePipeline, _resolveDescriptors) = CreateSingleTexturePipeline(VertexShader, fragmentShader, options);
        _depthSampler = Context.CreateSampler(SamplerFilter.Nearest, SamplerFilter.Nearest);
        _resolveDescriptors.UpdateTexture(0, sourceDepth, _depthSampler);
    }

    protected override void OnResize(int width, int height)
    {
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);
        BeginReplacingResources();
        OnDispose();
        OnInitialize(width, height);
    }

    public void Execute(
        Camera3D.Resource camera,
        float aspectRatio,
        IReadOnlyList<TransparentObjectEntry> transparentObjects,
        CompositionContext compositionContext,
        float surfaceDensity
    )
    {
        if (Framebuffer == null || RenderPass == null || _resolvePipeline == null || _resolveDescriptors == null)
            return;

        sourceDepth.PrepareForSampling();

        bool isOrthographic = camera is OrthographicCamera.Resource;
        var push = new DepthExportPushConstants
        {
            NearPlane = camera.NearPlane,
            FarPlane = camera.FarPlane,
            IsOrthographic = isOrthographic ? 1f : 0f,
            Padding = 0f,
        };

        Span<Color> clearColors = [Colors.Transparent];
        using (UsePass(clearColors, clearDepth: 1.0f))
        {
            RenderPass.BindPipeline(_resolvePipeline);
            RenderPass.BindDescriptorSet(_resolvePipeline, _resolveDescriptors);
            RenderPass.SetPushConstants(push);
            RenderPass.Draw(3);

            DrawCardDepths(camera, aspectRatio, transparentObjects, compositionContext, surfaceDensity, isOrthographic);
        }

        OutputTexture!.PrepareForSampling();
    }

    private void DrawCardDepths(
        Camera3D.Resource camera,
        float aspectRatio,
        IReadOnlyList<TransparentObjectEntry> transparentObjects,
        CompositionContext compositionContext,
        float surfaceDensity,
        bool isOrthographic
    )
    {
        if (transparentObjects.Count == 0)
            return;

        bool hasCards = false;
        for (int i = 0; i < transparentObjects.Count; i++)
        {
            if (transparentObjects[i].Object is DrawableObject3D.Resource)
            {
                hasCards = true;
                break;
            }
        }

        if (!hasCards)
            return;

        EnsureCardPipeline();
        if (_cardPipeline == null || _cardDrawBindings == null || _cardSampler == null)
            return;

        Matrix4x4 viewMatrix = camera.GetViewMatrix();
        Matrix4x4 projectionMatrix = camera.GetProjectionMatrix(aspectRatio);
        var renderContext = new RenderContext3D(
            Context,
            RenderPass!,
            ShaderCompiler,
            viewMatrix,
            projectionMatrix,
            camera.Position,
            Vector3.Zero,
            [],
            compositionContext,
            surfaceDensity
        );

        RenderPass!.BindPipeline(_cardPipeline);
        for (int i = 0; i < transparentObjects.Count; i++)
        {
            TransparentObjectEntry entry = transparentObjects[i];
            if (entry.Object is not DrawableObject3D.Resource card)
                continue;

            if (card.GetPartMaterial(entry.Part) is not UnlitMaterial.Resource unlit || unlit.IsInvisible)
                continue;

            Mesh.Resource? mesh = MeshDrawHelper.Prepare(Context, card.GetPartMesh(entry.Part));
            if (mesh == null)
                continue;

            ITexture2D? colorTex = MaterialGpuResources.ResolveColorMap(renderContext, unlit.ExportColorMap, out _);
            MaterialDrawBindings bindings = _cardDrawBindings.Acquire();
            bindings.Descriptors.UpdateTexture(1, colorTex ?? _defaultWhiteTexture!, _cardSampler);

            float alphaCutoff = unlit.AlphaMode == AlphaMode.Mask ? unlit.AlphaCutoff : 0.5f;
            var ubo = new CardDepthUBO
            {
                Model = entry.WorldMatrix,
                View = viewMatrix,
                Projection = projectionMatrix,
                Params = new Vector4(
                    camera.NearPlane,
                    camera.FarPlane,
                    isOrthographic ? 1f : 0f,
                    unlit.ExportAlphaMultiplier
                ),
                CutoffParams = new Vector4(alphaCutoff, 0f, 0f, 0f),
            };
            _cardDrawBindings.UploadAndBind(bindings, in ubo, RenderPass, _cardPipeline);
            MeshDrawHelper.Draw(RenderPass, mesh);
        }
    }

    private void EnsureCardPipeline()
    {
        if (_cardPipeline != null || RenderPass == null)
            return;

        byte[] vertexSpirv = ShaderCompiler.CompileToSpirv(CardVertexShader, ShaderStage.Vertex);
        byte[] fragmentSpirv = ShaderCompiler.CompileToSpirv(CardFragmentShader, ShaderStage.Fragment);
        DescriptorBinding[] descriptorBindings = MaterialGpuResources.CreateDescriptorBindings(textureCount: 1);

        var options = new PipelineOptions
        {
            DepthTestEnabled = true,
            DepthWriteEnabled = true,
            DepthCompare = CompareFunction.LessOrEqual,
            CullMode = CullMode.None,
            BlendEnabled = false,
        };

        IPipeline3D? cardPipeline = null;
        MaterialDrawBindingPool? cardDrawBindings = null;
        ISampler? cardSampler = null;
        ITexture2D? defaultWhiteTexture = null;
        try
        {
            cardPipeline = Context.CreatePipeline3D(
                RenderPass,
                vertexSpirv,
                fragmentSpirv,
                descriptorBindings,
                Vertex3D.GetVertexInputDescription(),
                options
            );
            cardDrawBindings = MaterialDrawBindingPool.Create<CardDepthUBO>(Context, cardPipeline, 1);
            cardSampler = MaterialGpuResources.CreateLinearClampSampler(Context);
            defaultWhiteTexture = MaterialGpuResources.Create1x1Texture(Context, [255, 255, 255, 255]);

            _cardPipeline = cardPipeline;
            _cardDrawBindings = cardDrawBindings;
            _cardSampler = cardSampler;
            _defaultWhiteTexture = defaultWhiteTexture;
        }
        catch
        {
            DisposeResources([defaultWhiteTexture, cardSampler, cardDrawBindings, cardPipeline]);
            throw;
        }
    }

    protected override void OnDispose()
    {
        DisposeResources([
            _cardDrawBindings,
            _cardPipeline,
            _cardSampler,
            _defaultWhiteTexture,
            _resolveDescriptors,
            _resolvePipeline,
            _depthSampler,
            Framebuffer,
            RenderPass,
            _depthAttachment,
            OutputTexture,
        ]);
        _cardDrawBindings = null;
        _cardPipeline = null;
        _cardSampler = null;
        _defaultWhiteTexture = null;
        _resolveDescriptors = null;
        _resolvePipeline = null;
        _depthSampler = null;
        Framebuffer = null;
        RenderPass = null;
        _depthAttachment = null;
        OutputTexture = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DepthExportPushConstants
    {
        public float NearPlane;
        public float FarPlane;
        public float IsOrthographic;
        public float Padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CardDepthUBO
    {
        public Matrix4x4 Model;
        public Matrix4x4 View;
        public Matrix4x4 Projection;
        public Vector4 Params;
        public Vector4 CutoffParams;
    }

    private const string VertexShader = """
        #version 450

        void main() {
            vec2 positions[3] = vec2[](vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
            gl_Position = vec4(positions[gl_VertexIndex], 0.0, 1.0);
        }
        """;

    private const string LinearizeHelper = """
        float linearizeDepth(float z, float nearPlane, float farPlane, float isOrthographic) {
            if (z >= 1.0) return 0.0;
            if (isOrthographic != 0.0) {
                return nearPlane + z * (farPlane - nearPlane);
            }
            return (nearPlane * farPlane) / max(farPlane - z * (farPlane - nearPlane), 1e-6);
        }
        """;

    private const string SingleSampleFragmentShader = $$"""
        #version 450
        layout(binding = 0) uniform sampler2D sceneDepth;
        layout(push_constant) uniform PushConstants {
            float nearPlane;
            float farPlane;
            float isOrthographic;
            float padding;
        } pc;
        layout(location = 0) out float outDepth;

        {{LinearizeHelper}}

        void main() {
            ivec2 size = textureSize(sceneDepth, 0);
            ivec2 pixel = clamp(ivec2(int(gl_FragCoord.x), size.y - 1 - int(gl_FragCoord.y)), ivec2(0), size - 1);
            float z = texelFetch(sceneDepth, pixel, 0).r;
            gl_FragDepth = z;
            outDepth = linearizeDepth(z, pc.nearPlane, pc.farPlane, pc.isOrthographic);
        }
        """;

    private const string MultisampleFragmentShader = $$"""
        #version 450
        layout(binding = 0) uniform sampler2DMS sceneDepth;
        layout(push_constant) uniform PushConstants {
            float nearPlane;
            float farPlane;
            float isOrthographic;
            float padding;
        } pc;
        layout(location = 0) out float outDepth;

        {{LinearizeHelper}}

        void main() {
            ivec2 size = textureSize(sceneDepth);
            ivec2 pixel = clamp(ivec2(int(gl_FragCoord.x), size.y - 1 - int(gl_FragCoord.y)), ivec2(0), size - 1);
            float nearestDepth = 1.0;
            int count = textureSamples(sceneDepth);
            for (int i = 0; i < count; i++) {
                nearestDepth = min(nearestDepth, texelFetch(sceneDepth, pixel, i).r);
            }
            gl_FragDepth = nearestDepth;
            outDepth = linearizeDepth(nearestDepth, pc.nearPlane, pc.farPlane, pc.isOrthographic);
        }
        """;

    private const string CardVertexShader = """
        #version 450

        layout(location = 0) in vec3 inPosition;
        layout(location = 1) in vec3 inNormal;
        layout(location = 2) in vec2 inTexCoord;
        layout(location = 3) in vec4 inTangent;

        layout(binding = 0) uniform CardDepthUBO {
            mat4 model;
            mat4 view;
            mat4 projection;
            vec4 params;
        } card;

        layout(location = 0) out vec2 fragTexCoord;

        void main() {
            vec4 clip = card.projection * card.view * card.model * vec4(inPosition, 1.0);
            clip.y = -clip.y;
            gl_Position = clip;
            fragTexCoord = inTexCoord;
        }
        """;

    private const string CardFragmentShader = $$"""
        #version 450

        layout(location = 0) in vec2 fragTexCoord;

        layout(binding = 0) uniform CardDepthUBO {
            mat4 model;
            mat4 view;
            mat4 projection;
            vec4 params;
            vec4 cutoffParams;
        } card;

        layout(binding = 1) uniform sampler2D colorMap;

        layout(location = 0) out float outDepth;

        {{LinearizeHelper}}

        void main() {
            vec4 texel = texture(colorMap, fragTexCoord);
            if (texel.a * card.params.w < card.cutoffParams.x) {
                discard;
            }
            float z = gl_FragCoord.z;
            if (z >= 1.0) {
                discard;
            }
            outDepth = linearizeDepth(z, card.params.x, card.params.y, card.params.z);
        }
        """;
}
