using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Shadow pass for rendering point light shadow cube maps.
/// Renders 6 faces for omnidirectional shadows.
/// </summary>
public sealed class PointShadowPass : GraphicsNode3D
{
    /// <summary>
    /// Default cube face size for point light shadow maps.
    /// </summary>
    public const int DefaultCubeFaceSize = 1024;

    // Shader sources - outputs linear depth for omnidirectional shadows
    // Push constants: Model (64 bytes) + LightViewProjection (64 bytes) = 128 bytes
    // UBO: LightPos + FarPlane
    private const string PointShadowVertexShader = @"
#version 450

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec3 inNormal;
layout(location = 2) in vec2 inTexCoord;

layout(location = 0) out vec3 fragWorldPos;

layout(push_constant) uniform PushConstants {
    mat4 model;
    mat4 lightViewProjection;
} pc;

void main() {
    vec4 worldPos = pc.model * vec4(inPosition, 1.0);
    fragWorldPos = worldPos.xyz;
    gl_Position = pc.lightViewProjection * worldPos;
}
";

    private const string PointShadowFragmentShader = @"
#version 450

layout(location = 0) in vec3 fragWorldPos;

layout(location = 0) out float outDummy;

layout(binding = 0) uniform LightData {
    vec3 lightPos;
    float farPlane;
} light;

void main() {
    // Output linear distance from light
    float distance = length(fragWorldPos - light.lightPos);
    gl_FragDepth = distance / light.farPlane;
    outDummy = 1.0;
}
";

    private const string PointShadowCutoutVertexShader = @"
#version 450

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec3 inNormal;
layout(location = 2) in vec2 inTexCoord;

layout(location = 0) out vec3 fragWorldPos;
layout(location = 1) out vec2 fragTexCoord;

layout(push_constant) uniform PushConstants {
    mat4 model;
    mat4 lightViewProjection;
} pc;

void main() {
    vec4 worldPos = pc.model * vec4(inPosition, 1.0);
    fragWorldPos = worldPos.xyz;
    fragTexCoord = inTexCoord;
    gl_Position = pc.lightViewProjection * worldPos;
}
";

    private const string PointShadowCutoutFragmentShader = @"
#version 450

layout(location = 0) in vec3 fragWorldPos;
layout(location = 1) in vec2 fragTexCoord;

layout(location = 0) out float outDummy;

layout(binding = 0) uniform CutoutData {
    vec3 lightPos;
    float farPlane;
    vec4 cutout; // x: what the map's alpha is multiplied by, y: the alpha a pixel needs to cast a shadow.
} data;

layout(binding = 1) uniform sampler2D colorMap;

void main() {
    if (data.cutout.x * texture(colorMap, fragTexCoord).a < data.cutout.y) {
        discard;
    }

    float distance = length(fragWorldPos - data.lightPos);
    gl_FragDepth = distance / data.farPlane;
    outDummy = 1.0;
}
";

    [StructLayout(LayoutKind.Sequential)]
    private struct CutoutUBO
    {
        public Vector3 LightPos;
        public float FarPlane;
        public Vector4 Cutout;
    }

    // UBO for light data: 16 bytes (vec3 + float with padding)
    [StructLayout(LayoutKind.Sequential)]
    private struct LightDataUBO
    {
        public Vector3 LightPos;
        public float FarPlane;
    }

    // Cube face directions and up vectors
    private static readonly (Vector3 Direction, Vector3 Up)[] s_cubeFaceDirections =
    [
        (Vector3.UnitX, -Vector3.UnitY),   // +X (Right)
        (-Vector3.UnitX, -Vector3.UnitY),  // -X (Left)
        (Vector3.UnitY, Vector3.UnitZ),    // +Y (Up)
        (-Vector3.UnitY, -Vector3.UnitZ),  // -Y (Down)
        (Vector3.UnitZ, -Vector3.UnitY),   // +Z (Front)
        (-Vector3.UnitZ, -Vector3.UnitY)   // -Z (Back)
    ];

    private readonly ShadowCasterPipelines _pipelines = new(PointShadowCutoutVertexShader, PointShadowCutoutFragmentShader);
    private IDescriptorSet? _descriptorSet;
    private IDescriptorSet? _doubleSidedDescriptorSet;
    private IBuffer? _lightDataBuffer;
    private byte[]? _vertexShaderSpirv;
    private byte[]? _fragmentShaderSpirv;

    // Per-face resources
    private readonly ITexture2D?[] _faceDummyTextures = new ITexture2D?[6];
    private readonly ITexture2D?[] _faceDepthTextures = new ITexture2D?[6];
    private readonly IFramebuffer3D?[] _faceFramebuffers = new IFramebuffer3D?[6];
    private readonly Matrix4x4[] _lightViewMatrices = new Matrix4x4[6];
    private Matrix4x4 _lightProjectionMatrix;
    private Vector3 _lightPosition;
    private float _farPlane;

    /// <summary>The density of the surface being rendered, which decides the size of a drawable color map.</summary>
    internal float SurfaceDensity { get; set; } = 1f;

    // Minimal dummy color attachment format
    private static readonly TextureFormat[] s_shadowPassFormats = [TextureFormat.R8Unorm];

    public PointShadowPass(IGraphicsContext context, IShaderCompiler shaderCompiler)
        : base(context, shaderCompiler)
    {
    }

    /// <summary>Always <see langword="null"/>: the faces are read from the shadow manager's cube array instead.</summary>
    public ITextureCube? ShadowCubeTexture => null;

    /// <summary>
    /// Gets the depth textures for each cube face (for copying to cube array).
    /// </summary>
    internal IReadOnlyList<ITexture2D?> FaceDepthTextures => _faceDepthTextures;

    /// <summary>
    /// Gets the light position for this shadow.
    /// </summary>
    public Vector3 LightPosition => _lightPosition;

    /// <summary>
    /// Gets the far plane distance for depth linearization.
    /// </summary>
    public float FarPlane => _farPlane;

    /// <summary>
    /// Gets the light view matrices for each cube face.
    /// </summary>
    public IReadOnlyList<Matrix4x4> LightViewMatrices => _lightViewMatrices;

    /// <summary>
    /// Gets the light projection matrix (same for all faces).
    /// </summary>
    public Matrix4x4 LightProjectionMatrix => _lightProjectionMatrix;

    protected override void OnInitialize(int width, int height)
    {
        ShadowMapAllocation allocation = PrepareShadowMap(DefaultCubeFaceSize);
        try
        {
            CommitShadowMap(allocation);
        }
        finally
        {
            allocation.Dispose();
        }
        CompileShaders();
        CreatePipeline();
        CreateLightDataBuffer();
    }

    protected override void OnResize(int width, int height)
    {
    }

    /// <summary>
    /// Resizes the shadow cube map to a custom face size.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The face exceeds what the device can make of a cube map or render through a 2D attachment. The
    /// current cube map is kept.
    /// </exception>
    public void ResizeShadowMap(int faceSize)
    {
        ShadowMapAllocation allocation = PrepareShadowMap(faceSize);
        try
        {
            CommitShadowMap(allocation);
        }
        finally
        {
            allocation.Dispose();
        }
    }

    /// <summary>All six faces of a cube shadow map, created before the current faces are replaced.</summary>
    internal sealed class ShadowMapAllocation : IDisposable
    {
        private bool _disposed;
        private bool _transferred;

        internal ShadowMapAllocation(
            IRenderPass3D renderPass,
            bool createdRenderPass,
            ITexture2D?[] dummyTextures,
            ITexture2D?[] depthTextures,
            IFramebuffer3D?[] framebuffers)
        {
            RenderPass = renderPass;
            CreatedRenderPass = createdRenderPass;
            DummyTextures = dummyTextures;
            DepthTextures = depthTextures;
            Framebuffers = framebuffers;
        }

        internal IRenderPass3D RenderPass { get; }
        internal bool CreatedRenderPass { get; }
        internal ITexture2D?[] DummyTextures { get; }
        internal ITexture2D?[] DepthTextures { get; }
        internal IFramebuffer3D?[] Framebuffers { get; }

        internal void MarkTransferred() => _transferred = true;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_transferred) return;
            RenderNode3D.DisposeResources([
                .. Framebuffers, .. DummyTextures, .. DepthTextures,
                CreatedRenderPass ? RenderPass : null]);
        }
    }

    internal ShadowMapAllocation PrepareShadowMap(int faceSize)
    {
        // The extent this pass allocates is the face size, not the width and height Initialize was handed,
        // so the device limit is asked here. Each face is drawn into a 2D attachment and copied into the
        // cube, so it has to fit the cube limit and the attachment limit both. Refuse before allocating, so
        // a refused resize keeps the map it had.
        DeviceExtentLimits.ThrowIfCannotAttachCubeFaces(Context, faceSize);

        var dummyTextures = new ITexture2D?[6];
        var depthTextures = new ITexture2D?[6];
        var framebuffers = new IFramebuffer3D?[6];
        IRenderPass3D? renderPass = null;
        bool createdRenderPass = false;
        try
        {
            if (RenderPass == null)
            {
                renderPass = Context.CreateRenderPass3D(s_shadowPassFormats, TextureFormat.Depth32Float);
                createdRenderPass = true;
            }
            else
            {
                // The pipelines were made for this pass, so a resize keeps it and replaces only the faces.
                renderPass = RenderPass;
            }

            for (int i = 0; i < 6; i++)
            {
                dummyTextures[i] = Context.CreateTexture2D(faceSize, faceSize, TextureFormat.R8Unorm);
                depthTextures[i] = Context.CreateTexture2D(faceSize, faceSize, TextureFormat.Depth32Float);
                framebuffers[i] = Context.CreateFramebuffer3D(
                    renderPass,
                    [dummyTextures[i]!],
                    depthTextures[i]!);
            }

            return new ShadowMapAllocation(renderPass, createdRenderPass, dummyTextures, depthTextures, framebuffers);
        }
        catch (Exception failure)
        {
            try
            {
                RenderNode3D.DisposeResources([
                    .. framebuffers, .. dummyTextures, .. depthTextures,
                    createdRenderPass ? renderPass : null]);
            }
            catch (Exception disposal)
            {
                throw new AggregateException(failure, disposal);
            }

            throw;
        }
    }

    internal void CommitShadowMap(ShadowMapAllocation allocation)
    {
        IDisposable?[] oldResources = [
            .. _faceFramebuffers, .. _faceDummyTextures, .. _faceDepthTextures];

        RenderPass = allocation.RenderPass;
        for (int i = 0; i < 6; i++)
        {
            _faceFramebuffers[i] = allocation.Framebuffers[i];
            _faceDummyTextures[i] = allocation.DummyTextures[i];
            _faceDepthTextures[i] = allocation.DepthTextures[i];
        }
        allocation.MarkTransferred();

        RenderNode3D.DisposeResources(oldResources);
    }

    private void CompileShaders()
    {
        _vertexShaderSpirv = ShaderCompiler.CompileToSpirv(PointShadowVertexShader, ShaderStage.Vertex);
        _fragmentShaderSpirv = ShaderCompiler.CompileToSpirv(PointShadowFragmentShader, ShaderStage.Fragment);
    }

    private void CreatePipeline()
    {
        if (RenderPass == null || _vertexShaderSpirv == null || _fragmentShaderSpirv == null)
            return;

        _descriptorSet?.Dispose();
        _doubleSidedDescriptorSet?.Dispose();

        var descriptorBindings = new DescriptorBinding[]
        {
            new(0, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment)
        };
        _pipelines.Create(Context, RenderPass, _vertexShaderSpirv, _fragmentShaderSpirv, descriptorBindings);

        var poolSizes = new DescriptorPoolSize[]
        {
            new(DescriptorType.UniformBuffer, 1)
        };
        _descriptorSet = Context.CreateDescriptorSet(_pipelines.OneSided!, poolSizes);
        _doubleSidedDescriptorSet = Context.CreateDescriptorSet(_pipelines.DoubleSided!, poolSizes);

        if (_lightDataBuffer != null)
        {
            _descriptorSet.UpdateBuffer(0, _lightDataBuffer);
            _doubleSidedDescriptorSet.UpdateBuffer(0, _lightDataBuffer);
        }
    }

    private void CreateLightDataBuffer()
    {
        _lightDataBuffer?.Dispose();
        _lightDataBuffer = MaterialGpuResources.CreateUniformBuffer<LightDataUBO>(Context);

        _descriptorSet?.UpdateBuffer(0, _lightDataBuffer);
        _doubleSidedDescriptorSet?.UpdateBuffer(0, _lightDataBuffer);
    }

    private void UpdateLightData()
    {
        if (_lightDataBuffer == null)
            return;

        var lightData = new LightDataUBO
        {
            LightPos = _lightPosition,
            FarPlane = _farPlane
        };
        _lightDataBuffer.Upload(new ReadOnlySpan<LightDataUBO>(ref lightData));
    }

    /// <summary>
    /// Sets up the shadow pass for a point light.
    /// </summary>
    public void SetupForPointLight(PointLight3D.Resource light)
    {
        _lightPosition = light.Position;
        _farPlane = light.Range;

        UpdateLightData();

        _lightProjectionMatrix = Matrix4x4.CreatePerspectiveFieldOfView(
            MathF.PI / 2f,  // 90 degrees
            1.0f,           // Square faces
            0.1f,
            _farPlane);

        for (int i = 0; i < 6; i++)
        {
            var (direction, up) = s_cubeFaceDirections[i];
            var target = _lightPosition + direction;
            _lightViewMatrices[i] = Matrix4x4.CreateLookAt(_lightPosition, target, up);
        }
    }

    /// <summary>
    /// Executes the point shadow pass, rendering all 6 cube faces.
    /// </summary>
    public void Execute(IReadOnlyList<Object3D.Resource> objects)
    {
        if (RenderPass == null
            || !_pipelines.IsCreated
            || _descriptorSet == null
            || _doubleSidedDescriptorSet == null)
        {
            return;
        }

        for (int faceIndex = 0; faceIndex < 6; faceIndex++)
        {
            ExecuteFace(faceIndex, objects);
        }
    }

    private void ExecuteFace(int faceIndex, IReadOnlyList<Object3D.Resource> objects)
    {
        var framebuffer = _faceFramebuffers[faceIndex];
        var depthTexture = _faceDepthTextures[faceIndex];
        if (framebuffer == null || depthTexture == null)
            return;

        var lightVP = _lightViewMatrices[faceIndex] * _lightProjectionMatrix;

        Span<Color> clearColors = [new Color(255, 255, 255, 255)];
        RenderPass!.Begin(framebuffer, clearColors);
        try
        {
            _pipelines.ResetBinding();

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
        finally
        {
            RenderPass.End();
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
            var ubo = new CutoutUBO
            {
                LightPos = _lightPosition,
                FarPlane = _farPlane,
                Cutout = cutout.ShaderParameters,
            };
            _pipelines.BindCutout(Context, ShaderCompiler, RenderPass!, doubleSided, map, in ubo);
        }
        else if (_pipelines.Bind(RenderPass!, doubleSided, out IPipeline3D pipeline))
        {
            RenderPass!.BindDescriptorSet(pipeline, doubleSided ? _doubleSidedDescriptorSet! : _descriptorSet!);
        }

        ShadowCasterPipelines.SetPushConstants(RenderPass!, worldMatrix, lightVP);

        MeshDrawHelper.Draw(RenderPass!, meshResource);
    }

    protected override void OnDispose()
    {
        DisposeResources([_pipelines, _descriptorSet,
            _doubleSidedDescriptorSet, _lightDataBuffer, .. _faceFramebuffers,
            .. _faceDummyTextures, .. _faceDepthTextures, RenderPass]);
    }
}
