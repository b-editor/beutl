using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Textures;

namespace Beutl.Graphics3D;

/// <summary>
/// Contains rendering context information for 3D materials.
/// </summary>
public readonly struct RenderContext3D
{
    /// <summary>
    /// Maximum number of lights supported in a single render pass.
    /// </summary>
    public const int MaxLights = 8;

    /// <summary>
    /// Initializes a new instance of the <see cref="RenderContext3D"/> struct.
    /// </summary>
    public RenderContext3D(
        IGraphicsContext graphicsContext,
        IRenderPass3D renderPass,
        IShaderCompiler shaderCompiler,
        Matrix4x4 viewMatrix,
        Matrix4x4 projectionMatrix,
        Vector3 cameraPosition,
        Vector3 ambientColor,
        IReadOnlyList<LightData> lights,
        CompositionContext compositionContext,
        float surfaceDensity = 1f
    )
    {
        GraphicsContext = graphicsContext;
        RenderPass = renderPass;
        ShaderCompiler = shaderCompiler;
        ViewMatrix = viewMatrix;
        ProjectionMatrix = projectionMatrix;
        CameraPosition = cameraPosition;
        AmbientColor = ambientColor;
        Lights = lights;
        CompositionContext = compositionContext;
        SurfaceDensity = surfaceDensity;
    }

    /// <summary>
    /// Gets the graphics context for creating GPU resources.
    /// </summary>
    public IGraphicsContext GraphicsContext { get; }

    /// <summary>
    /// Gets the current render pass.
    /// </summary>
    public IRenderPass3D RenderPass { get; }

    /// <summary>
    /// Gets the shader compiler.
    /// </summary>
    public IShaderCompiler ShaderCompiler { get; }

    /// <summary>
    /// Gets the view transformation matrix.
    /// </summary>
    public Matrix4x4 ViewMatrix { get; }

    /// <summary>
    /// Gets the projection transformation matrix.
    /// </summary>
    public Matrix4x4 ProjectionMatrix { get; }

    /// <summary>
    /// Gets the camera position in world space.
    /// </summary>
    public Vector3 CameraPosition { get; }

    /// <summary>
    /// Gets the ambient light color.
    /// </summary>
    public Vector3 AmbientColor { get; }

    /// <summary>
    /// Gets the list of lights in the scene.
    /// </summary>
    public IReadOnlyList<LightData> Lights { get; }

    /// <summary>
    /// Gets the composition context for texture source rendering.
    /// May be null if not provided during 3D rendering.
    /// </summary>
    public CompositionContext CompositionContext { get; }

    /// <summary>
    /// The surface render density (device px per logical unit), mirroring <see cref="IRenderer3D.SurfaceDensity"/>.
    /// Forwarded to <see cref="Textures.TextureSource.Resource.GetTexture"/> so a re-rasterizable texture source
    /// can rasterize at this density instead of a fixed pixel count.
    /// </summary>
    public float SurfaceDensity { get; }

    /// <summary>
    /// The color map the object supplies for the part being drawn (<see cref="Object3D.Resource.GetPartColorMap"/>),
    /// which the built-in materials show in place of their own color map.
    /// </summary>
    /// <remarks>
    /// It is set for one draw. A material resource must not keep it: other parts draw with the same resource.
    /// </remarks>
    internal TextureSource.Resource? PartColorMap { get; init; }

    /// <summary>
    /// Whether <see cref="PartColorMap"/> is always read where the part covers the pixel
    /// (<see cref="Object3D.Resource.ReadsPartColorMapWhereCovered"/>).
    /// </summary>
    internal bool ReadsPartColorMapWhereCovered { get; init; }

    internal ITextureCubeArray? EnvironmentPrefiltered { get; init; }

    internal ITextureCube? EnvironmentIrradiance { get; init; }

    internal float EnvironmentIntensity { get; init; }

    /// <summary>The color behind the object being drawn.</summary>
    internal ITexture2D? CapturedBackground { get; init; }

    /// <summary>Smaller copies of it, as <see cref="Nodes.BackgroundCapturePass.Downsample"/> returns them.</summary>
    internal ITexture2D[]? DownsampledBackground { get; init; }

    internal ITexture2D? OpaquePosition { get; init; }

    internal int OpaquePositionSampleCount { get; init; } = 1;

    /// <summary>
    /// Gets the primary directional light direction, or (0, -1, -1) if no directional light is present.
    /// </summary>
    public Vector3 LightDirection
    {
        get
        {
            foreach (var light in Lights)
            {
                if (light.Type == (int)LightType.Directional)
                    return light.PositionOrDirection;
            }
            return new Vector3(0, -1, -1);
        }
    }

    /// <summary>
    /// Gets the primary directional light color, or (1, 1, 1) if no directional light is present.
    /// </summary>
    public Vector3 LightColor
    {
        get
        {
            foreach (var light in Lights)
            {
                if (light.Type == (int)LightType.Directional)
                    return light.Color * light.Intensity;
            }
            return Vector3.One;
        }
    }
}
