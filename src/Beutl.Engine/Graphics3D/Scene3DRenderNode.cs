using System.Numerics;
using System.Runtime.ExceptionServices;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics3D;

/// <summary>
/// Render node for 3D scene rendering.
/// </summary>
internal sealed class Scene3DRenderNode(Scene3D.Resource scene) : RenderNode
{
    private static readonly ILogger s_logger = Log.CreateLogger<Scene3DRenderNode>();

    public (Scene3D.Resource Resource, int Version)? Scene { get; private set; } = scene.Capture();

    public bool Update(Scene3D.Resource scene)
    {
        bool changed = false;

        if (!scene.Compare(Scene))
        {
            Scene = scene.Capture();
            changed = true;
        }

        if (changed)
        {
            MarkChanged();
        }

        return changed;
    }

    public override void Process(RenderNodeContext context)
    {
        if (Scene is not { } sceneSnapshot)
            return;

        Scene3D.Resource scene = sceneSnapshot.Resource;
        bool usePreviewOverride =
            context.Intent == RenderIntent.Preview
            && !context.SuppressGizmos
            && scene.PreviewCameraOverride is not null;
        Camera3D.Resource? camera = usePreviewOverride ? scene.PreviewCameraOverride : scene.Camera;
        float width = scene.RenderWidth;
        float height = scene.RenderHeight;
        if (camera is null || !float.IsFinite(width) || !float.IsFinite(height) || width <= 0 || height <= 0)
        {
            return;
        }

        if (usePreviewOverride)
            context.DisableRenderCache();

        Rect bounds = new(0, 0, width, height);
        if (!context.Supports3DRendering)
        {
            RecordUnavailableScene(context, bounds, MessageStrings.Scene3DBackendUnavailable);
            return;
        }

        float workingScale = RenderScaleContract
            .MaterializeAtWorkingScale.Resolve([], bounds, context.OutputScale, context.MaxWorkingScale)
            .Value;
        // Drop the 3D value before recording a hit test when the preview exceeds the device limit.
        // The 2D intermediate can be 1 px wider, as covered by ASceneExactlyAtTheDeviceLimit_IsAKnownGap.
        if (context.Intent == RenderIntent.Preview)
        {
            // Only execution reports the reduced sample count. A cached scene or an ancestor would
            // hide that warning on subsequent previews, and a resize may restore the requested count.
            // The same goes for a placeholder drawn because the targets could not be created.
            if (scene.Renderer?.LastSampleAllocationFailure is not null || scene.ShowsPlaceholder)
                context.DisableRenderCache();

            (int deviceWidth, int deviceHeight) = ResolveDeviceFootprint(bounds, workingScale);
            if (deviceWidth <= 0 || deviceHeight <= 0)
                return;

            if (
                Renderer3D.FindExceededExtentLimit(context.Device3DExtentBudget, deviceWidth, deviceHeight) is
                { } exceeded
            )
            {
                RecordUnavailableScene(context, bounds, FormatExtentLimitMessage(exceeded));
                return;
            }
        }

        Object3D.Resource[] objects = scene.Objects.Where(static item => item.IsEnabled).ToArray();
        // An object built from 2D drawables lays them out on a canvas the size of this scene, as a 2D scene that size
        // would.
        var canvasSize = new Size(width, height);
        foreach (Object3D.Resource obj in EnumerateObjects(objects))
        {
            obj.UpdateLayout(canvasSize, workingScale);
        }

        Light3D.Resource[] lights = scene.Lights.Where(static item => item.IsEnabled).ToArray();
        // The gizmo is camera mode's handle on the selected object, drawn for the editor. An export renders the
        // same scene while camera mode may still have something selected, and must not carry the handle.
        bool allowGizmo = context.Intent == RenderIntent.Preview && !context.SuppressGizmos;
        Object3D.Resource[]? gizmoTargets = null;
        Object3D.Resource? gizmoTarget = null;
        bool showLightMarkers = false;
        Guid? gizmoLightId = null;
        Light3D.Resource? gizmoLight = null;
        if (allowGizmo)
        {
            if (scene.GizmoTargets is { Length: > 0 } targetIds)
            {
                var found = new List<Object3D.Resource>(targetIds.Length);
                foreach (Guid id in targetIds)
                {
                    if (FindObjectById(objects, id) is { } match && !found.Contains(match))
                        found.Add(match);
                }

                if (found.Count > 0)
                    gizmoTargets = found.ToArray();
            }

            if (scene.GizmoTarget is { } targetId)
                gizmoTarget = FindObjectById(objects, targetId);

            gizmoTarget ??= gizmoTargets is { Length: > 0 } ? gizmoTargets[^1] : null;

            showLightMarkers = scene.ShowLightMarkers;
            if (scene.GizmoLight is { } lightId)
            {
                foreach (Light3D.Resource light in lights)
                {
                    if (light.GetOriginal()?.Id.Value == lightId)
                    {
                        gizmoLight = light;
                        gizmoLightId = lightId;
                        break;
                    }
                }
            }
        }

        GizmoMode gizmoMode = gizmoTarget is null && gizmoLight is null ? GizmoMode.None : scene.GizmoMode;
        GizmoSpace gizmoSpace = scene.GizmoSpace;
        Skybox3D.Resource? skybox =
            scene.Skybox is { IsEnabled: true, Opacity: > 0 } activeSkybox
            && activeSkybox.HasContent
            && (activeSkybox.ShowBackground || activeSkybox.LightsScene)
                ? activeSkybox
                : null;
        SceneTextureBinding[] textureBindings = RecordDrawableTextures(context, objects, skybox, workingScale);
        bool applyCameraDof =
            camera is PerspectiveCamera.Resource { DepthOfField: true } dofCamera
            && float.IsFinite(dofCamera.BlurRadius)
            && dofCamera.BlurRadius > 0f
            && float.IsFinite(dofCamera.BokehRotation)
            && float.IsFinite(dofCamera.BokehHighlight);
        bool hasGizmo = (gizmoTarget is not null || gizmoLight is not null) && gizmoMode != GizmoMode.None;
        bool separateGizmo = applyCameraDof && (hasGizmo || (showLightMarkers && lights.Length > 0));
        if (separateGizmo)
            context.DisableRenderCache();

        SceneDepthMetadata depthMetadata = CreateDepthMetadata(camera);
        var execution = new SceneExecutionSnapshot(
            scene,
            camera,
            objects,
            lights,
            bounds,
            scene.Time,
            scene.DisableResourceShare,
            scene.Conditions,
            scene.BackgroundColor,
            skybox,
            scene.AmbientColor,
            scene.AmbientIntensity,
            scene.AmbientOcclusion,
            scene.AmbientOcclusionRadius,
            scene.AntiAliasing,
            scene.ShadowResolution,
            gizmoTarget,
            gizmoMode,
            gizmoSpace,
            gizmoTargets,
            showLightMarkers,
            gizmoLightId,
            textureBindings,
            depthMetadata,
            separateGizmo
        );
        RenderResource<SceneExecutionSnapshot> sceneToken = context.Borrow(execution);

        RenderResource[] resources = [sceneToken, .. textureBindings.Select(static item => item.Binding)];
        OpaqueRenderDescription description = OpaqueRenderDescription.CreateBackendBoundary(
            RenderBackendBoundary.Graphics3D,
            state: sceneToken,
            execute: static (session, token) => session.UseResource(token, current => Render(session, current)),
            bounds: OpaqueRenderBoundsContract.Source(bounds),
            hitTest: RenderHitTestContract.Custom(
                new SceneHitTest(
                    camera,
                    objects,
                    bounds,
                    workingScale,
                    scene.ShowsPlaceholder
                        || scene.BackgroundColor.A > 0
                        || (skybox is not null && skybox.ShowBackground)
                ),
                static (state, context, point) => state.HitTest(context, point)
            ),
            valueCardinality: RenderValueCardinality.ZeroOrOne,
            scale: RenderScaleContract.MaterializeAtWorkingScale,
            deviceGridSensitivity: RenderDeviceGridSensitivity.Insensitive,
            resources: resources,
            depthMetadata: depthMetadata
        );
        RenderFragmentHandle outputFragment = context.OpaqueSource(description);
        if (applyCameraDof)
        {
            var perspective = (PerspectiveCamera.Resource)camera;
            float focusRange =
                float.IsFinite(perspective.FocusRange) && perspective.FocusRange > 0f ? perspective.FocusRange : 0f;
            ShaderGraphDescription dofGraph = DepthOfFieldGraph.Build(
                new DepthOfFieldParameters(
                    perspective.BlurRadius,
                    perspective.ResolveFocusDistance(),
                    focusRange,
                    IsOrthographic: false,
                    perspective.BokehShape,
                    perspective.BokehSides,
                    perspective.BokehRotation,
                    perspective.BokehHighlight / 100f,
                    perspective.BokehQuality,
                    workingScale,
                    ClampToBounds: true,
                    PreserveDepth: true
                )
            );
            outputFragment = context.ShaderGraph(outputFragment, dofGraph);

            if (separateGizmo)
            {
                OpaqueRenderDescription gizmoDescription = OpaqueRenderDescription.CreateBackendBoundary(
                    RenderBackendBoundary.Graphics3D,
                    state: sceneToken,
                    execute: static (session, token) =>
                        session.UseResource(token, current => RenderGizmoOverlay(session, current)),
                    bounds: OpaqueRenderBoundsContract.Source(bounds),
                    hitTest: RenderHitTestContract.None,
                    valueCardinality: RenderValueCardinality.ZeroOrOne,
                    scale: RenderScaleContract.MaterializeAtWorkingScale,
                    deviceGridSensitivity: RenderDeviceGridSensitivity.Insensitive,
                    resources: [sceneToken]
                );
                RenderFragmentHandle gizmoFragment = context.OpaqueSource(gizmoDescription);
                outputFragment = context.Layer([outputFragment, gizmoFragment], bounds);
            }
        }

        context.Publish(outputFragment);
    }

    internal static SceneDepthMetadata CreateDepthMetadata(Camera3D.Resource camera)
    {
        Vector3 toTarget = camera.Target - camera.Position;
        float targetDistance = toTarget.Length();
        Vector3 forward = targetDistance > 1e-6f ? toTarget / targetDistance : Vector3.UnitZ;
        float originDepth = Vector3.Dot(-camera.Position, forward);
        float referenceDepth = originDepth > 0f ? originDepth : Camera3D.DefaultDistance;
        float focusDistance = camera is PerspectiveCamera.Resource perspectiveCamera
            ? perspectiveCamera.ResolveFocusDistance()
            : (targetDistance > 0f ? targetDistance : Camera3D.DefaultDistance);
        float fov = camera is PerspectiveCamera.Resource perspective ? perspective.FieldOfView : 0f;
        bool isOrtho = camera is OrthographicCamera.Resource;
        return new SceneDepthMetadata(camera.NearPlane, camera.FarPlane, referenceDepth, focusDistance, fov, isOrtho);
    }

    private static SceneTextureBinding[] RecordDrawableTextures(
        RenderNodeContext context,
        IEnumerable<Object3D.Resource> objects,
        Skybox3D.Resource? skybox,
        float outputScale
    )
    {
        var seen = new HashSet<IRecordedTextureSource>(ReferenceEqualityComparer.Instance);
        var result = new List<SceneTextureBinding>();
        foreach (Object3D.Resource obj in EnumerateObjects(objects))
        {
            for (int part = 0; part < obj.PartCount; part++)
            {
                if (obj.GetPartMaterial(part) is { } material)
                    RecordSources(material.EnumerateTextureSources());
                if (obj.GetPartColorMap(part) is { } partColorMap)
                    RecordSources([partColorMap]);
            }
        }

        if (skybox is not null)
            RecordSources(skybox.EnumerateTextureSources());

        return [.. result];

        void RecordSources(IEnumerable<TextureSource.Resource> sources)
        {
            foreach (IRecordedTextureSource source in sources.OfType<IRecordedTextureSource>())
            {
                if (!seen.Add(source))
                    continue;
                float textureDensity = source.ResolveDensity(outputScale);
                RenderNode? root = source.RecordContent(textureDensity);
                if (root is null)
                    continue;

                RecordedNestedRenderTarget nested = context.RecordNestedTargetAtScale(
                    root,
                    source.TextureDomain,
                    textureDensity
                );
                result.Add(new SceneTextureBinding(source, nested.Binding));
            }
        }
    }

    private static IEnumerable<Object3D.Resource> EnumerateObjects(IEnumerable<Object3D.Resource> objects)
    {
        foreach (Object3D.Resource obj in objects)
        {
            if (!obj.IsEnabled)
                continue;

            yield return obj;
            foreach (Object3D.Resource child in EnumerateObjects(obj.GetChildResources()))
                yield return child;
        }
    }

    private static Object3D.Resource? FindObjectById(IEnumerable<Object3D.Resource> objects, Guid targetId)
    {
        foreach (var obj in objects)
        {
            if (obj.GetOriginal()?.Id.Value == targetId)
                return obj;

            var children = obj.GetChildResources();
            var found = FindObjectById(children, targetId);
            if (found != null)
                return found;
        }

        return null;
    }

    protected override void OnDispose(bool disposing)
    {
        base.OnDispose(disposing);
        Scene = null;
    }

    private sealed record SceneExecutionSnapshot(
        Scene3D.Resource Scene,
        Camera3D.Resource Camera,
        Object3D.Resource[] Objects,
        Light3D.Resource[] Lights,
        Rect Bounds,
        MediaTime Time,
        bool DisableResourceShare,
        CompositionConditions Conditions,
        Color BackgroundColor,
        Skybox3D.Resource? Skybox,
        Color AmbientColor,
        float AmbientIntensity,
        float AmbientOcclusion,
        float AmbientOcclusionRadius,
        AntiAliasingMode AntiAliasing,
        ShadowResolution ShadowResolution,
        Object3D.Resource? GizmoTarget,
        GizmoMode GizmoMode,
        GizmoSpace GizmoSpace,
        Object3D.Resource[]? GizmoTargets,
        bool ShowLightMarkers,
        Guid? GizmoLightId,
        SceneTextureBinding[] TextureBindings,
        SceneDepthMetadata DepthMetadata,
        bool SeparateGizmoOverlay
    );

    // A transparent background shows what lies beneath the scene, so there only the scene's objects answer;
    // an opaque one covers its whole rectangle.
    private sealed record SceneHitTest(
        Camera3D.Resource Camera,
        Object3D.Resource[] Objects,
        Rect Bounds,
        float WorkingScale,
        bool HasBackground
    )
    {
        public bool HitTest(RenderHitTestContext context, Point point)
        {
            if (!context.OutputBounds.Contains(point))
                return false;

            if (HasBackground)
                return true;

            // Test in the device pixels the scene is rendered at, so the camera's aspect ratio is the one
            // the rendering used.
            (int width, int height) = ResolveDeviceFootprint(Bounds, WorkingScale);
            return HitTester3D.HitTest(
                new Point((point.X - Bounds.X) * WorkingScale, (point.Y - Bounds.Y) * WorkingScale),
                width,
                height,
                Camera,
                Objects,
                WorkingScale
            )
                is not null;
        }
    }

    private sealed record SceneTextureBinding(
        IRecordedTextureSource Source,
        RenderResource<NestedRenderTargetBinding> Binding
    );

    private static void Render(OpaqueRenderSession session, SceneExecutionSnapshot snapshot)
    {
        UseTextureBindings(session, snapshot, index: 0, () => RenderCore(session, snapshot));
    }

    private static void UseTextureBindings(
        OpaqueRenderSession session,
        SceneExecutionSnapshot snapshot,
        int index,
        Action render
    )
    {
        if (index == snapshot.TextureBindings.Length)
        {
            render();
            return;
        }

        SceneTextureBinding current = snapshot.TextureBindings[index];
        session.UseResource(current.Binding, binding =>
            NestedRenderTargetBindingScope.Use(current.Source, binding, () =>
                UseTextureBindings(session, snapshot, index + 1, render)
            )
        );
    }

    private static void RenderCore(OpaqueRenderSession session, SceneExecutionSnapshot snapshot)
    {
        if (session.Purpose == RenderRequestPurpose.Frame)
            snapshot.Scene.ShowsPlaceholder = false;

        IGraphicsContext? graphicsContext = GraphicsContextFactory.SharedContext;
        if (graphicsContext is null || !graphicsContext.Supports3DRendering)
        {
            ReportFailure(session, snapshot, MessageStrings.Scene3DBackendUnavailable);
            return;
        }

        float density = session.OutputPlacement.Scale.Value;
        (int deviceWidth, int deviceHeight) = ResolveDeviceFootprint(snapshot.Bounds, density);
        int requestedSamples = snapshot.AntiAliasing switch
        {
            AntiAliasingMode.Msaa2x => 2,
            AntiAliasingMode.Msaa4x => 4,
            AntiAliasingMode.Msaa8x => 8,
            _ => 1,
        };
        Renderer3D renderer = snapshot.Scene.Renderer ??= new Renderer3D(graphicsContext);

        bool needsResize =
            renderer.Width != deviceWidth
            || renderer.Height != deviceHeight
            || renderer.RequestedSampleCount != requestedSamples;
        bool needsSkyboxTarget = snapshot.Skybox is not null && (needsResize || !renderer.HasSkyboxTarget);
        bool needsAmbientOcclusionTarget =
            Renderer3D.IsAmbientOcclusionEnabled(snapshot.AmbientOcclusion, snapshot.AmbientOcclusionRadius)
            && (needsResize || !renderer.HasAmbientOcclusionTarget);
        bool needsEnvironmentTarget =
            snapshot.Skybox is { LightsScene: true } && (needsResize || !renderer.HasEnvironmentTarget);
        if (needsResize || needsSkyboxTarget || needsEnvironmentTarget || needsAmbientOcclusionTarget)
        {
            if (
                needsResize
                && deviceWidth > 0
                && deviceHeight > 0
                && Renderer3D.FindExceededExtentLimit(
                    Device3DExtentBudget.FromContext(graphicsContext),
                    deviceWidth,
                    deviceHeight
                )
                    is { } exceeded
            )
            {
                ReportFailure(session, snapshot, FormatExtentLimitMessage(exceeded));
                return;
            }

            try
            {
                if (needsResize)
                {
                    if (renderer.Width == 0 || renderer.Height == 0)
                        renderer.Initialize(deviceWidth, deviceHeight, requestedSamples);
                    else
                        renderer.Resize(deviceWidth, deviceHeight, requestedSamples);
                }

                if (needsSkyboxTarget)
                    renderer.EnsureSkyboxTarget();
                if (needsEnvironmentTarget)
                    renderer.EnsureEnvironmentTarget();
                if (needsAmbientOcclusionTarget)
                    renderer.EnsureAmbientOcclusionTarget();
            }
            catch (Exception ex)
            {
                if (session.Intent == RenderIntent.Delivery)
                {
                    s_logger.LogError(
                        ex,
                        "3D render surface allocation failed ({Width}x{Height} px, density {Scale}); delivery cannot omit the 3D value.",
                        deviceWidth,
                        deviceHeight,
                        density
                    );
                }
                else
                {
                    s_logger.LogWarning(
                        ex,
                        "3D render surface allocation failed ({Width}x{Height} px, density {Scale}); dropping the 3D value for this preview frame.",
                        deviceWidth,
                        deviceHeight,
                        density
                    );
                }

                snapshot.Scene.Renderer?.Dispose();
                snapshot.Scene.Renderer = null;
                ThrowIfDeliveryAllocationFailure(session.Intent, ex);
                ReportFailure(session, snapshot, MessageStrings.Scene3DSurfaceUnavailable);
                return;
            }

            if (needsResize && renderer.LastSampleAllocationFailure is { } failure)
            {
                s_logger.LogWarning(
                    failure,
                    "3D multisample allocation failed ({Width}x{Height} px, requested {Requested}x). Rendering at {Samples}x.",
                    deviceWidth,
                    deviceHeight,
                    requestedSamples,
                    renderer.SampleCount
                );
            }
        }

        if (session.Intent == RenderIntent.Preview && renderer.LastSampleAllocationFailure is not null)
            session.ReportPreviewWarning(
                string.Format(MessageStrings.Scene3DAntiAliasingReduced, renderer.SampleCount)
            );

        renderer.EnsureShadowResolution(snapshot.ShadowResolution, snapshot.Lights);
        bool exportDepth = session.RequiresDepth;
        renderer.SurfaceDensity = density;
        renderer.AmbientOcclusion = snapshot.AmbientOcclusion;
        renderer.AmbientOcclusionRadius = snapshot.AmbientOcclusionRadius;
        renderer.Render(
            new CompositionContext(snapshot.Time)
            {
                DisableResourceShare = snapshot.DisableResourceShare,
                Conditions = snapshot.Conditions,
            },
            snapshot.Camera,
            snapshot.Objects,
            snapshot.Lights,
            snapshot.BackgroundColor,
            snapshot.AmbientColor,
            snapshot.AmbientIntensity,
            snapshot.GizmoTarget,
            snapshot.GizmoMode,
            snapshot.Skybox,
            exportDepth: exportDepth,
            separateGizmoOverlay: snapshot.SeparateGizmoOverlay,
            gizmoSpace: snapshot.GizmoSpace,
            gizmoTargets: snapshot.GizmoTargets,
            showLightMarkers: snapshot.ShowLightMarkers,
            selectedLightId: snapshot.GizmoLightId
        );

        using SKSurface? surface = renderer.CreateSkiaSurface();
        if (surface is null)
        {
            ReportFailure(session, snapshot, MessageStrings.Scene3DSurfaceUnavailable);
            return;
        }

        using OpaqueRenderOutput output = session.CreateOutput(snapshot.Bounds);
        output.Canvas.Use(canvas =>
        {
            // This is the one deliberate backend hand-off: both surfaces have the same device
            // footprint, so copy in device space without exposing a raw target to public callbacks.
            using (canvas.PushDeviceSpace())
            {
                canvas.Canvas.DrawSurface(surface, 0, 0);
            }

            surface.Flush(true, true);
        });
        if (exportDepth && renderer.ExportedDepthTexture is { } exportedDepth)
            session.AttachDepth(output, graphicsContext, exportedDepth, snapshot.DepthMetadata);
        session.Publish(output);
    }

    private static void RenderGizmoOverlay(OpaqueRenderSession session, SceneExecutionSnapshot snapshot)
    {
        if (snapshot.Scene.Renderer is not { } renderer)
            return;

        using SKSurface? surface = renderer.CreateGizmoOverlaySkiaSurface();
        if (surface is null)
            return;

        using OpaqueRenderOutput output = session.CreateOutput(snapshot.Bounds);
        output.Canvas.Use(canvas =>
        {
            using (canvas.PushDeviceSpace())
            {
                canvas.Canvas.DrawSurface(surface, 0, 0);
            }

            surface.Flush(true, true);
        });
        session.Publish(output);
    }

    private static void RecordUnavailableScene(RenderNodeContext context, Rect bounds, string message)
    {
        bool isPreview = context.Intent == RenderIntent.Preview;
        bool isDeliveryFailure =
            !isPreview && context.Purpose is not (RenderRequestPurpose.Bounds or RenderRequestPurpose.HitTest);
        bool isPreviewFrame = isPreview && !context.SuppressGizmos && context.Purpose == RenderRequestPurpose.Frame;
        bool isPreviewMetadata =
            isPreview
            && !context.SuppressGizmos
            && context.Purpose is RenderRequestPurpose.HitTest or RenderRequestPurpose.Bounds;
        if (!isDeliveryFailure && !isPreviewFrame && !isPreviewMetadata)
            return;

        // The request culls this source before executing the callback. Bypass the render cache so
        // captures and cache hits cannot change whether the warning runs for the requested region.
        context.DisableRenderCache();
        var unavailable = OpaqueRenderDescription.Create(
            state: new UnavailableSceneState(bounds, message),
            execute: ExecuteUnavailableScene,
            bounds: OpaqueRenderBoundsContract.Source(bounds),
            hitTest: isPreview ? RenderHitTestContract.OutputBounds : RenderHitTestContract.None,
            valueCardinality: RenderValueCardinality.ZeroOrOne,
            scale: RenderScaleContract.MaterializeAtWorkingScale,
            deviceGridSensitivity: RenderDeviceGridSensitivity.Insensitive
        );
        context.Publish(context.OpaqueSource(unavailable));
    }

    private static void ExecuteUnavailableScene(OpaqueRenderSession session, UnavailableSceneState state) =>
        ReportFailure(session, state.Bounds, state.Message);

    private static void ReportFailure(OpaqueRenderSession session, SceneExecutionSnapshot snapshot, string message)
    {
        if (session.Purpose == RenderRequestPurpose.Frame)
            snapshot.Scene.ShowsPlaceholder = true;

        ReportFailure(session, snapshot.Bounds, message);
    }

    private static void ReportFailure(OpaqueRenderSession session, Rect bounds, string message)
    {
        if (session.Intent == RenderIntent.Delivery)
            throw new InvalidOperationException(message);

        session.ReportPreviewWarning(message);
        if (session.Purpose == RenderRequestPurpose.Frame)
            Scene3DPlaceholder.Draw(session, bounds);
    }

    private readonly record struct UnavailableSceneState(Rect Bounds, string Message);

    private static string FormatExtentLimitMessage((int Width, int Height, int Limit) exceeded) =>
        string.Format(MessageStrings.Scene3DExtentLimitExceeded, exceeded.Width, exceeded.Height, exceeded.Limit);

    /// <summary>The device extents a scene of <paramref name="bounds"/> asks for at <paramref name="density"/>.</summary>
    /// <remarks>
    /// One formula for both sides: <see cref="Process"/> decides whether the device can attach this, and
    /// <see cref="RenderCore"/> allocates it. Two spellings of the same rounding would let a recording pass a
    /// footprint the allocation then refuses, which is exactly the disagreement this answers for.
    /// </remarks>
    internal static (int Width, int Height) ResolveDeviceFootprint(Rect bounds, float density) =>
        (ToDeviceExtent(bounds.Width, density), ToDeviceExtent(bounds.Height, density));

    // The working-scale clamp hands back an unclamped density when no candidate footprint fits, so an axis
    // can still arrive past int range. Saturating keeps that an extent the device refuses rather than a
    // negative one that would read as a caller error. An axis that rounds to zero is left at zero, which is
    // the extent the allocation already refuses.
    private static int ToDeviceExtent(double logicalExtent, float density)
    {
        double pixels = Math.Ceiling(logicalExtent * density);
        if (pixels >= int.MaxValue)
            return int.MaxValue;
        return pixels <= 0 ? 0 : (int)pixels;
    }

    internal static void ThrowIfDeliveryAllocationFailure(RenderIntent intent, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (intent == RenderIntent.Delivery)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
}
