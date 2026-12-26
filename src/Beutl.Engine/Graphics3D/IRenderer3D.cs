using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics3D;

/// <summary>
/// Interface for 3D rendering abstraction.
/// Provides backend-agnostic 3D rendering capabilities.
/// </summary>
public interface IRenderer3D : IDisposable
{
    /// <summary>Creates a renderer whose lifetime is owned by the caller.</summary>
    /// <remarks>Call this method on the graphics context's owning thread.</remarks>
    static IRenderer3D Create(Beutl.Graphics.Backend.IGraphicsContext context, float surfaceDensity = 1) =>
        Create(context, surfaceDensity, 1);

    /// <summary>Creates a caller-owned renderer with the requested sample count.</summary>
    /// <param name="context">The graphics context to render with.</param>
    /// <param name="surfaceDensity">The number of device pixels per logical unit.</param>
    /// <param name="sampleCount">The requested sample count, a power of two from 1 through 64.</param>
    /// <remarks>Call this method on the graphics context's owning thread.</remarks>
    static IRenderer3D Create(IGraphicsContext context, float surfaceDensity, int sampleCount)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!float.IsFinite(surfaceDensity) || surfaceDensity <= 0)
            throw new ArgumentOutOfRangeException(nameof(surfaceDensity));
        return new Renderer3D(context, sampleCount) { SurfaceDensity = surfaceDensity };
    }

    /// <summary>Gets the effective sample count of the allocated attachments.</summary>
    int SampleCount => 1;

    /// <summary>
    /// Gets the current render width.
    /// </summary>
    int Width { get; }

    /// <summary>
    /// Gets the current render height.
    /// </summary>
    int Height { get; }

    /// <summary>
    /// Surface density in device pixels per logical unit:
    /// <see cref="Width"/>/<see cref="Height"/> are <c>ceil(logical × SurfaceDensity)</c>. Hit-test entry
    /// points take LOGICAL coordinates and convert by this.
    /// </summary>
    float SurfaceDensity { get; }

    /// <summary>
    /// Initializes the renderer with the specified dimensions.
    /// </summary>
    /// <param name="width">The render width.</param>
    /// <param name="height">The render height.</param>
    void Initialize(int width, int height);

    /// <summary>
    /// Resizes the renderer to the specified dimensions.
    /// </summary>
    /// <param name="width">The new render width.</param>
    /// <param name="height">The new render height.</param>
    void Resize(int width, int height);

    /// <summary>
    /// Renders the 3D scene.
    /// </summary>
    /// <param name="compositionContext">The composition context.</param>
    /// <param name="camera">The camera resource.</param>
    /// <param name="objects">The object resources to render.</param>
    /// <param name="lights">The lights in the scene.</param>
    /// <param name="backgroundColor">The background clear color.</param>
    /// <param name="ambientColor">The ambient light color.</param>
    /// <param name="ambientIntensity">The ambient light intensity.</param>
    /// <param name="gizmoTarget">The object to display gizmo for, or null.</param>
    /// <param name="gizmoMode">The gizmo visualization mode.</param>
    void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget = null,
        GizmoMode gizmoMode = GizmoMode.None
    );

    /// <summary>Renders the 3D scene with an optional skybox over the background color.</summary>
    /// <remarks>
    /// Existing implementations can use the default behavior, which ignores <paramref name="skybox"/> and renders through
    /// the original overload.
    /// </remarks>
    void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget,
        GizmoMode gizmoMode,
        Skybox3D.Resource? skybox
    ) =>
        Render(
            compositionContext,
            camera,
            objects,
            lights,
            backgroundColor,
            ambientColor,
            ambientIntensity,
            gizmoTarget,
            gizmoMode
        );

    /// <summary>
    /// Creates a SkiaSharp surface from the rendered output.
    /// </summary>
    /// <returns>The surface containing the rendered scene, or null if not available.</returns>
    SKSurface? CreateSkiaSurface();

    /// <summary>
    /// Downloads the rendered pixels from GPU to CPU memory.
    /// </summary>
    /// <returns>The pixel data as a byte array.</returns>
    byte[] DownloadPixels();

    /// <summary>
    /// Performs a hit test at the specified screen point.
    /// </summary>
    /// <param name="screenPoint">The point in screen coordinates.</param>
    /// <returns>The 3D object at that point, or null if none.</returns>
    Object3D.Resource? HitTest(Point screenPoint);

    /// <summary>
    /// Performs a hit test and returns the path from root to the hit object.
    /// </summary>
    /// <param name="screenPoint">The point in screen coordinates.</param>
    /// <returns>A list representing the path from root to the hit object, or empty if none.</returns>
    IReadOnlyList<Object3D.Resource> HitTestWithPath(Point screenPoint);

    /// <summary>
    /// Performs a gizmo hit test at the specified screen point.
    /// </summary>
    /// <param name="screenPoint">The point in screen coordinates.</param>
    /// <param name="gizmoTarget">The object that the gizmo is displayed for.</param>
    /// <param name="gizmoMode">The current gizmo mode.</param>
    /// <returns>The gizmo axis that was hit, or None if no axis was hit.</returns>
    GizmoAxis GizmoHitTest(Point screenPoint, Object3D.Resource? gizmoTarget, GizmoMode gizmoMode);

    /// <summary>
    /// Performs a gizmo hit test at an explicit world pivot and orientation in the requested coordinate space.
    /// </summary>
    GizmoAxis GizmoHitTest(
        Point screenPoint,
        System.Numerics.Vector3 gizmoPosition,
        System.Numerics.Quaternion gizmoOrientation,
        GizmoMode gizmoMode,
        GizmoSpace gizmoSpace
    ) => GizmoAxis.None;
}
