using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Materials;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Gizmo pass for rendering 3D manipulation gizmos.
/// Renders directly to the lighting pass output texture, over the scene, depth testing only against itself.
/// </summary>
public sealed class GizmoPass : GraphicsNode3D
{
    private readonly ITexture2D _depthTexture;
    private ITexture2D? _colorTexture;
    private IRenderPass3D? _clearRenderPass;
    private IFramebuffer3D? _clearFramebuffer;
    private IPipeline3D? _clearPipeline;
    private IDescriptorSet? _clearDescriptorSet;

    private IPipeline3D? _pipeline;
    private IDescriptorSet? _descriptorSet;
    private IBuffer? _uniformBuffer;

    // Gizmo geometry buffers
    private IBuffer? _translateVertexBuffer;
    private IBuffer? _translateIndexBuffer;
    private int _translateIndexCount;

    private IBuffer? _rotateVertexBuffer;
    private IBuffer? _rotateIndexBuffer;
    private int _rotateIndexCount;

    private IBuffer? _scaleVertexBuffer;
    private IBuffer? _scaleIndexBuffer;
    private int _scaleIndexCount;

    private IBuffer? _markerVertexBuffer;
    private IBuffer? _markerIndexBuffer;
    private int _markerIndexCount;

    private IBuffer? _pointLightVertexBuffer;
    private IBuffer? _pointLightIndexBuffer;
    private int _pointLightIndexCount;

    private IBuffer? _spotLightVertexBuffer;
    private IBuffer? _spotLightIndexBuffer;
    private int _spotLightIndexCount;

    private IBuffer? _directionalLightVertexBuffer;
    private IBuffer? _directionalLightIndexBuffer;
    private int _directionalLightIndexCount;

    private bool _geometryInitialized;

    public GizmoPass(IGraphicsContext context, IShaderCompiler shaderCompiler, ITexture2D depthTexture)
        : base(context, shaderCompiler)
    {
        _depthTexture = depthTexture ?? throw new ArgumentNullException(nameof(depthTexture));
    }

    /// <summary>
    /// Gets the color texture the gizmos are drawn onto. The renderer does not read it: it hands that texture on itself.
    /// </summary>
    public ITexture2D? OutputTexture => _colorTexture;

    /// <summary>
    /// Sets the color texture to render gizmos onto.
    /// </summary>
    public void SetColorTexture(ITexture2D colorTexture)
    {
        if (_colorTexture == colorTexture)
            return;

        _colorTexture = colorTexture;

        if (RenderPass != null && _colorTexture != null)
        {
            Framebuffer?.Dispose();
            Framebuffer = Context.CreateFramebuffer3D(RenderPass, [_colorTexture], _depthTexture);
        }

        if (_clearRenderPass != null && _colorTexture != null)
        {
            _clearFramebuffer?.Dispose();
            _clearFramebuffer = Context.CreateFramebuffer3D(_clearRenderPass, [_colorTexture], _depthTexture);
        }
    }

    protected override void OnInitialize(int width, int height)
    {
        CreateGizmoResources();
        InitializeGeometry();
    }

    protected override void OnResize(int width, int height)
    {
        // The renderer makes new passes for a new size, and the color and depth textures are not this pass's own.
    }

    private void CreateGizmoResources()
    {
        // Dispose old resources
        _pipeline?.Dispose();
        _descriptorSet?.Dispose();
        _uniformBuffer?.Dispose();
        Framebuffer?.Dispose();
        Framebuffer = null;
        _clearDescriptorSet?.Dispose();
        _clearDescriptorSet = null;
        _clearPipeline?.Dispose();
        _clearPipeline = null;
        _clearFramebuffer?.Dispose();
        _clearFramebuffer = null;
        _clearRenderPass?.Dispose();
        _clearRenderPass = null;
        RenderPass?.Dispose();

        // Create render pass (single color attachment with depth)
        // Color is loaded to draw over the scene. Depth is cleared so the gizmo stays visible inside the
        // object it is attached to, while its own handles still occlude each other. This is the last pass to
        // use the shared depth buffer in a frame.
        RenderPass = CreateAttachmentPass(
            [TextureFormat.RGBA16Float],
            TextureFormat.Depth32Float,
            _depthTexture.SampleCount,
            AttachmentLoadOp.Load,
            AttachmentLoadOp.Clear
        );

        _uniformBuffer = MaterialGpuResources.CreateUniformBuffer<GizmoUBO>(Context);

        var vertexSpirv = ShaderCompiler.CompileToSpirv(GizmoVertexShader, ShaderStage.Vertex);
        var fragmentSpirv = ShaderCompiler.CompileToSpirv(GizmoFragmentShader, ShaderStage.Fragment);

        var descriptorBindings = new DescriptorBinding[]
        {
            new(0, DescriptorType.UniformBuffer, 1, ShaderStage.Vertex),
        };

        _pipeline = Context.CreatePipeline3D(
            RenderPass!,
            vertexSpirv,
            fragmentSpirv,
            descriptorBindings,
            GizmoVertex.GetVertexInputDescription()
        );

        var poolSizes = new DescriptorPoolSize[] { new(DescriptorType.UniformBuffer, 1) };

        _descriptorSet = Context.CreateDescriptorSet(_pipeline, poolSizes);
        _descriptorSet.UpdateBuffer(0, _uniformBuffer);
    }

    private void InitializeGeometry()
    {
        if (_geometryInitialized)
            return;

        GizmoMesh.CreateTranslateGizmo(out var translateVertices, out var translateIndices);
        _translateVertexBuffer = CreateVertexBuffer(translateVertices);
        _translateIndexBuffer = CreateIndexBuffer(translateIndices);
        _translateIndexCount = translateIndices.Length;

        GizmoMesh.CreateRotateGizmo(out var rotateVertices, out var rotateIndices);
        _rotateVertexBuffer = CreateVertexBuffer(rotateVertices);
        _rotateIndexBuffer = CreateIndexBuffer(rotateIndices);
        _rotateIndexCount = rotateIndices.Length;

        GizmoMesh.CreateScaleGizmo(out var scaleVertices, out var scaleIndices);
        _scaleVertexBuffer = CreateVertexBuffer(scaleVertices);
        _scaleIndexBuffer = CreateIndexBuffer(scaleIndices);
        _scaleIndexCount = scaleIndices.Length;

        GizmoMesh.CreateSelectionMarker(out var markerVertices, out var markerIndices);
        _markerVertexBuffer = CreateVertexBuffer(markerVertices);
        _markerIndexBuffer = CreateIndexBuffer(markerIndices);
        _markerIndexCount = markerIndices.Length;

        GizmoMesh.CreatePointLightMarker(out var pointLightVertices, out var pointLightIndices);
        _pointLightVertexBuffer = CreateVertexBuffer(pointLightVertices);
        _pointLightIndexBuffer = CreateIndexBuffer(pointLightIndices);
        _pointLightIndexCount = pointLightIndices.Length;

        GizmoMesh.CreateSpotLightMarker(out var spotLightVertices, out var spotLightIndices);
        _spotLightVertexBuffer = CreateVertexBuffer(spotLightVertices);
        _spotLightIndexBuffer = CreateIndexBuffer(spotLightIndices);
        _spotLightIndexCount = spotLightIndices.Length;

        GizmoMesh.CreateDirectionalLightMarker(out var directionalLightVertices, out var directionalLightIndices);
        _directionalLightVertexBuffer = CreateVertexBuffer(directionalLightVertices);
        _directionalLightIndexBuffer = CreateIndexBuffer(directionalLightIndices);
        _directionalLightIndexCount = directionalLightIndices.Length;

        _geometryInitialized = true;
    }

    private IBuffer CreateVertexBuffer(GizmoVertex[] vertices)
    {
        var size = (ulong)(Marshal.SizeOf<GizmoVertex>() * vertices.Length);
        var buffer = Context.CreateBuffer(
            size,
            BufferUsage.VertexBuffer,
            MemoryProperty.HostVisible | MemoryProperty.HostCoherent
        );
        buffer.Upload(new ReadOnlySpan<GizmoVertex>(vertices));
        return buffer;
    }

    private IBuffer CreateIndexBuffer(uint[] indices)
    {
        var size = (ulong)(sizeof(uint) * indices.Length);
        var buffer = Context.CreateBuffer(
            size,
            BufferUsage.IndexBuffer,
            MemoryProperty.HostVisible | MemoryProperty.HostCoherent
        );
        buffer.Upload(new ReadOnlySpan<uint>(indices));
        return buffer;
    }

    /// <summary>
    /// Executes the gizmo pass.
    /// </summary>
    public void Execute(
        Camera.Camera3D.Resource camera,
        Object3D.Resource? gizmoTarget,
        Vector3 position,
        Quaternion orientation,
        GizmoMode gizmoMode,
        float aspectRatio,
        bool clearColor = false
    ) =>
        Execute(
            camera,
            gizmoTarget,
            position,
            orientation,
            gizmoMode,
            gizmoMode == GizmoMode.Translate ? GizmoSpace.World : GizmoSpace.Local,
            aspectRatio,
            clearColor,
            secondaryMarkerPositions: null
        );

    /// <summary>
    /// Executes the gizmo pass with explicit coordinate space and optional multi-select marker positions.
    /// </summary>
    public void Execute(
        Camera.Camera3D.Resource camera,
        Object3D.Resource? gizmoTarget,
        Vector3 position,
        Quaternion orientation,
        GizmoMode gizmoMode,
        GizmoSpace gizmoSpace,
        float aspectRatio,
        bool clearColor = false,
        IReadOnlyList<Vector3>? secondaryMarkerPositions = null
    ) =>
        Execute(
            camera,
            gizmoTarget,
            position,
            orientation,
            gizmoMode,
            gizmoSpace,
            aspectRatio,
            clearColor,
            secondaryMarkerPositions,
            lightMarkers: null,
            selectedLightId: null
        );

    internal void Execute(
        Camera.Camera3D.Resource camera,
        Object3D.Resource? gizmoTarget,
        Vector3 position,
        Quaternion orientation,
        GizmoMode gizmoMode,
        GizmoSpace gizmoSpace,
        float aspectRatio,
        bool clearColor,
        IReadOnlyList<Vector3>? secondaryMarkerPositions,
        IReadOnlyList<LightMarker>? lightMarkers,
        Guid? selectedLightId
    )
    {
        if (Framebuffer == null || RenderPass == null || _pipeline == null || _descriptorSet == null)
            return;

        bool hasMarkers = lightMarkers is { Count: > 0 };
        bool hasSelectedLight = selectedLightId.HasValue;
        bool hasGizmo = (gizmoTarget != null || hasSelectedLight) && gizmoMode != GizmoMode.None;
        if (!hasGizmo && !hasMarkers)
            return;

        IBuffer? vertexBuffer = null;
        IBuffer? indexBuffer = null;
        int indexCount = 0;

        if (hasGizmo)
        {
            switch (gizmoMode)
            {
                case GizmoMode.Translate:
                    vertexBuffer = _translateVertexBuffer;
                    indexBuffer = _translateIndexBuffer;
                    indexCount = _translateIndexCount;
                    break;
                case GizmoMode.Rotate:
                    vertexBuffer = _rotateVertexBuffer;
                    indexBuffer = _rotateIndexBuffer;
                    indexCount = LightGizmo.HasRollRing(hasSelectedLight, gizmoMode, gizmoSpace)
                        ? _rotateIndexCount
                        : _rotateIndexCount / 3 * 2; // The Z ring is the last of the three.
                    break;
                case GizmoMode.Scale:
                    vertexBuffer = _scaleVertexBuffer;
                    indexBuffer = _scaleIndexBuffer;
                    indexCount = _scaleIndexCount;
                    break;
            }
        }

        bool drawGizmo = hasGizmo && vertexBuffer != null && indexBuffer != null && indexCount > 0;
        if (!drawGizmo && !hasMarkers)
            return;

        var scaleMatrix = Matrix4x4.CreateScale(GizmoHitTester.GetWorldScale(camera, position, aspectRatio));
        Matrix4x4 modelMatrix = Matrix4x4.Identity;
        if (drawGizmo)
        {
            if (GizmoHitTester.ShouldUseLocalOrientation(gizmoMode, gizmoSpace))
            {
                var rotationMatrix = Matrix4x4.CreateFromQuaternion(orientation);
                modelMatrix = scaleMatrix * rotationMatrix * Matrix4x4.CreateTranslation(position);
            }
            else
            {
                modelMatrix = scaleMatrix * Matrix4x4.CreateTranslation(position);
            }
        }

        var ubo = new GizmoUBO { View = camera.GetViewMatrix(), Projection = camera.GetProjectionMatrix(aspectRatio) };
        _uniformBuffer!.Upload(new ReadOnlySpan<GizmoUBO>(ref ubo));

        Span<Color> clearColors = [Colors.Transparent];
        if (clearColor)
        {
            EnsureClearPass();
            _clearRenderPass!.Begin(_clearFramebuffer!, clearColors, 1.0f);
            try
            {
                DrawGizmoGeometry(
                    _clearRenderPass,
                    _clearPipeline!,
                    _clearDescriptorSet!,
                    camera,
                    aspectRatio,
                    drawGizmo ? vertexBuffer : null,
                    drawGizmo ? indexBuffer : null,
                    drawGizmo ? indexCount : 0,
                    modelMatrix,
                    secondaryMarkerPositions,
                    lightMarkers,
                    selectedLightId
                );
            }
            finally
            {
                _clearRenderPass.End();
            }
            return;
        }

        // Begin pass (loadOp is set to Load in CreateGizmoResources, so content is preserved)
        using (UsePass(clearColors, 1.0f))
        {
            DrawGizmoGeometry(
                RenderPass,
                _pipeline,
                _descriptorSet,
                camera,
                aspectRatio,
                drawGizmo ? vertexBuffer : null,
                drawGizmo ? indexBuffer : null,
                drawGizmo ? indexCount : 0,
                modelMatrix,
                secondaryMarkerPositions,
                lightMarkers,
                selectedLightId
            );
        }
    }

    private void DrawGizmoGeometry(
        IRenderPass3D pass,
        IPipeline3D pipeline,
        IDescriptorSet descriptorSet,
        Camera.Camera3D.Resource camera,
        float aspectRatio,
        IBuffer? vertexBuffer,
        IBuffer? indexBuffer,
        int indexCount,
        Matrix4x4 mainModelMatrix,
        IReadOnlyList<Vector3>? secondaryMarkerPositions,
        IReadOnlyList<LightMarker>? lightMarkers,
        Guid? selectedLightId
    )
    {
        pass.BindPipeline(pipeline);
        pass.BindDescriptorSet(pipeline, descriptorSet);

        if (lightMarkers is { Count: > 0 })
            DrawLightMarkers(pass, camera, aspectRatio, lightMarkers, selectedLightId);

        if (
            secondaryMarkerPositions is { Count: > 0 }
            && _markerVertexBuffer is not null
            && _markerIndexBuffer is not null
            && _markerIndexCount > 0
        )
        {
            pass.BindVertexBuffer(_markerVertexBuffer);
            pass.BindIndexBuffer(_markerIndexBuffer);
            for (int i = 0; i < secondaryMarkerPositions.Count; i++)
            {
                Vector3 markerPos = secondaryMarkerPositions[i];
                float markerScale = GizmoHitTester.GetWorldScale(camera, markerPos, aspectRatio);
                var markerPush = new GizmoPushConstants
                {
                    Model = Matrix4x4.CreateScale(markerScale) * Matrix4x4.CreateTranslation(markerPos),
                    Tint = Vector4.One,
                };
                pass.SetPushConstants(markerPush);
                pass.DrawIndexed((uint)_markerIndexCount);
            }
        }

        if (vertexBuffer == null || indexBuffer == null || indexCount <= 0)
            return;

        var mainPush = new GizmoPushConstants { Model = mainModelMatrix, Tint = Vector4.One };
        pass.SetPushConstants(mainPush);
        pass.BindVertexBuffer(vertexBuffer);
        pass.BindIndexBuffer(indexBuffer);
        pass.DrawIndexed((uint)indexCount);
    }

    private void DrawLightMarkers(
        IRenderPass3D pass,
        Camera.Camera3D.Resource camera,
        float aspectRatio,
        IReadOnlyList<LightMarker> markers,
        Guid? selectedLightId
    )
    {
        foreach (LightMarker marker in markers)
        {
            IBuffer? vertexBuffer;
            IBuffer? indexBuffer;
            int indexCount;
            switch (marker.Shape)
            {
                case LightMarkerShape.Point:
                    vertexBuffer = _pointLightVertexBuffer;
                    indexBuffer = _pointLightIndexBuffer;
                    indexCount = _pointLightIndexCount;
                    break;
                case LightMarkerShape.Spot:
                    vertexBuffer = _spotLightVertexBuffer;
                    indexBuffer = _spotLightIndexBuffer;
                    indexCount = _spotLightIndexCount;
                    break;
                case LightMarkerShape.Directional:
                    vertexBuffer = _directionalLightVertexBuffer;
                    indexBuffer = _directionalLightIndexBuffer;
                    indexCount = _directionalLightIndexCount;
                    break;
                default:
                    continue;
            }

            if (vertexBuffer == null || indexBuffer == null || indexCount <= 0)
                continue;

            bool selected = selectedLightId is { } id && marker.Light.GetOriginal()?.Id.Value == id;
            float scale = marker.Scale * (selected ? 1.25f : 1f);
            var model =
                Matrix4x4.CreateScale(scale)
                * Matrix4x4.CreateFromQuaternion(marker.Orientation)
                * Matrix4x4.CreateTranslation(marker.Position);
            Vector3 tint = selected ? GizmoMesh.SelectionMarkerColor : marker.Color;
            var push = new GizmoPushConstants { Model = model, Tint = new Vector4(tint, 1f) };
            pass.SetPushConstants(push);
            pass.BindVertexBuffer(vertexBuffer);
            pass.BindIndexBuffer(indexBuffer);
            pass.DrawIndexed((uint)indexCount);
        }
    }

    private void EnsureClearPass()
    {
        if (
            _clearRenderPass != null
            && _clearFramebuffer != null
            && _clearPipeline != null
            && _clearDescriptorSet != null
        )
            return;

        _clearRenderPass ??= CreateAttachmentPass(
            [TextureFormat.RGBA16Float],
            TextureFormat.Depth32Float,
            _depthTexture.SampleCount,
            AttachmentLoadOp.Clear,
            AttachmentLoadOp.Clear
        );
        _clearFramebuffer ??= Context.CreateFramebuffer3D(_clearRenderPass, [_colorTexture!], _depthTexture);
        if (_clearPipeline == null)
        {
            var vertexSpirv = ShaderCompiler.CompileToSpirv(GizmoVertexShader, ShaderStage.Vertex);
            var fragmentSpirv = ShaderCompiler.CompileToSpirv(GizmoFragmentShader, ShaderStage.Fragment);
            var descriptorBindings = new DescriptorBinding[]
            {
                new(0, DescriptorType.UniformBuffer, 1, ShaderStage.Vertex),
            };
            _clearPipeline = Context.CreatePipeline3D(
                _clearRenderPass,
                vertexSpirv,
                fragmentSpirv,
                descriptorBindings,
                GizmoVertex.GetVertexInputDescription()
            );
        }
        if (_clearDescriptorSet == null)
        {
            var poolSizes = new DescriptorPoolSize[] { new(DescriptorType.UniformBuffer, 1) };
            _clearDescriptorSet = Context.CreateDescriptorSet(_clearPipeline, poolSizes);
            _clearDescriptorSet.UpdateBuffer(0, _uniformBuffer!);
        }
    }

    protected override void OnDispose()
    {
        DisposeResources([
            _descriptorSet,
            _pipeline,
            _clearDescriptorSet,
            _clearPipeline,
            _uniformBuffer,
            _translateVertexBuffer,
            _translateIndexBuffer,
            _rotateVertexBuffer,
            _rotateIndexBuffer,
            _scaleVertexBuffer,
            _scaleIndexBuffer,
            _markerVertexBuffer,
            _markerIndexBuffer,
            _pointLightVertexBuffer,
            _pointLightIndexBuffer,
            _spotLightVertexBuffer,
            _spotLightIndexBuffer,
            _directionalLightVertexBuffer,
            _directionalLightIndexBuffer,
            _clearFramebuffer,
            _clearRenderPass,
            Framebuffer,
            RenderPass,
        ]);
    }

    private static string GizmoVertexShader => """
        #version 450

        layout(location = 0) in vec3 inPosition;
        layout(location = 1) in vec3 inColor;

        layout(binding = 0) uniform GizmoUBO {
            mat4 view;
            mat4 projection;
        } ubo;

        layout(push_constant) uniform GizmoPush {
            mat4 model;
            vec4 tint;
        } pc;

        layout(location = 0) out vec3 fragColor;

        void main() {
            gl_Position = ubo.projection * ubo.view * pc.model * vec4(inPosition, 1.0);
            fragColor = inColor * pc.tint.rgb;
        }
        """;

    private static string GizmoFragmentShader => """
        #version 450

        layout(location = 0) in vec3 fragColor;
        layout(location = 0) out vec4 outColor;

        void main() {
            outColor = vec4(fragColor, 1.0);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct GizmoUBO
    {
        public Matrix4x4 View;
        public Matrix4x4 Projection;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GizmoPushConstants
    {
        public Matrix4x4 Model;
        public Vector4 Tint;
    }
}
