using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Geometry pass for deferred rendering.
/// Renders objects to the G-Buffer (Position, Normal+Metallic, Albedo+Roughness, Emission+AO, Depth).
/// </summary>
public sealed class GeometryPass : GraphicsNode3D
{
    // G-Buffer formats
    public static readonly TextureFormat[] GBufferFormats =
    [
        TextureFormat.RGBA16Float, // Position
        TextureFormat.RGBA16Float, // Normal + Metallic
        TextureFormat.RGBA8Unorm, // Albedo + Roughness
        TextureFormat.RGBA16Float, // Emission + AO
    ];

    // Default material for objects without a material
    private readonly BasicMaterial _defaultMaterial = new();
    private readonly int _sampleCount;
    private BasicMaterial.Resource? _defaultMaterialResource;

    public GeometryPass(IGraphicsContext context, IShaderCompiler shaderCompiler)
        : this(context, shaderCompiler, 1) { }

    internal GeometryPass(IGraphicsContext context, IShaderCompiler shaderCompiler, int sampleCount)
        : base(context, shaderCompiler)
    {
        _sampleCount = sampleCount;
    }

    /// <summary>
    /// Gets the world position texture (RGBA16F).
    /// </summary>
    public ITexture2D? PositionTexture { get; private set; }

    /// <summary>
    /// Gets the normal + metallic texture (RGBA16F: Normal in RGB, Metallic in A).
    /// </summary>
    public ITexture2D? NormalMetallicTexture { get; private set; }

    /// <summary>
    /// Gets the albedo + roughness texture (RGBA8: Albedo in RGB, Roughness in A).
    /// </summary>
    public ITexture2D? AlbedoRoughnessTexture { get; private set; }

    /// <summary>
    /// Gets the emission + AO texture (RGBA16F: Emission in RGB, AO in A).
    /// </summary>
    public ITexture2D? EmissionAOTexture { get; private set; }

    /// <summary>
    /// Gets the depth texture (D32F).
    /// </summary>
    public ITexture2D? DepthTexture { get; private set; }

    // Test-only count of the opaque parts drawn by the last Execute.
    internal int DrawnPartCount { get; private set; }

    protected override void OnInitialize(int width, int height)
    {
        CreateGBuffer(width, height);
        _defaultMaterialResource = _defaultMaterial.ToResource(new CompositionContext(MediaTime.Zero));
    }

    protected override void OnResize(int width, int height)
    {
        CreateGBuffer(width, height);
    }

    private void CreateGBuffer(int width, int height)
    {
        // This pass allocates the extent it is handed, so the device limit is asked here, before anything
        // is disposed: a refused resize keeps the resources it had.
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);
        BeginReplacingResources();

        DisposeGBuffer();

        PositionTexture = CreateAttachment(width, height, TextureFormat.RGBA16Float, _sampleCount);
        NormalMetallicTexture = CreateAttachment(width, height, TextureFormat.RGBA16Float, _sampleCount);
        AlbedoRoughnessTexture = CreateAttachment(width, height, TextureFormat.RGBA8Unorm, _sampleCount);
        EmissionAOTexture = CreateAttachment(width, height, TextureFormat.RGBA16Float, _sampleCount);
        DepthTexture = CreateAttachment(width, height, TextureFormat.Depth32Float, _sampleCount);

        RenderPass = CreateAttachmentPass(GBufferFormats, TextureFormat.Depth32Float, _sampleCount);
        Framebuffer = Context.CreateFramebuffer3D(
            RenderPass,
            new[] { PositionTexture, NormalMetallicTexture, AlbedoRoughnessTexture, EmissionAOTexture },
            DepthTexture
        );
    }

    /// <summary>
    /// Executes the geometry pass, rendering all objects to the G-Buffer.
    /// </summary>
    public void Execute(
        CompositionContext compositionContext,
        Camera.Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        float aspectRatio,
        IReadOnlyList<LightData> lightDataList,
        Color ambientColor,
        float ambientIntensity,
        float surfaceDensity = 1f
    )
    {
        DrawnPartCount = 0;
        if (Framebuffer == null || RenderPass == null)
            return;

        Matrix4x4 viewMatrix = camera.GetViewMatrix();
        Matrix4x4 projectionMatrix = camera.GetProjectionMatrix(aspectRatio);
        var renderContext3D = new RenderContext3D(
            Context,
            RenderPass,
            ShaderCompiler,
            viewMatrix,
            projectionMatrix,
            camera.Position,
            ambientColor.ToLinearPremultiplied().AsVector3() * ambientIntensity,
            lightDataList,
            compositionContext,
            surfaceDensity
        );
        var frustum = new ViewFrustum(viewMatrix * projectionMatrix);

        // Clear values; Position's alpha 0 marks the background.
        Span<Color> clearColors =
        [
            new Color(0, 0, 0, 0), // Position (black, alpha=0 for invalid background)
            new Color(255, 128, 128, 0), // Normal (0.5,0.5,0 = (0,0,-1)) + Metallic=1
            new Color(0, 0, 0, 0), // Albedo (black) + Roughness=0
            new Color(255, 0, 0, 0), // Emission (none) + AO=1
        ];

        using (UsePass(clearColors))
        {
            Object3DTraversal.ForEachEnabled(objects, (obj, worldMatrix) =>
            {
                // The transparent pass draws the transparent parts.
                for (int part = 0; part < obj.PartCount; part++)
                {
                    if (obj.GetPartMaterial(part)?.IsTransparent == true)
                        continue;

                    Mesh.Resource? mesh = obj.GetPartMesh(part);
                    if (mesh is not { VertexCount: > 0 })
                        continue;

                    if (!frustum.MayContain(mesh.GetBoundingBox(), worldMatrix))
                        continue;

                    MeshDrawHelper.DrawPart(renderContext3D, obj, part, worldMatrix, _defaultMaterialResource);
                    DrawnPartCount++;
                }
            });
        }
    }

    private void DisposeGBuffer()
    {
        DisposeResources([
            Framebuffer,
            RenderPass,
            PositionTexture,
            NormalMetallicTexture,
            AlbedoRoughnessTexture,
            EmissionAOTexture,
            DepthTexture,
        ]);
    }

    protected override void OnDispose()
    {
        DisposeResources([
            _defaultMaterialResource,
            Framebuffer,
            RenderPass,
            PositionTexture,
            NormalMetallicTexture,
            AlbedoRoughnessTexture,
            EmissionAOTexture,
            DepthTexture,
        ]);
    }
}
