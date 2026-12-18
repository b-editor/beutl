using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Shadow pass for rendering directional and spot light shadow maps.
/// </summary>
public sealed class ShadowPass : GraphicsNode3D
{
    /// <summary>
    /// Default shadow map resolution.
    /// </summary>
    public const int DefaultShadowMapSize = 2048;

    private const string ShadowVertexShader = @"
#version 450

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec3 inNormal;
layout(location = 2) in vec2 inTexCoord;

layout(push_constant) uniform PushConstants {
    mat4 model;
    mat4 lightViewProjection;
} pc;

void main() {
    gl_Position = pc.lightViewProjection * pc.model * vec4(inPosition, 1.0);
}
";

    private const string ShadowFragmentShader = @"
#version 450

// Minimal fragment shader - depth is written automatically
// We need a color output for the dummy attachment
layout(location = 0) out float outDummy;

void main() {
    outDummy = 1.0;
}
";

    private const string CutoutVertexShader = @"
#version 450

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec3 inNormal;
layout(location = 2) in vec2 inTexCoord;

layout(location = 0) out vec2 fragTexCoord;

layout(push_constant) uniform PushConstants {
    mat4 model;
    mat4 lightViewProjection;
} pc;

void main() {
    fragTexCoord = inTexCoord;
    gl_Position = pc.lightViewProjection * pc.model * vec4(inPosition, 1.0);
}
";

    private const string CutoutFragmentShader = @"
#version 450

layout(location = 0) in vec2 fragTexCoord;

layout(location = 0) out float outDummy;

layout(binding = 0) uniform CutoutData {
    vec4 cutout; // x: what the map's alpha is multiplied by, y: the alpha a pixel needs to cast a shadow.
} data;

layout(binding = 1) uniform sampler2D colorMap;

void main() {
    if (data.cutout.x * texture(colorMap, fragTexCoord).a < data.cutout.y) {
        discard;
    }

    outDummy = 1.0;
}
";

    [StructLayout(LayoutKind.Sequential)]
    private struct CutoutUBO
    {
        public Vector4 Cutout;
    }

    private readonly ShadowCasterPipelines _pipelines = new(CutoutVertexShader, CutoutFragmentShader);
    private byte[]? _vertexShaderSpirv;
    private byte[]? _fragmentShaderSpirv;

    // Minimal dummy color attachment format
    private static readonly TextureFormat[] ShadowPassFormats = [TextureFormat.R8Unorm];

    public ShadowPass(IGraphicsContext context, IShaderCompiler shaderCompiler)
        : base(context, shaderCompiler)
    {
    }

    /// <summary>The density of the surface being rendered, which decides the size of a drawable color map.</summary>
    internal float SurfaceDensity { get; set; } = 1f;

    /// <summary>The size of the shadow map that initialization makes.</summary>
    internal int MapSize { get; init; } = DefaultShadowMapSize;

    /// <summary>
    /// Gets the shadow depth texture.
    /// </summary>
    public ITexture2D? ShadowDepthTexture { get; private set; }

    /// <summary>
    /// Gets the dummy color texture (required for framebuffer).
    /// </summary>
    public ITexture2D? DummyColorTexture { get; private set; }

    /// <summary>
    /// Gets the light view matrix.
    /// </summary>
    public Matrix4x4 LightViewMatrix { get; private set; }

    /// <summary>
    /// Gets the light projection matrix.
    /// </summary>
    public Matrix4x4 LightProjectionMatrix { get; private set; }

    /// <summary>
    /// Gets the combined light view-projection matrix, View * Projection in System.Numerics order.
    /// </summary>
    public Matrix4x4 LightViewProjection => LightViewMatrix * LightProjectionMatrix;

    protected override void OnInitialize(int width, int height)
    {
        // Shadow pass uses its own size
        CreateShadowMap(MapSize, MapSize);
        CompileShaders();
        CreatePipeline();
    }

    protected override void OnResize(int width, int height)
    {
    }

    /// <summary>
    /// Resizes the shadow map to a custom size.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The size exceeds what the device can attach. The current shadow map is kept.
    /// </exception>
    public void ResizeShadowMap(int size)
    {
        CreateShadowMap(size, size);
    }

    private void CreateShadowMap(int width, int height)
    {
        // The extent this pass allocates is the shadow map size, not the width and height Initialize was
        // handed, so the device limit is asked here. Refuse before disposing, so a refused resize keeps
        // the map it had.
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);

        DisposeShadowMap();

        ShadowDepthTexture = Context.CreateTexture2D(width, height, TextureFormat.Depth32Float);

        DummyColorTexture = Context.CreateTexture2D(width, height, TextureFormat.R8Unorm);

        RenderPass = Context.CreateRenderPass3D(ShadowPassFormats, TextureFormat.Depth32Float);
        Framebuffer = Context.CreateFramebuffer3D(
            RenderPass,
            [DummyColorTexture],
            ShadowDepthTexture);
    }

    private void CompileShaders()
    {
        _vertexShaderSpirv = ShaderCompiler.CompileToSpirv(ShadowVertexShader, ShaderStage.Vertex);
        _fragmentShaderSpirv = ShaderCompiler.CompileToSpirv(ShadowFragmentShader, ShaderStage.Fragment);
    }

    private void CreatePipeline()
    {
        if (RenderPass == null || _vertexShaderSpirv == null || _fragmentShaderSpirv == null)
            return;

        // No descriptor bindings needed - we only use push constants
        _pipelines.Create(Context, RenderPass, _vertexShaderSpirv, _fragmentShaderSpirv, []);
    }

    /// <summary>
    /// Sets up the shadow pass for a directional light.
    /// </summary>
    public void SetupForDirectionalLight(DirectionalLight3D.Resource light, Vector3 sceneCenter, float sceneRadius)
    {
        var direction = LightData.NormalizeDirection(light.Direction);

        var shadowDistance = light.ShadowDistance;
        var lightPosition = sceneCenter - direction * shadowDistance * 0.5f;

        var up = ChooseUp(direction);
        LightViewMatrix = Matrix4x4.CreateLookAt(lightPosition, sceneCenter, up);

        var size = light.ShadowMapSize;
        LightProjectionMatrix = Matrix4x4.CreateOrthographic(size, size, 0.1f, shadowDistance);
    }

    /// <summary>
    /// Sets up the shadow pass for a spot light.
    /// </summary>
    public void SetupForSpotLight(SpotLight3D.Resource light)
    {
        var position = light.Position;
        var direction = LightData.NormalizeDirection(light.Direction);

        var up = ChooseUp(direction);
        var target = position + direction;
        LightViewMatrix = Matrix4x4.CreateLookAt(position, target, up);

        var fovRadians = light.OuterConeAngle * 2f * MathF.PI / 180f;
        fovRadians = Math.Clamp(fovRadians, 0.1f, MathF.PI - 0.1f);
        // The near plane stays in front of the far plane for short ranges.
        float nearPlane = Math.Clamp(light.Range * 0.1f, 0.001f, 1f);
        LightProjectionMatrix = Matrix4x4.CreatePerspectiveFieldOfView(
            fovRadians,
            1.0f,  // Square shadow map
            nearPlane,
            MathF.Max(light.Range, nearPlane * 2));
    }

    /// <summary>
    /// The up vector for a light view along <paramref name="direction"/>. A look-at view needs an up vector that is
    /// not parallel to the view direction, so a light looking (nearly) along Y uses Z.
    /// </summary>
    private static Vector3 ChooseUp(Vector3 direction)
    {
        return Math.Abs(Vector3.Dot(direction, Vector3.UnitY)) > 0.99f
            ? Vector3.UnitZ
            : Vector3.UnitY;
    }

    /// <summary>
    /// Executes the shadow pass for the configured light.
    /// </summary>
    public void Execute(IReadOnlyList<Object3D.Resource> objects)
    {
        if (Framebuffer == null || RenderPass == null || !_pipelines.IsCreated)
            return;

        Span<Color> clearColors = [new Color(255, 255, 255, 255)]; // Dummy color
        using (UsePass(clearColors))
        {
            _pipelines.ResetBinding();

            var lightVP = LightViewProjection;

            Object3DTraversal.ForEachEnabled(objects, (obj, worldMatrix) =>
            {
                // CastShadows is per object; enabled children still traverse a non-casting parent. A part whose
                // material is fully transparent draws nothing, so it casts nothing either.
                for (int part = 0; part < obj.PartCount; part++)
                {
                    if (obj.PartCastsVisibleShadow(part))
                        RenderPart(obj, part, lightVP, worldMatrix);
                }
            });
        }
    }

    private void RenderPart(Object3D.Resource obj, int part, Matrix4x4 lightVP, Matrix4x4 worldMatrix)
    {
        var meshResource = MeshDrawHelper.Prepare(Context, obj.GetPartMesh(part));
        if (meshResource == null)
            return;

        Material3D.Resource? material = obj.GetPartMaterial(part);
        bool doubleSided = material?.IsDoubleSided == true;
        if (obj.GetPartCutout(part) is { } cutout
            && cutout.Map.GetTexture(Context, SurfaceDensity) is { } map)
        {
            var ubo = new CutoutUBO { Cutout = cutout.ShaderParameters };
            _pipelines.BindCutout(Context, ShaderCompiler, RenderPass!, doubleSided, cutout.Repeats, map, in ubo);
        }
        else
        {
            _pipelines.Bind(RenderPass!, doubleSided, out _);
        }

        ShadowCasterPipelines.SetPushConstants(RenderPass!, worldMatrix, lightVP);

        MeshDrawHelper.Draw(RenderPass!, meshResource);
    }

    private void DisposeShadowMap()
    {
        DisposeResources([Framebuffer, RenderPass, ShadowDepthTexture, DummyColorTexture]);
    }

    protected override void OnDispose()
    {
        DisposeResources([_pipelines, Framebuffer, RenderPass, ShadowDepthTexture, DummyColorTexture]);
    }
}
