using System.Numerics;
using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Composite;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Nodes;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics3D;

/// <summary>
/// Deferred 3D renderer using G-Buffer for lighting calculations.
/// Coordinates shadow, geometry, and lighting passes.
/// </summary>
internal sealed class Renderer3D : IRenderer3D
{
    private static readonly TextureFormat[] s_sampledAttachmentFormats =
        [.. GeometryPass.GBufferFormats, TextureFormat.RGBA16Float, TextureFormat.Depth32Float];

    private readonly IGraphicsContext _context;
    private readonly IShaderCompiler _shaderCompiler;
    private readonly VulkanContext? _vulkan;
    private ulong _lastFrameSerial;
    private bool _disposed;

    private ViewportResources? _viewport;
    private ShadowManager? _shadowManager;

    private bool _hasRenderedDepth;
    private bool _hasResolvedDepth;
    private bool _hasExportedDepth;
    private bool _hasGizmoOverlay;
    private (int MaxSampleCount, Exception Failure)? _pendingDepthResolveFallback;
    private Camera3D.Resource? _lastCamera;
    private IReadOnlyList<Object3D.Resource>? _lastObjects;
    private IReadOnlyList<Light3D.Resource>? _lastLights;

    public Renderer3D(IGraphicsContext context, int sampleCount = 1)
    {
        AttachmentSampleCount.Validate(sampleCount);
        RequestedSampleCount = sampleCount;
        _context = context;
        _vulkan = context switch
        {
            VulkanContext vulkan => vulkan,
            CompositeContext composite => composite.Vulkan,
            _ => null,
        };
        _shaderCompiler = context.CreateShaderCompiler();
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int SampleCount { get; private set; } = 1;
    internal int RequestedSampleCount { get; private set; }
    internal Exception? LastSampleAllocationFailure { get; private set; }
    internal bool HasSkyboxTarget => _viewport?.HasSkyboxTarget == true;
    internal int ShadowMap2DSize => _shadowManager?.ShadowMapSize2D ?? 0;
    internal int ShadowCubeFaceSize => _shadowManager?.CubeFaceSize ?? 0;
    internal bool HasAmbientOcclusionTarget => _viewport?.HasAmbientOcclusionTarget == true;
    internal bool HasEnvironmentTarget => _viewport?.HasEnvironmentTarget == true;
    internal int EnvironmentCaptureCount => _viewport?.EnvironmentCaptureCount ?? 0;
    internal int BackgroundCaptureCount => _viewport?.Transparent.CaptureCount ?? 0;
    internal int DrawnPartCount => _viewport?.Geometry.DrawnPartCount ?? 0;
    internal int TransparentEntryCount { get; private set; }

    /// <summary>
    /// Device px per logical unit. Hit-test entry points multiply logical coordinates by this.
    /// </summary>
    public float SurfaceDensity { get; set; } = 1f;

    internal float AmbientOcclusion { get; set; }
    internal float AmbientOcclusionRadius { get; set; } = 50f;

    internal static bool IsAmbientOcclusionEnabled(float strength, float radius)
        => float.IsFinite(strength) && strength > 0f && float.IsFinite(radius) && radius > 0f;

    /// <summary>
    /// Finds the first required attachment that exceeds a reported device limit, in allocation order.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is zero or negative.</exception>
    internal static (int Width, int Height, int Limit)? FindExceededExtentLimit(
        Device3DExtentBudget budget, int width, int height)
    {
        if (!budget.CanAttach(width, height))
            return (width, height, budget.MaxAttachmentDimension);

        int shadowSize = ShadowPass.DefaultShadowMapSize;
        if (!budget.CanAttach(shadowSize, shadowSize))
            return (shadowSize, shadowSize, budget.MaxAttachmentDimension);

        int cubeFaceSize = PointShadowPass.DefaultCubeFaceSize;
        if (!budget.CanAttachCubeFaces(cubeFaceSize))
            return (cubeFaceSize, cubeFaceSize, budget.ResolveCubeFaceAttachmentBudget());

        return null;
    }

    /// <summary>
    /// Allocates the passes and the output texture for an extent.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The extent exceeds what the device can attach. Raised before any allocation, so nothing is left to
    /// clean up; <see cref="Scene3DRenderNode"/> drops the preview value or fails the delivery on it.
    /// </exception>
    public void Initialize(int width, int height)
        => Initialize(width, height, RequestedSampleCount);

    internal void Initialize(int width, int height, int sampleCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AttachmentSampleCount.Validate(sampleCount);

        DeviceExtentLimits.ThrowIfCannotAttach(_context, width, height);
        int shadowSize = ShadowPass.DefaultShadowMapSize;
        DeviceExtentLimits.ThrowIfCannotAttach(_context, shadowSize, shadowSize);
        DeviceExtentLimits.ThrowIfCannotAttachCubeFaces(_context, PointShadowPass.DefaultCubeFaceSize);
        ReplaceResources(width, height, sampleCount, initializeShadows: true);
    }

    /// <summary>
    /// Reallocates the passes and the output texture for a new extent.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The extent exceeds what the device can attach. The current extent and its resources are left as
    /// they were.
    /// </exception>
    public void Resize(int width, int height)
        => Resize(width, height, RequestedSampleCount);

    internal void Resize(int width, int height, int sampleCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AttachmentSampleCount.Validate(sampleCount);

        // Before the no-op check, so a zero or negative extent is refused rather than matched against the
        // "not yet initialized" state.
        DeviceExtentLimits.ThrowIfCannotAttach(_context, width, height);

        if (Width == width && Height == height && RequestedSampleCount == sampleCount)
            return;

        if (Width == 0)
            throw new InvalidOperationException("The renderer must be initialized before it is resized.");

        ReplaceResources(width, height, sampleCount, initializeShadows: false);
    }

    internal void EnsureSkyboxTarget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _viewport?.EnsureSkyboxTarget();
    }

    internal void EnsureAmbientOcclusionTarget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _viewport?.EnsureAmbientOcclusionTarget();
    }

    /// <summary>
    /// Brings the shadow maps to <paramref name="resolution"/>. Maps that <paramref name="lights"/> do not need only
    /// shrink, because the large ones take hundreds of megabytes.
    /// </summary>
    internal void EnsureShadowResolution(ShadowResolution resolution, IReadOnlyList<Light3D.Resource> lights)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool resize2D = ShadowMap2DSize > ShadowManager.GetShadowMapSize(resolution);
        bool resizeCube = ShadowCubeFaceSize > ShadowManager.GetCubeFaceSize(resolution);
        foreach (Light3D.Resource light in lights)
        {
            if (light is { IsEnabled: true, CastsShadow: true })
            {
                resizeCube |= light is PointLight3D.Resource;
                resize2D |= light is DirectionalLight3D.Resource or SpotLight3D.Resource;
            }
        }

        if (resize2D)
            _shadowManager?.EnsureShadowMap2DResolution(resolution);
        if (resizeCube)
            _shadowManager?.EnsureCubeResolution(resolution);
    }

    internal void EnsureEnvironmentTarget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _viewport?.EnsureEnvironmentTarget();
    }

    private void ReplaceResources(
        int width,
        int height,
        int requested,
        bool initializeShadows,
        int? maxSampleCount = null,
        bool allocateDepthResolve = false,
        Exception? priorFailure = null,
        bool releaseExistingFirst = false)
    {
        int targetSampleCount = maxSampleCount is { } cap
            ? Math.Max(1, Math.Min(requested, cap))
            : requested;
        int sampleCount = targetSampleCount > 1
            ? Math.Max(1, _context.GetSupportedSampleCount(targetSampleCount, s_sampledAttachmentFormats))
            : 1;

        if (releaseExistingFirst && _viewport is { } existingViewport)
        {
            _viewport = null;
            _hasRenderedDepth = false;
            _hasResolvedDepth = false;
            _hasExportedDepth = false;
            _hasGizmoOverlay = false;
            _pendingDepthResolveFallback = null;
            Width = 0;
            Height = 0;
            RenderNode3D.DisposeResources([existingViewport]);
            if (ReferenceEquals(_context, GraphicsContextFactory.SharedContext))
                GpuResourceReclaimQueue.FlushAndDrain();
            _context.WaitIdle();
        }

        Exception? sampleAllocationFailure = priorFailure;
        ViewportResources? viewport = null;
        ShadowManager? shadows = null;
        try
        {
            if (initializeShadows)
            {
                shadows = new ShadowManager(_context, _shaderCompiler);
                shadows.Initialize();
            }

            while (true)
            {
                viewport = new ViewportResources(_context, _shaderCompiler);
                try
                {
                    viewport.Initialize(width, height, sampleCount, allocateDepthResolve);
                    break;
                }
                catch (Exception failure) when (sampleCount > 1)
                {
                    sampleAllocationFailure ??= failure;
                    ViewportResources failedViewport = viewport;
                    viewport = null;
                    failedViewport.Dispose();
                    // The backend may defer releases behind recorded work. Reclaim the failed
                    // viewport's memory before asking it for the next set of attachments.
                    _context.WaitIdle();
                    sampleCount /= 2;
                }
            }
        }
        catch
        {
            RenderNode3D.DisposeResources([viewport, shadows]);
            throw;
        }

        ViewportResources? oldViewport = _viewport;
        ShadowManager? oldShadows = initializeShadows ? _shadowManager : null;
        // Replacements need an owner even if retiring the old viewport throws.
        _viewport = viewport;
        _shadowManager = shadows ?? _shadowManager;
        Width = width;
        Height = height;
        RequestedSampleCount = requested;
        SampleCount = sampleCount;
        LastSampleAllocationFailure = sampleAllocationFailure;
        _hasRenderedDepth = false;
        _hasResolvedDepth = false;
        _hasExportedDepth = false;
        _hasGizmoOverlay = false;
        _pendingDepthResolveFallback = null;

        RenderNode3D.DisposeResources([oldViewport, oldShadows]);
    }

    // Rebuilds the viewport with a depth resolve pass and at most maxSampleCount samples, after a resolve failed.
    private void StepDownForDepthResolve(int maxSampleCount, Exception failure)
    {
        _context.WaitIdle();
        ReplaceResources(
            Width,
            Height,
            RequestedSampleCount,
            initializeShadows: false,
            maxSampleCount: maxSampleCount,
            allocateDepthResolve: true,
            priorFailure: failure,
            releaseExistingFirst: true);
    }

    public void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget = null,
        GizmoMode gizmoMode = GizmoMode.None)
        => Render(compositionContext, camera, objects, lights, backgroundColor, ambientColor,
            ambientIntensity, gizmoTarget, gizmoMode, skybox: null);

    public void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget,
        GizmoMode gizmoMode,
        Skybox3D.Resource? skybox)
        => Render(compositionContext, camera, objects, lights, backgroundColor, ambientColor,
            ambientIntensity, gizmoTarget, gizmoMode, skybox, exportDepth: false, separateGizmoOverlay: false);

    public void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget,
        GizmoMode gizmoMode,
        Skybox3D.Resource? skybox,
        bool exportDepth,
        bool separateGizmoOverlay = false,
        GizmoSpace? gizmoSpace = null,
        IReadOnlyList<Object3D.Resource>? gizmoTargets = null)
        => Render(
            compositionContext,
            camera,
            objects,
            lights,
            backgroundColor,
            ambientColor,
            ambientIntensity,
            gizmoTarget,
            gizmoMode,
            skybox,
            exportDepth,
            separateGizmoOverlay,
            gizmoSpace,
            gizmoTargets,
            showLightMarkers: false,
            selectedLightId: null);

    internal void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget,
        GizmoMode gizmoMode,
        Skybox3D.Resource? skybox,
        bool exportDepth,
        bool separateGizmoOverlay,
        GizmoSpace? gizmoSpace,
        IReadOnlyList<Object3D.Resource>? gizmoTargets,
        bool showLightMarkers,
        Guid? selectedLightId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _hasRenderedDepth = false;
        _hasResolvedDepth = false;
        _hasExportedDepth = false;
        _hasGizmoOverlay = false;
        TransparentEntryCount = 0;
        if (_viewport is not { } viewport || _shadowManager == null)
            return;

        // The passes keep one set of uniform buffers and descriptor sets, which the CPU writes again for every frame,
        // so the device has to be done with this renderer's previous frame first.
        _vulkan?.WaitForSubmission(_lastFrameSerial);
        using var frame = new FrameScope(this);

        if (_pendingDepthResolveFallback is { } pending)
        {
            _pendingDepthResolveFallback = null;
            StepDownForDepthResolve(pending.MaxSampleCount, pending.Failure);
            viewport = _viewport!;
        }

        _lastCamera = camera;
        _lastObjects = objects;
        _lastLights = lights;

        float aspectRatio = (float)Width / Height;

        using var opaqueObjects = new PooledList<Object3D.Resource>();
        using var transparentObjects = new PooledList<TransparentObjectEntry>();
        var frustum = new ViewFrustum(camera.GetViewMatrix() * camera.GetProjectionMatrix(aspectRatio));
        SeparateObjectsByTransparency(objects, camera, frustum, opaqueObjects, transparentObjects);
        TransparentEntryCount = transparentObjects.Count;

        var (sceneCenter, sceneRadius) = CalculateSceneBounds(objects);

        _shadowManager.SurfaceDensity = SurfaceDensity;
        var lightToShadowIndex = _shadowManager.RenderShadows(lights, objects, sceneCenter, sceneRadius);
        var shadowUbo = _shadowManager.GetShadowUBO();

        using var lightDataList = new PooledList<LightData>();
        CollectLightData(lights, lightToShadowIndex, lightDataList);

        viewport.Geometry.Execute(compositionContext, camera, opaqueObjects, aspectRatio, lightDataList, ambientColor, ambientIntensity, SurfaceDensity);
        viewport.Geometry.PrepareForSampling();

        bool ambientOcclusionEnabled = IsAmbientOcclusionEnabled(AmbientOcclusion, AmbientOcclusionRadius);
        if (ambientOcclusionEnabled)
        {
            viewport.EnsureAmbientOcclusionTarget();
            viewport.AmbientOcclusion!.Execute(camera, aspectRatio, AmbientOcclusionRadius);
            viewport.AmbientOcclusion.PrepareForSampling();
        }

        ITexture2D? skyBackground = skybox is { IsEnabled: true, ShowBackground: true, Opacity: > 0 }
            ? viewport.RenderSkybox(camera, skybox, SurfaceDensity)
            : null;
        // Also at intensity 0: the skybox still replaces the ambient color, so a fade does not jump at its end.
        var environment = skybox is { IsEnabled: true, LightsScene: true, Opacity: > 0 }
            ? viewport.UpdateEnvironment(skybox, SurfaceDensity)
            : null;
        viewport.Lighting.BindGBuffer(viewport.Geometry);
        viewport.Lighting.BindShadowMaps(_shadowManager);
        viewport.Lighting.Execute(camera, lightDataList, backgroundColor, ambientColor, ambientIntensity, shadowUbo,
            skyBackground, environment?.Prefiltered, environment?.Irradiance,
            MathF.Max(skybox?.LightingIntensity ?? 0f, 0f),
            ambientOcclusionEnabled ? viewport.AmbientOcclusion!.OutputTexture : null,
            ambientOcclusionEnabled ? AmbientOcclusion : 0f);

        if (transparentObjects.Count > 0)
        {
            // Transparent fragments blend per sample over averaged lighting. At an opaque silhouette,
            // a transparent object behind it can tint the opaque share of the pixel.
            viewport.Transparent.Execute(compositionContext, camera, transparentObjects, lightDataList,
                ambientColor, ambientIntensity, aspectRatio, SurfaceDensity,
                environment?.Prefiltered, environment?.Irradiance,
                MathF.Max(skybox?.LightingIntensity ?? 0f, 0f));
        }

        if (exportDepth)
        {
            try
            {
                viewport.ExportDepth(camera, aspectRatio, transparentObjects, compositionContext, SurfaceDensity);
                _hasExportedDepth = true;
            }
            catch (Exception failure) when (SampleCount > 1 && viewport.DepthExport == null)
            {
                StepDownForDepthResolve(SampleCount / 2, LastSampleAllocationFailure ?? failure);
                Render(
                    compositionContext,
                    camera,
                    objects,
                    lights,
                    backgroundColor,
                    ambientColor,
                    ambientIntensity,
                    gizmoTarget,
                    gizmoMode,
                    skybox,
                    exportDepth,
                    separateGizmoOverlay,
                    gizmoSpace,
                    gizmoTargets,
                    showLightMarkers,
                    selectedLightId);
                return;
            }
        }

        List<LightMarker>? lightMarkers = showLightMarkers || selectedLightId.HasValue
            ? LightGizmo.CreateMarkers(camera, lights, aspectRatio)
            : null;
        LightMarker? selectedLightMarker = null;
        if (selectedLightId is { } selectedId && lightMarkers is not null)
        {
            foreach (LightMarker marker in lightMarkers)
            {
                if (marker.Light.GetOriginal()?.Id.Value == selectedId)
                {
                    selectedLightMarker = marker;
                    break;
                }
            }
        }

        IReadOnlyList<LightMarker>? markersToDraw = showLightMarkers ? lightMarkers : null;
        bool hasMarkers = markersToDraw is { Count: > 0 };
        bool hasObjectGizmo = gizmoTarget != null && gizmoMode != GizmoMode.None;
        bool hasLightGizmo = selectedLightMarker.HasValue && gizmoMode != GizmoMode.None;
        bool hasGizmo = hasObjectGizmo || hasLightGizmo;
        bool hasGizmoOrMarkers = hasGizmo || hasMarkers;
        Guid? gizmoLightId = hasLightGizmo ? selectedLightId : null;
        GizmoSpace effectiveGizmoSpace = gizmoSpace ?? (gizmoMode == GizmoMode.Translate ? GizmoSpace.World : GizmoSpace.Local);
        Vector3 gizmoPosition = Vector3.Zero;
        Quaternion gizmoOrientation = Quaternion.Identity;
        List<Vector3>? secondaryMarkerPositions = null;
        if (hasGizmo)
        {
            if (hasLightGizmo && selectedLightMarker is { } marker)
            {
                gizmoPosition = marker.Position;
                gizmoOrientation = marker.Orientation;
            }
            else if (gizmoTargets is { Count: > 1 })
            {
                List<Object3D.Resource> topmost = FilterTopmostSelected(objects, gizmoTargets);
                if (topmost.Count > 1)
                {
                    gizmoPosition = ComputeSelectionPivot(objects, topmost);
                    secondaryMarkerPositions = new List<Vector3>(topmost.Count);
                    foreach (Object3D.Resource item in topmost)
                        secondaryMarkerPositions.Add(GetWorldPosition(objects, item));
                    gizmoOrientation = GetWorldOrientation(objects, gizmoTarget!);
                }
                else if (topmost.Count == 1)
                {
                    gizmoPosition = GetWorldPosition(objects, topmost[0]);
                    gizmoOrientation = GetWorldOrientation(objects, topmost[0]);
                }
                else
                {
                    gizmoPosition = GetWorldPosition(objects, gizmoTarget!);
                    gizmoOrientation = GetWorldOrientation(objects, gizmoTarget!);
                }
            }
            else
            {
                gizmoPosition = GetWorldPosition(objects, gizmoTarget!);
                gizmoOrientation = GetWorldOrientation(objects, gizmoTarget!);
            }
        }

        if (hasGizmoOrMarkers)
        {
            // Snapshot scene depth before GizmoPass clears Geometry.DepthTexture for its handles.
            try
            {
                viewport.ResolveDepth();
                _hasResolvedDepth = true;
            }
            catch (Exception failure) when (SampleCount > 1 && viewport.DepthResolve == null)
            {
                StepDownForDepthResolve(SampleCount / 2, LastSampleAllocationFailure ?? failure);
                Render(
                    compositionContext,
                    camera,
                    objects,
                    lights,
                    backgroundColor,
                    ambientColor,
                    ambientIntensity,
                    gizmoTarget,
                    gizmoMode,
                    skybox,
                    exportDepth,
                    separateGizmoOverlay,
                    gizmoSpace,
                    gizmoTargets,
                    showLightMarkers,
                    selectedLightId);
                return;
            }

            if (!separateGizmoOverlay)
            {
                viewport.Gizmo.Execute(
                    camera,
                    gizmoTarget,
                    gizmoPosition,
                    gizmoOrientation,
                    gizmoMode,
                    effectiveGizmoSpace,
                    aspectRatio,
                    clearColor: false,
                    secondaryMarkerPositions: secondaryMarkerPositions,
                    lightMarkers: markersToDraw,
                    selectedLightId: gizmoLightId);
            }
        }

        viewport.Lighting.OutputTexture!.PrepareForSampling();
        viewport.Flip.Execute();
        viewport.Flip.PrepareForSampling();

        _context.CopyTexture(viewport.Flip.OutputTexture!, viewport.Output);

        if (hasGizmoOrMarkers && separateGizmoOverlay)
        {
            viewport.Gizmo.Execute(
                camera,
                gizmoTarget,
                gizmoPosition,
                gizmoOrientation,
                gizmoMode,
                effectiveGizmoSpace,
                aspectRatio,
                clearColor: true,
                secondaryMarkerPositions: secondaryMarkerPositions,
                lightMarkers: markersToDraw,
                selectedLightId: gizmoLightId);
            viewport.Lighting.OutputTexture!.PrepareForSampling();
            viewport.Flip.Execute();
            viewport.Flip.PrepareForSampling();
            _context.CopyTexture(viewport.Flip.OutputTexture!, viewport.EnsureGizmoOutput());
            _hasGizmoOverlay = true;
        }

        _hasRenderedDepth = true;
    }

    /// <summary>Remembers, also when a pass throws, the submission that covers what the frame recorded.</summary>
    private readonly ref struct FrameScope(Renderer3D owner)
    {
        public void Dispose() => owner._lastFrameSerial = owner._vulkan?.PendingSubmissionSerial ?? 0;
    }

    /// <summary>
    /// Converts the enabled lights to shader-compatible <see cref="LightData"/>, at most
    /// <see cref="RenderContext3D.MaxLights"/>, giving each light that casts a shadow its shadow index.
    /// </summary>
    /// <remarks>The light index counts disabled lights too, because the shadow manager keys its map by list index.</remarks>
    private static void CollectLightData(
        IReadOnlyList<Light3D.Resource> lights,
        Dictionary<int, int> lightToShadowIndex,
        PooledList<LightData> lightDataList)
    {
        int lightIndex = 0;
        foreach (var light in lights)
        {
            if (!light.IsEnabled)
            {
                lightIndex++;
                continue;
            }

            var lightData = LightData.FromLight(light);

            if (lightToShadowIndex.TryGetValue(lightIndex, out int shadowIdx))
            {
                lightData.ShadowIndex = shadowIdx;
            }

            lightDataList.Add(lightData);
            lightIndex++;

            if (lightDataList.Count >= RenderContext3D.MaxLights)
                break;
        }
    }

    /// <summary>
    /// Separates objects into opaque and transparent lists, the latter one entry per transparent part.
    /// Transparent parts are sorted by depth along the camera's view (far to near); parts at the same depth,
    /// such as unmoved 2D cards, keep the scene's order, as 2D drawing would. An object's parts share its depth,
    /// so they keep their own order.
    /// </summary>
    private static void SeparateObjectsByTransparency(
        IReadOnlyList<Object3D.Resource> objects, Camera3D.Resource camera, ViewFrustum frustum,
        PooledList<Object3D.Resource> opaqueObjects, PooledList<TransparentObjectEntry> transparentEntries)
    {
        foreach (var obj in objects)
        {
            if (obj.IsEnabled)
                opaqueObjects.Add(obj);
        }

        Object3DTraversal.ForEachEnabled(objects, (obj, world) =>
        {
            for (int part = 0; part < obj.PartCount; part++)
            {
                if (obj.GetPartMaterial(part)?.IsTransparent != true)
                    continue;

                Mesh.Resource? mesh = obj.GetPartMesh(part);
                if (mesh is { VertexCount: > 0 } && !frustum.MayContain(mesh.GetBoundingBox(), world))
                    continue;

                transparentEntries.Add(new TransparentObjectEntry
                {
                    Object = obj,
                    WorldMatrix = world,
                    DistanceToCamera = GizmoHitTester.GetViewDepth(
                        camera.Position,
                        camera.Target,
                        float.NegativeInfinity,
                        world.Translation),
                    Order = transparentEntries.Count,
                    Part = part,
                });
            }
        });

        transparentEntries.Sort(static (a, b) =>
        {
            int byDepth = b.DistanceToCamera.CompareTo(a.DistanceToCamera);
            return byDepth != 0 ? byDepth : a.Order.CompareTo(b.Order);
        });
    }

    /// <summary>
    /// Calculates the bounding sphere of all visible objects in the scene.
    /// Used for directional light shadow mapping.
    /// </summary>
    private static (Vector3 Center, float Radius) CalculateSceneBounds(IReadOnlyList<Object3D.Resource> objects)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);

        Object3DTraversal.ForEachEnabled(objects, (obj, world) =>
        {
            for (int part = 0; part < obj.PartCount; part++)
            {
                // Only shadow casters and lit receivers need to be in the shadow map; a transparent surface such
                // as a 2D card does not sample it.
                bool takesPartInShadows = obj.PartCastsVisibleShadow(part)
                    || (obj.ReceiveShadows && obj.GetPartMaterial(part)?.IsTransparent != true);
                if (takesPartInShadows && obj.GetPartMesh(part) is { VertexCount: > 0 } mesh)
                {
                    BoundingBox box = mesh.GetBoundingBox();
                    for (int i = 0; i < 8; i++)
                    {
                        var corner = new Vector3(
                            (i & 1) == 0 ? box.Min.X : box.Max.X,
                            (i & 2) == 0 ? box.Min.Y : box.Max.Y,
                            (i & 4) == 0 ? box.Min.Z : box.Max.Z);
                        Vector3 transformed = Vector3.Transform(corner, world);
                        min = Vector3.Min(min, transformed);
                        max = Vector3.Max(max, transformed);
                    }
                }
            }
        });

        if (min.X == float.MaxValue)
            return (Vector3.Zero, 1f);

        var center = (min + max) * 0.5f;
        var radius = Math.Max(Vector3.Distance(min, max) * 0.5f, 1f);
        return (center, radius);
    }

    /// <summary>
    /// Where <paramref name="target"/> sits in the scene, with the transforms of the groups it is nested in.
    /// </summary>
    internal static Vector3 GetWorldPosition(IReadOnlyList<Object3D.Resource> roots, Object3D.Resource target)
    {
        return (target.GetWorldMatrix() * GetParentWorldMatrix(roots, target)).Translation;
    }

    /// <summary>
    /// How <paramref name="target"/> is turned in the scene: its own rotation followed by the rotation of the
    /// groups it is nested in, without their scale.
    /// </summary>
    internal static Quaternion GetWorldOrientation(IReadOnlyList<Object3D.Resource> roots, Object3D.Resource target)
    {
        Quaternion local = Quaternion.CreateFromYawPitchRoll(
            target.Rotation.Y * MathF.PI / 180f,
            target.Rotation.X * MathF.PI / 180f,
            target.Rotation.Z * MathF.PI / 180f);
        return Quaternion.Concatenate(local, GetRotation(GetParentWorldMatrix(roots, target)));
    }

    // The rotation part of a transform that may also scale unevenly or shear: its axes made orthonormal.
    internal static Quaternion GetRotation(Matrix4x4 matrix)
    {
        var x = new Vector3(matrix.M11, matrix.M12, matrix.M13);
        var y = new Vector3(matrix.M21, matrix.M22, matrix.M23);
        if (x.LengthSquared() < 1e-12f || y.LengthSquared() < 1e-12f)
            return Quaternion.Identity;

        x = Vector3.Normalize(x);
        y -= x * Vector3.Dot(x, y);
        if (y.LengthSquared() < 1e-12f)
            return Quaternion.Identity;

        y = Vector3.Normalize(y);
        Vector3 z = Vector3.Cross(x, y);
        var rotation = new Matrix4x4(
            x.X, x.Y, x.Z, 0,
            y.X, y.Y, y.Z, 0,
            z.X, z.Y, z.Z, 0,
            0, 0, 0, 1);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rotation));
    }

    /// <summary>
    /// The combined transform of the groups <paramref name="target"/> is nested in, or the identity for an
    /// object at the root.
    /// </summary>
    internal static Matrix4x4 GetParentWorldMatrix(IReadOnlyList<Object3D.Resource> roots, Object3D.Resource target)
    {
        return TryFindParentMatrix(roots, target, Matrix4x4.Identity, out Matrix4x4 parent)
            ? parent
            : Matrix4x4.Identity;

        static bool TryFindParentMatrix(
            IReadOnlyList<Object3D.Resource> objects,
            Object3D.Resource target,
            Matrix4x4 parentMatrix,
            out Matrix4x4 parent)
        {
            foreach (Object3D.Resource obj in objects)
            {
                if (ReferenceEquals(obj, target))
                {
                    parent = parentMatrix;
                    return true;
                }

                if (TryFindParentMatrix(obj.GetChildResources(), target, obj.GetWorldMatrix() * parentMatrix, out parent))
                    return true;
            }

            parent = default;
            return false;
        }
    }

    /// <summary>
    /// Removes any selected object that is a descendant of another selected object so batch transforms do not
    /// double-apply to nested children.
    /// </summary>
    internal static List<Object3D.Resource> FilterTopmostSelected(
        IReadOnlyList<Object3D.Resource> roots,
        IReadOnlyList<Object3D.Resource> selected)
    {
        if (selected.Count <= 1)
            return [.. selected];

        var selectedSet = new HashSet<Object3D.Resource>(selected, ReferenceEqualityComparer.Instance);
        var topmost = new List<Object3D.Resource>(selected.Count);
        CollectTopmost(roots, selectedSet, ancestorSelected: false, topmost);
        return topmost;

        static void CollectTopmost(
            IReadOnlyList<Object3D.Resource> nodes,
            HashSet<Object3D.Resource> selectedSet,
            bool ancestorSelected,
            List<Object3D.Resource> output)
        {
            foreach (Object3D.Resource obj in nodes)
            {
                if (!obj.IsEnabled)
                    continue;

                bool isSelected = selectedSet.Contains(obj);
                if (isSelected && !ancestorSelected)
                    output.Add(obj);

                CollectTopmost(obj.GetChildResources(), selectedSet, ancestorSelected || isSelected, output);
            }
        }
    }

    /// <summary>
    /// Computes the shared world-space pivot (centroid of world origins) for the given selected objects.
    /// </summary>
    internal static Vector3 ComputeSelectionPivot(
        IReadOnlyList<Object3D.Resource> roots,
        IReadOnlyList<Object3D.Resource> selected)
    {
        if (selected.Count == 0)
            return Vector3.Zero;

        List<Object3D.Resource> topmost = FilterTopmostSelected(roots, selected);
        if (topmost.Count == 0)
            topmost = [.. selected];

        Vector3 sum = Vector3.Zero;
        foreach (Object3D.Resource obj in topmost)
            sum += GetWorldPosition(roots, obj);

        return sum / topmost.Count;
    }

    /// <summary>
    /// Computes the combined world-space bounding box of <paramref name="targets"/> (including all nested children),
    /// or of all enabled objects in <paramref name="roots"/> when <paramref name="targets"/> is null or empty.
    /// </summary>
    internal static bool TryComputeWorldBounds(
        IReadOnlyList<Object3D.Resource> roots,
        IReadOnlyList<Object3D.Resource>? targets,
        out BoundingBox bounds)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        bool hasAnyPoint = false;

        HashSet<Object3D.Resource>? targetSet = targets is { Count: > 0 }
            ? new HashSet<Object3D.Resource>(targets, ReferenceEqualityComparer.Instance)
            : null;

        AccumulateBounds(roots, Matrix4x4.Identity, targetSet, inTargetSubtree: targetSet is null, ref min, ref max, ref hasAnyPoint);

        if (!hasAnyPoint)
        {
            bounds = default;
            return false;
        }

        bounds = new BoundingBox(min, max);
        return true;

        static void AccumulateBounds(
            IReadOnlyList<Object3D.Resource> nodes,
            Matrix4x4 parentMatrix,
            HashSet<Object3D.Resource>? targetSet,
            bool inTargetSubtree,
            ref Vector3 min,
            ref Vector3 max,
            ref bool hasAnyPoint)
        {
            foreach (Object3D.Resource obj in nodes)
            {
                if (!obj.IsEnabled)
                    continue;

                Matrix4x4 world = obj.GetWorldMatrix() * parentMatrix;
                bool include = inTargetSubtree || (targetSet != null && targetSet.Contains(obj));

                if (include)
                {
                    bool addedMesh = false;
                    for (int part = 0; part < obj.PartCount; part++)
                    {
                        if (obj.GetPartMesh(part) is { VertexCount: > 0 } mesh)
                        {
                            BoundingBox box = mesh.GetBoundingBox();
                            for (int i = 0; i < 8; i++)
                            {
                                var corner = new Vector3(
                                    (i & 1) == 0 ? box.Min.X : box.Max.X,
                                    (i & 2) == 0 ? box.Min.Y : box.Max.Y,
                                    (i & 4) == 0 ? box.Min.Z : box.Max.Z);
                                Vector3 transformed = Vector3.Transform(corner, world);
                                min = Vector3.Min(min, transformed);
                                max = Vector3.Max(max, transformed);
                                hasAnyPoint = true;
                                addedMesh = true;
                            }
                        }
                    }

                    if (!addedMesh && obj.GetChildResources().Count == 0)
                    {
                        Vector3 pos = world.Translation;
                        min = Vector3.Min(min, pos);
                        max = Vector3.Max(max, pos);
                        hasAnyPoint = true;
                    }
                }

                AccumulateBounds(obj.GetChildResources(), world, targetSet, include, ref min, ref max, ref hasAnyPoint);
            }
        }
    }

    public SKSurface? CreateSkiaSurface()
    {
        ITexture2D? output = _viewport?.Output;
        output?.PrepareForSkiaSampling(requireCompletion: false);
        return output?.CreateSkiaSurface();
    }

    internal ITexture2D? ExportedDepthTexture => _hasExportedDepth ? _viewport?.DepthExport?.OutputTexture : null;

    internal SKSurface? CreateGizmoOverlaySkiaSurface()
    {
        if (!_hasGizmoOverlay)
            return null;

        ITexture2D? output = _viewport?.GizmoOutput;
        output?.PrepareForSkiaSampling(requireCompletion: false);
        return output?.CreateSkiaSurface();
    }

    internal bool TryCopyDepth(Span<float> destination, out PixelSize size)
    {
        size = default;
        if (_disposed || !_hasRenderedDepth || _viewport is not { } viewport) return false;
        size = new PixelSize(Width, Height);
        if (destination.Length < (long)size.Width * size.Height) return false;

        ITexture2D depth;
        if (_hasResolvedDepth)
        {
            depth = viewport.DepthResolve!.OutputTexture!;
        }
        else if (SampleCount > 1)
        {
            if (_pendingDepthResolveFallback != null)
                return false;

            try
            {
                depth = viewport.ResolveDepth();
                _hasResolvedDepth = true;
            }
            catch (Exception failure) when (viewport.DepthResolve == null)
            {
                // Keep the already-rendered viewport intact so CreateSkiaSurface/DownloadPixels stay valid
                // for this frame, and step down sample count with DepthResolve on the next Render.
                _pendingDepthResolveFallback = (SampleCount / 2, LastSampleAllocationFailure ?? failure);
                return false;
            }
        }
        else
        {
            depth = viewport.Geometry.DepthTexture!;
        }

        var data = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(depth.DownloadPixels());
        // Mirror the final color pass, which flips the offscreen framebuffer vertically.
        for (int y = 0; y < size.Height; y++)
            data.Slice((size.Height - 1 - y) * size.Width, size.Width).CopyTo(destination.Slice(y * size.Width));
        return true;
    }

    public byte[] DownloadPixels()
    {
        return _viewport?.Output.DownloadPixels() ?? [];
    }

    public Object3D.Resource? HitTest(Point screenPoint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_lastCamera == null || _lastObjects == null || _lastObjects.Count == 0)
            return null;

        return HitTester3D.HitTest(ToDevice(screenPoint), Width, Height, _lastCamera, _lastObjects, SurfaceDensity);
    }

    /// <summary>
    /// Performs hit testing and returns the path from root to the hit object.
    /// </summary>
    /// <param name="screenPoint">The point in LOGICAL render coordinates (<c>Scene3D.RenderWidth/Height</c> space).</param>
    /// <returns>A list representing the path from root to the hit object, or empty if none.</returns>
    public IReadOnlyList<Object3D.Resource> HitTestWithPath(Point screenPoint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_lastCamera == null || _lastObjects == null || _lastObjects.Count == 0)
            return [];

        return HitTester3D.HitTestWithPath(ToDevice(screenPoint), Width, Height, _lastCamera, _lastObjects, SurfaceDensity);
    }

    public GizmoAxis GizmoHitTest(Point screenPoint, Object3D.Resource? gizmoTarget, GizmoMode gizmoMode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_lastCamera == null || gizmoTarget == null || gizmoMode == GizmoMode.None)
            return GizmoAxis.None;

        return GizmoHitTester.HitTest(
            ToDevice(screenPoint),
            Width,
            Height,
            _lastCamera,
            GetWorldPosition(_lastObjects ?? [], gizmoTarget),
            GetWorldOrientation(_lastObjects ?? [], gizmoTarget),
            gizmoMode);
    }

    public GizmoAxis GizmoHitTest(
        Point screenPoint,
        Vector3 gizmoPosition,
        Quaternion gizmoOrientation,
        GizmoMode gizmoMode,
        GizmoSpace gizmoSpace)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_lastCamera == null || gizmoMode == GizmoMode.None)
            return GizmoAxis.None;

        return GizmoHitTester.HitTest(
            ToDevice(screenPoint),
            Width,
            Height,
            _lastCamera,
            gizmoPosition,
            gizmoOrientation,
            gizmoMode,
            gizmoSpace);
    }

    internal GizmoAxis GizmoHitTest(Point screenPoint, LightMarker marker, GizmoMode gizmoMode, GizmoSpace gizmoSpace)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_lastCamera == null)
            return GizmoAxis.None;

        return GizmoHitTester.HitTest(
            ToDevice(screenPoint),
            Width,
            Height,
            _lastCamera,
            marker.Position,
            marker.Orientation,
            gizmoMode,
            gizmoSpace,
            LightGizmo.HasRollRing(isLight: true, gizmoMode, gizmoSpace));
    }

    internal LightMarker? LightMarkerHitTest(Point screenPoint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_lastCamera == null || _lastLights == null || Width <= 0 || Height <= 0)
            return null;

        List<LightMarker> markers = LightGizmo.CreateMarkers(_lastCamera, _lastLights, (float)Width / Height);
        if (markers.Count == 0)
            return null;

        return LightGizmo.HitTest(ToDevice(screenPoint), Width, Height, _lastCamera, markers);
    }

    internal LightMarker? FindLightMarker(Guid lightId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_lastCamera == null || _lastLights == null || Width <= 0 || Height <= 0)
            return null;

        foreach (LightMarker marker in LightGizmo.CreateMarkers(_lastCamera, _lastLights, (float)Width / Height))
        {
            if (marker.Light.GetOriginal()?.Id.Value == lightId)
                return marker;
        }

        return null;
    }

    // Logical input -> device px to match Width/Height (see SurfaceDensity).
    private Point ToDevice(Point logicalPoint) =>
        SurfaceDensity == 1f ? logicalPoint : logicalPoint * SurfaceDensity;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        RenderNode3D.DisposeResources([_viewport, _shadowManager, _shaderCompiler as IDisposable]);
    }

    private sealed class ViewportResources(IGraphicsContext context, IShaderCompiler compiler) : IDisposable
    {
        private SkyboxPass? _skybox;
        private EnvironmentLightingPass? _environment;
        private AmbientOcclusionPass? _ambientOcclusion;
        private BackgroundCapturePass? _backgroundCapture;

        public GeometryPass Geometry { get; private set; } = null!;
        public LightingPass Lighting { get; private set; } = null!;
        public TransparentPass Transparent { get; private set; } = null!;
        public GizmoPass Gizmo { get; private set; } = null!;
        public FlipPass Flip { get; private set; } = null!;
        public DepthResolvePass? DepthResolve { get; private set; }
        public DepthExportPass? DepthExport { get; private set; }
        public ITexture2D? GizmoOutput { get; private set; }
        public ITexture2D Output { get; private set; } = null!;

        public void Initialize(int width, int height, int sampleCount, bool allocateDepthResolve = false)
        {
            Geometry = new GeometryPass(context, compiler, sampleCount);
            Geometry.Initialize(width, height);
            ITexture2D depth = Geometry.DepthTexture!;

            Lighting = new LightingPass(context, compiler, depth);
            Lighting.Initialize(width, height);
            ITexture2D litColor = Lighting.OutputTexture!;

            Transparent = new TransparentPass(
                context, compiler, depth, Geometry.PositionTexture!, EnsureBackgroundCaptureTarget);
            Transparent.SetColorTexture(litColor);
            Transparent.Initialize(width, height);

            Gizmo = new GizmoPass(context, compiler, depth);
            Gizmo.Initialize(width, height);
            Gizmo.SetColorTexture(litColor);

            Flip = new FlipPass(context, compiler);
            Flip.SetInputTexture(litColor);
            Flip.Initialize(width, height);

            Output = context.CreateTexture2D(width, height, TextureFormat.RGBA16Float);

            if (allocateDepthResolve)
                EnsureDepthResolve();
        }

        private DepthResolvePass EnsureDepthResolve()
        {
            if (DepthResolve != null)
                return DepthResolve;

            var pass = new DepthResolvePass(context, compiler, Geometry.DepthTexture!);
            try
            {
                pass.Initialize(Output.Width, Output.Height);
            }
            catch
            {
                pass.Dispose();
                throw;
            }

            DepthResolve = pass;
            return pass;
        }

        public ITexture2D ResolveDepth()
        {
            DepthResolvePass pass = EnsureDepthResolve();
            pass.Execute();
            return pass.OutputTexture!;
        }

        private DepthExportPass EnsureDepthExport()
        {
            if (DepthExport != null)
                return DepthExport;

            var pass = new DepthExportPass(context, compiler, Geometry.DepthTexture!);
            try
            {
                pass.Initialize(Output.Width, Output.Height);
            }
            catch
            {
                pass.Dispose();
                throw;
            }

            DepthExport = pass;
            return pass;
        }

        public ITexture2D ExportDepth(
            Camera3D.Resource camera,
            float aspectRatio,
            IReadOnlyList<TransparentObjectEntry> transparentObjects,
            CompositionContext compositionContext,
            float surfaceDensity)
        {
            DepthExportPass pass = EnsureDepthExport();
            pass.Execute(camera, aspectRatio, transparentObjects, compositionContext, surfaceDensity);
            return pass.OutputTexture!;
        }

        public ITexture2D EnsureGizmoOutput()
            => GizmoOutput ??= context.CreateTexture2D(Output.Width, Output.Height, TextureFormat.RGBA16Float);

        public bool HasSkyboxTarget => _skybox != null;
        public bool HasAmbientOcclusionTarget => _ambientOcclusion != null;
        public AmbientOcclusionPass? AmbientOcclusion => _ambientOcclusion;
        public bool HasEnvironmentTarget => _environment != null;
        public int EnvironmentCaptureCount => _environment?.CaptureCount ?? 0;

        public void EnsureAmbientOcclusionTarget()
        {
            if (_ambientOcclusion != null)
                return;

            var pass = new AmbientOcclusionPass(
                context, compiler, Geometry.PositionTexture!, Geometry.NormalMetallicTexture!);
            try
            {
                pass.Initialize(Output.Width, Output.Height);
            }
            catch
            {
                pass.Dispose();
                throw;
            }

            _ambientOcclusion = pass;
        }

        public BackgroundCapturePass EnsureBackgroundCaptureTarget()
        {
            if (_backgroundCapture != null)
                return _backgroundCapture;

            var pass = new BackgroundCapturePass(context, compiler);
            try
            {
                pass.Initialize(Output.Width, Output.Height);
            }
            catch
            {
                pass.Dispose();
                throw;
            }

            _backgroundCapture = pass;
            return pass;
        }

        public void EnsureSkyboxTarget()
        {
            if (_skybox != null)
                return;

            var pass = new SkyboxPass(context, compiler);
            try
            {
                pass.Initialize(Output.Width, Output.Height);
            }
            catch
            {
                pass.Dispose();
                throw;
            }

            _skybox = pass;
        }

        public void EnsureEnvironmentTarget()
        {
            if (_environment != null)
                return;

            if (_skybox?.RenderPass is not { } captureRenderPass)
                throw new InvalidOperationException("The skybox target must exist before the environment target.");

            var pass = new EnvironmentLightingPass(context, compiler, captureRenderPass);
            try
            {
                pass.Initialize(EnvironmentLightingPass.CaptureSize, EnvironmentLightingPass.CaptureSize);
            }
            catch
            {
                pass.Dispose();
                throw;
            }

            _environment = pass;
        }

        public ITexture2D? RenderSkybox(Camera3D.Resource camera, Skybox3D.Resource skybox, float surfaceDensity)
        {
            EnsureSkyboxTarget();
            return _skybox!.Execute(camera, skybox, surfaceDensity);
        }

        public (ITextureCubeArray Prefiltered, ITextureCube Irradiance)? UpdateEnvironment(
            Skybox3D.Resource skybox, float surfaceDensity)
        {
            EnsureSkyboxTarget();
            EnsureEnvironmentTarget();
            return _environment!.Update(skybox, surfaceDensity);
        }

        public void Dispose()
        {
            IDisposable? gizmoOutput = RetireSkiaOutput(GizmoOutput);
            IDisposable? output = RetireSkiaOutput(Output);
            RenderNode3D.DisposeResources([Flip, DepthResolve, DepthExport, Gizmo, Transparent, Lighting,
                _environment, _skybox, _ambientOcclusion, _backgroundCapture, Geometry, gizmoOutput, output]);
        }

        private IDisposable? RetireSkiaOutput(ITexture2D? texture)
        {
            if (texture is null || !texture.RequiresSkiaFlushForBackendInterop)
                return texture;

            if (ReferenceEquals(context, GraphicsContextFactory.SharedContext))
            {
                long approximateBytes = (long)texture.Width * texture.Height * texture.Format.BytesPerTexel();
                if (GpuResourceReclaimQueue.TryDefer(texture, approximateBytes))
                    return null;

                return texture;
            }

            // On a non-shared context, VulkanTexture2D.Dispose already flushes VulkanContext.SkiaContextOrNull;
            // CompositeContext keeps Skia on MetalContext, so synchronize Skia before releasing the image.
            if (context is CompositeContext composite)
            {
                composite.Metal.SkiaContext.Flush(true, true);
                ImmediateCanvas.RecordFlush(ImmediateCanvasFlushKind.TextureRelease);
            }

            return texture;
        }
    }
}
