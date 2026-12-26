using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Meshes;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Forward rendering pass for transparent objects.
/// Draws transparent objects over the lit scene from LightingPass with alpha blending.
/// Uses the depth buffer from GeometryPass for depth testing (without writing).
/// </summary>
public sealed class TransparentPass : GraphicsNode3D
{
    private readonly ITexture2D _depthTexture;
    private readonly ITexture2D? _positionTexture;
    private readonly Func<BackgroundCapturePass>? _ensureBackgroundCapture;

    public TransparentPass(IGraphicsContext context, IShaderCompiler shaderCompiler, ITexture2D depthTexture)
        : base(context, shaderCompiler)
    {
        _depthTexture = depthTexture ?? throw new ArgumentNullException(nameof(depthTexture));
    }

    internal TransparentPass(
        IGraphicsContext context,
        IShaderCompiler shaderCompiler,
        ITexture2D depthTexture,
        ITexture2D positionTexture,
        Func<BackgroundCapturePass> ensureBackgroundCapture
    )
        : this(context, shaderCompiler, depthTexture)
    {
        _positionTexture = positionTexture ?? throw new ArgumentNullException(nameof(positionTexture));
        _ensureBackgroundCapture = ensureBackgroundCapture
            ?? throw new ArgumentNullException(nameof(ensureBackgroundCapture));
    }

    /// <summary>
    /// Gets the borrowed color texture containing the scene with transparent objects.
    /// </summary>
    public ITexture2D? OutputTexture { get; private set; }

    /// <summary>Gets how many times the background was captured, for tests.</summary>
    internal int CaptureCount { get; private set; }

    /// <summary>
    /// Sets the color texture from LightingPass as the background for transparent rendering.
    /// </summary>
    /// <param name="colorTexture">The color texture from LightingPass.</param>
    public void SetColorTexture(ITexture2D colorTexture)
    {
        if (ReferenceEquals(OutputTexture, colorTexture))
            return;

        IFramebuffer3D? oldFramebuffer = Framebuffer;
        Framebuffer = RenderPass is { } pass ? Context.CreateFramebuffer3D(pass, [colorTexture], _depthTexture) : null;
        OutputTexture = colorTexture;
        oldFramebuffer?.Dispose();
    }

    protected override void OnInitialize(int width, int height)
    {
        CreateResources(width, height);
    }

    protected override void OnResize(int width, int height)
    {
        CreateResources(width, height);
    }

    private void CreateResources(int width, int height)
    {
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);
        BeginReplacingResources();

        Framebuffer?.Dispose();
        Framebuffer = null;
        RenderPass?.Dispose();

        RenderPass = CreateAttachmentPass(
            [TextureFormat.RGBA16Float],
            TextureFormat.Depth32Float,
            _depthTexture.SampleCount,
            AttachmentLoadOp.Load, // Preserve color from LightingPass
            AttachmentLoadOp.Load
        ); // Preserve depth from GeometryPass

        if (OutputTexture is { } color)
            Framebuffer = Context.CreateFramebuffer3D(RenderPass, [color], _depthTexture);
    }

    /// <summary>
    /// Executes the transparent pass, rendering transparent objects over the lit scene.
    /// </summary>
    /// <param name="compositionContext">The 2D render context (for texture rendering).</param>
    /// <param name="camera">The camera resource.</param>
    /// <param name="transparentObjects">List of transparent objects sorted by distance (far to near).</param>
    /// <param name="lights">The list of lights in the scene.</param>
    /// <param name="ambientColor">The ambient light color.</param>
    /// <param name="ambientIntensity">The ambient light intensity.</param>
    /// <param name="aspectRatio">The aspect ratio of the viewport.</param>
    public void Execute(
        CompositionContext compositionContext,
        Camera.Camera3D.Resource camera,
        IReadOnlyList<TransparentObjectEntry> transparentObjects,
        IReadOnlyList<LightData> lights,
        Color ambientColor,
        float ambientIntensity,
        float aspectRatio,
        float surfaceDensity = 1f
    ) =>
        Execute(
            compositionContext,
            camera,
            transparentObjects,
            lights,
            ambientColor,
            ambientIntensity,
            aspectRatio,
            surfaceDensity,
            environmentPrefiltered: null,
            environmentIrradiance: null,
            environmentIntensity: 0f
        );

    internal void Execute(
        CompositionContext compositionContext,
        Camera.Camera3D.Resource camera,
        IReadOnlyList<TransparentObjectEntry> transparentObjects,
        IReadOnlyList<LightData> lights,
        Color ambientColor,
        float ambientIntensity,
        float aspectRatio,
        float surfaceDensity,
        ITextureCubeArray? environmentPrefiltered,
        ITextureCube? environmentIrradiance,
        float environmentIntensity
    )
    {
        CaptureCount = 0;
        if (Framebuffer == null || RenderPass == null || transparentObjects.Count == 0)
            return;

        var viewMatrix = camera.GetViewMatrix();
        var projectionMatrix = camera.GetProjectionMatrix(aspectRatio);
        bool hasEnvironment = environmentPrefiltered is not null && environmentIrradiance is not null;
        int positionSampleCount = _positionTexture?.SampleCount ?? 1;
        bool canRefract =
            _positionTexture is not null && _ensureBackgroundCapture is not null && OutputTexture is not null;

        var context3D = new RenderContext3D(
            Context,
            RenderPass,
            ShaderCompiler,
            viewMatrix,
            projectionMatrix,
            camera.Position,
            ambientColor.ToLinearPremultiplied().AsVector3() * ambientIntensity,
            lights,
            compositionContext,
            surfaceDensity
        )
        {
            EnvironmentPrefiltered = hasEnvironment ? environmentPrefiltered : null,
            EnvironmentIrradiance = hasEnvironment ? environmentIrradiance : null,
            EnvironmentIntensity = hasEnvironment ? environmentIntensity : 0f,
            OpaquePosition = _positionTexture,
            OpaquePositionSampleCount = positionSampleCount,
        };

        Span<Color> clearColors = [Colors.Transparent];
        RenderPass.Begin(Framebuffer, clearColors);
        bool passOpen = true;
        Object3D.Resource? capturedObject = null;
        ITexture2D? capturedBackground = null;
        ITexture2D[]? downsampledBackground = null;
        bool drawnOtherObjectSinceCapture = false;
        try
        {
            // Already sorted far to near.
            foreach (var entry in transparentObjects)
            {
                Materials.Material3D.Resource? material = entry.Object.GetPartMaterial(entry.Part);
                bool refracting = canRefract && material?.RefractsBackground == true;
                bool blurs = refracting && material!.BlursBackground;
                bool captures =
                    refracting
                    && (
                        capturedBackground is null
                        || !ReferenceEquals(entry.Object, capturedObject)
                        || drawnOtherObjectSinceCapture
                    );
                if (captures || (blurs && downsampledBackground is null))
                {
                    RenderPass.End();
                    passOpen = false;
                    BackgroundCapturePass capture = _ensureBackgroundCapture!();
                    if (captures)
                    {
                        OutputTexture!.PrepareForSampling();
                        capture.Execute(OutputTexture);
                        capturedBackground = capture.OutputTexture;
                        downsampledBackground = null;
                        capturedObject = entry.Object;
                        drawnOtherObjectSinceCapture = false;
                        CaptureCount++;
                    }

                    // From the capture, which does not show the parts of this object drawn since.
                    if (blurs)
                        downsampledBackground = capture.Downsample(_positionTexture!, viewMatrix);

                    RenderPass.Begin(Framebuffer, clearColors);
                    passOpen = true;
                }

                RenderContext3D drawContext = context3D with
                {
                    CapturedBackground = capturedBackground,
                    DownsampledBackground = downsampledBackground,
                };
                MeshDrawHelper.DrawPart(drawContext, entry.Object, entry.Part, entry.WorldMatrix, null);
                if (capturedBackground is not null && !ReferenceEquals(entry.Object, capturedObject))
                    drawnOtherObjectSinceCapture = true;
            }
        }
        finally
        {
            if (passOpen)
                RenderPass.End();
        }
    }

    protected override void OnDispose()
    {
        DisposeResources([Framebuffer, RenderPass]);
    }
}
