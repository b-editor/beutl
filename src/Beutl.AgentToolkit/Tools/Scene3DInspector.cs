using System.Numerics;
using System.Text.Json.Serialization;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Utilities;

namespace Beutl.AgentToolkit.Tools;

public sealed record Vector3Value(double X, double Y, double Z);

public sealed record QuaternionValue(double X, double Y, double Z, double W);

public sealed record BoundingBox3DValue(Vector3Value Min, Vector3Value Max, Vector3Value Center, Vector3Value Size);

public sealed record Object3DBoundsMeasurement(
    string Scene3DId,
    string Scene3DName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ElementId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ElementName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ElementZIndex,
    string ObjectId,
    string ObjectName,
    string Type,
    bool IsEnabled,
    string SourceKind,
    Vector3Value Position,
    Vector3Value Rotation,
    Vector3Value Scale,
    Vector3Value WorldPosition,
    QuaternionValue WorldOrientation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Vector3Value? WorldScale,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BoundingBox3DValue? LocalBounds3D,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BoundingBox3DValue? WorldBounds3D,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ObjectBoundsRect? ProjectedViewportBounds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ObjectBoundsRect? ProjectedSceneBounds,
    string FrustumVisibility,
    string BoundsAccuracy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null
);

public sealed record Camera3DSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    Vector3Value Position,
    Vector3Value Target,
    Vector3Value Up,
    double NearPlane,
    double FarPlane,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FieldOfView,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Width,
    Vector3Value ForwardDirection,
    double DistanceToTarget,
    IReadOnlyList<string> AnimatedProperties
);

public sealed record Skybox3DSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    double Opacity,
    double Intensity,
    string Tint,
    Vector3Value Rotation,
    bool HasContent,
    IReadOnlyList<string> AnimatedProperties
);

public sealed record Light3DSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    string SourceKind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceElementId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SourceElementZIndex,
    string Color,
    double Intensity,
    bool CastsShadow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Vector3Value? Position,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Vector3Value? Direction,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Range,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? InnerConeAngle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? OuterConeAngle,
    IReadOnlyList<string> AnimatedProperties
);

public sealed record Material3DSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    bool IsTransparent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BaseColor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Metallic,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Roughness,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? AlphaCutoff,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DoubleSided,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Opacity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? IndexOfRefraction,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Thickness,
    IReadOnlyList<string> TextureMaps,
    IReadOnlyList<string> AnimatedProperties
);

public sealed record Object3DNodeSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    string SourceKind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceElementId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SourceElementZIndex,
    Vector3Value Position,
    Vector3Value Rotation,
    Vector3Value Scale,
    Vector3Value WorldPosition,
    QuaternionValue WorldOrientation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Vector3Value? WorldScale,
    bool CastShadows,
    bool ReceiveShadows,
    int PartCount,
    int VertexCount,
    int TriangleCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelSourcePath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ModelMeshIndex,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ExtrusionDepth,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ChildDrawableCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Material3DSummary? Material,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Material3DSummary? SideMaterial,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Object3DBoundsMeasurement? Bounds,
    IReadOnlyList<string> AnimatedProperties,
    IReadOnlyList<Object3DNodeSummary> Children
);

public sealed record Orphaned3DItemSummary(
    string Id,
    string Name,
    string Type,
    string Kind,
    string ElementId,
    string ElementName,
    int ElementZIndex
);

public sealed record Scene3DStructureSummary(
    string Scene3DId,
    string Scene3DName,
    string ElementId,
    string ElementName,
    string ElementStart,
    string ElementLength,
    int ElementZIndex,
    bool IsEnabled,
    bool IsActiveAtTime,
    double RenderWidth,
    double RenderHeight,
    string AntiAliasing,
    string BackgroundColor,
    string AmbientColor,
    double AmbientIntensity,
    double AmbientOcclusion,
    double AmbientOcclusionRadius,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PortalCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PortalClear,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InputLayerSpan,
    int FlowObjectCount,
    int NestedObjectCount,
    int FlowLightCount,
    int NestedLightCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Camera3DSummary? Camera,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Skybox3DSummary? Skybox,
    IReadOnlyList<Light3DSummary> Lights,
    IReadOnlyList<Object3DNodeSummary> Objects,
    IReadOnlyList<string> Diagnostics
);

internal static class Scene3DInspector
{
    private const int MaxExactProjectionVertices = 50_000;
    private const float NearClipEpsilon = 1e-6f;

    public const string CoordinateSystemNote =
        "Beutl 3D shares the 2D canvas axes: +X points right, +Y points down, +Z points away from the viewer, with 1 unit = 1 px at z = 0 for a 1080 px render height under the default PerspectiveCamera at (0, 0, -935.3074) with Target=(0, 0, 0) and Up=(0, -1, 0) (other render heights scale proportionally). ProjectedViewportBounds are in Scene3D render pixels [0..RenderWidth, 0..RenderHeight]; ProjectedSceneBounds map them through Scene3D's 2D alignment, Transform, and any enclosing DrawableGroup/DrawableDecorator transforms into Scene canvas pixels.";

    public sealed record Scene3DEntry(Element Element, Scene3D Scene3D);

    public readonly record struct Scene3DPlacement(
        Element OwnerElement,
        bool IsActiveAtTime,
        bool IsEnabled,
        Rect CanvasBounds,
        AlignmentX AlignmentX,
        AlignmentY AlignmentY,
        Matrix UserTransform
    );

    private readonly record struct EvaluatedScene3D(Scene3D.Resource Resource, Matrix EnclosingTransform);

    public sealed record InspectionResult(
        MediaTime EvaluatedRelativeTime,
        IReadOnlyList<Scene3DStructureSummary> Scenes,
        IReadOnlyList<Object3DBoundsMeasurement> AllObjectBounds,
        IReadOnlyList<Orphaned3DItemSummary> OrphanedItems,
        IReadOnlyDictionary<Scene3D, Scene3DPlacement> Placements
    );

    public static IReadOnlyList<Scene3DEntry> FindAllScene3Ds(Scene scene)
    {
        var results = new List<Scene3DEntry>();
        var visited = new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance);
        foreach (Element element in scene.Children.OrderBy(item => item.ZIndex.Value))
        {
            foreach (EngineObject obj in element.Objects)
            {
                CollectScene3Ds(element, obj, visited, results);
            }
        }

        return results;
    }

    public static InspectionResult Inspect(
        Scene scene,
        FontManager fonts,
        DecoderRegistry? decoders,
        MediaTime relativeTime,
        Scene3D? selectedScene3D = null,
        bool includeBounds = true,
        bool includeMaterials = true
    )
    {
        MediaTime absoluteTime = relativeTime + scene.Start.Value;
        IReadOnlyList<Scene3DEntry> entries = FindAllScene3Ds(scene);
        if (selectedScene3D is not null)
        {
            entries = entries.Where(entry => ReferenceEquals(entry.Scene3D, selectedScene3D)).ToArray();
        }

        var evaluatedByModel = new Dictionary<Scene3D, EvaluatedScene3D>(ReferenceEqualityComparer.Instance);
        var consumed3DOriginals = new HashSet<EngineObject>(ReferenceEqualityComparer.Instance);
        Size canvasSize = new(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height);

        using var compositor = new SceneCompositor(scene, new SceneRenderServices(fonts, decoders, null, null))
        {
            DisableResourceShare = true,
        };
        CompositionFrame frame = compositor.EvaluateGraphics(absoluteTime);
        var boundsCache = new Dictionary<Drawable.Resource, Rect>(ReferenceEqualityComparer.Instance);
        CollectEvaluatedScene3Ds(
            frame.Objects,
            canvasSize,
            Matrix.Identity,
            computeTransforms: includeBounds,
            boundsCache,
            evaluatedByModel
        );

        var summaries = new List<Scene3DStructureSummary>(entries.Count);
        var allBounds = new List<Object3DBoundsMeasurement>();
        var placements = new Dictionary<Scene3D, Scene3DPlacement>(ReferenceEqualityComparer.Instance);

        foreach (Scene3DEntry entry in entries)
        {
            bool isActive = evaluatedByModel.TryGetValue(entry.Scene3D, out EvaluatedScene3D evaluated);
            Scene3D.Resource? detached = null;
            try
            {
                Scene3D.Resource resource;
                Matrix enclosingTransform;
                if (isActive)
                {
                    resource = evaluated.Resource;
                    enclosingTransform = evaluated.EnclosingTransform;
                }
                else
                {
                    var fallbackContext = new CompositionContext(absoluteTime)
                    {
                        Fonts = fonts,
                        Decoders = decoders,
                        TargetDomain = new Rect(default, canvasSize),
                        DisableResourceShare = true,
                    };
                    detached = entry.Scene3D.ToResource(fallbackContext);
                    resource = detached;
                    enclosingTransform = Matrix.Identity;
                }

                Rect placementBounds =
                    includeBounds && resource.IsEnabled
                        ? ComputeScene3DCanvasBounds(resource, canvasSize, enclosingTransform)
                        : Rect.Empty;
                Matrix userTransform = resource.Transform is { IsEnabled: true } evaluatedTransform
                    ? evaluatedTransform.Matrix
                    : Matrix.Identity;
                placements[entry.Scene3D] = new Scene3DPlacement(
                    entry.Element,
                    isActive,
                    resource.IsEnabled,
                    placementBounds,
                    resource.AlignmentX,
                    resource.AlignmentY,
                    userTransform
                );

                Scene3DStructureSummary summary = BuildSceneSummary(
                    entry,
                    resource,
                    enclosingTransform,
                    isActive,
                    canvasSize,
                    absoluteTime,
                    fonts,
                    includeBounds,
                    includeMaterials,
                    consumed3DOriginals,
                    allBounds
                );
                summaries.Add(summary);
            }
            finally
            {
                detached?.Dispose();
            }
        }

        IReadOnlyList<Orphaned3DItemSummary> orphaned = selectedScene3D is null
            ? FindOrphaned3DItems(scene, absoluteTime, consumed3DOriginals)
            : [];

        return new InspectionResult(relativeTime, summaries, allBounds, orphaned, placements);
    }

    public static bool IsObject3DConsumedAtTime(
        Scene scene,
        FontManager fonts,
        DecoderRegistry? decoders,
        MediaTime relativeTime,
        Object3D targetObject
    )
    {
        MediaTime absoluteTime = relativeTime + scene.Start.Value;
        Size canvasSize = new(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height);
        var evaluatedByModel = new Dictionary<Scene3D, EvaluatedScene3D>(ReferenceEqualityComparer.Instance);
        var boundsCache = new Dictionary<Drawable.Resource, Rect>(ReferenceEqualityComparer.Instance);

        using var compositor = new SceneCompositor(scene, new SceneRenderServices(fonts, decoders, null, null))
        {
            DisableResourceShare = true,
        };
        CompositionFrame frame = compositor.EvaluateGraphics(absoluteTime);
        CollectEvaluatedScene3Ds(
            frame.Objects,
            canvasSize,
            Matrix.Identity,
            computeTransforms: false,
            boundsCache,
            evaluatedByModel
        );

        foreach (EvaluatedScene3D evaluated in evaluatedByModel.Values)
        {
            if (!evaluated.Resource.IsEnabled)
            {
                continue;
            }

            if (ContainsObject3D(evaluated.Resource.Objects, targetObject))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsObject3D(IEnumerable<Object3D.Resource> objects, Object3D targetObject)
    {
        foreach (Object3D.Resource obj in objects)
        {
            if (ReferenceEquals(obj.GetOriginal(), targetObject))
            {
                return true;
            }

            if (obj is Group3D.Resource group && ContainsObject3D(group.Children, targetObject))
            {
                return true;
            }
        }

        return false;
    }

    public static Rect ComputeScene3DCanvasBounds(
        Scene3D.Resource resource,
        Size canvasSize,
        Matrix? enclosingTransform = null
    )
    {
        float width = float.IsFinite(resource.RenderWidth) && resource.RenderWidth > 0 ? resource.RenderWidth : 0f;
        float height = float.IsFinite(resource.RenderHeight) && resource.RenderHeight > 0 ? resource.RenderHeight : 0f;
        if (width <= 0f || height <= 0f)
        {
            return Rect.Empty;
        }

        Matrix transform = resource.GetTransformMatrix(canvasSize, new Size(width, height));
        if (enclosingTransform is { } enclosing)
        {
            transform *= enclosing;
        }

        return TransformRect(new Rect(0, 0, width, height), transform);
    }

    private static void CollectScene3Ds(
        Element ownerElement,
        IHierarchical node,
        HashSet<IHierarchical> visited,
        List<Scene3DEntry> results
    )
    {
        if (!visited.Add(node))
        {
            return;
        }

        if (node is Scene3D scene3D)
        {
            results.Add(new Scene3DEntry(ownerElement, scene3D));
        }

        foreach (IHierarchical child in node.HierarchicalChildren)
        {
            CollectScene3Ds(ownerElement, child, visited, results);
        }
    }

    private static bool ContainsScene3D(Drawable.Resource resource)
    {
        return resource switch
        {
            Scene3D.Resource => true,
            DrawableGroup.Resource group => group.IsEnabled && group.Children.Any(ContainsScene3D),
            DrawableDecorator.Resource decorator => decorator.IsEnabled && decorator.Children.Any(ContainsScene3D),
            DrawableTimeController.Resource controller => controller.IsEnabled
                && controller.Target is not null
                && ContainsScene3D(controller.Target),
            ClipTransitionPresenter.Resource transition => transition.IsEnabled
                && (transition.From.Any(ContainsScene3D) || transition.To.Any(ContainsScene3D)),
            _ => false,
        };
    }

    private static void CollectEvaluatedScene3Ds(
        IEnumerable<EngineObject.Resource> resources,
        Size canvasSize,
        Matrix enclosingTransform,
        bool computeTransforms,
        Dictionary<Drawable.Resource, Rect> boundsCache,
        Dictionary<Scene3D, EvaluatedScene3D> evaluatedByModel
    )
    {
        foreach (EngineObject.Resource resource in resources)
        {
            switch (resource)
            {
                case Scene3D.Resource scene3DResource:
                    if (scene3DResource.GetOriginal() is { } original)
                    {
                        evaluatedByModel.TryAdd(original, new EvaluatedScene3D(scene3DResource, enclosingTransform));
                    }
                    break;
                case DrawableGroup.Resource groupResource:
                {
                    if (!groupResource.IsEnabled || !groupResource.Children.Any(ContainsScene3D))
                    {
                        break;
                    }

                    Matrix containerMatrix =
                        computeTransforms && groupResource.Transform is { IsEnabled: true }
                            ? ComputeContainerTransform(
                                groupResource,
                                MeasureDrawableResourcesUnion(groupResource.Children, canvasSize, boundsCache)
                            )
                            : Matrix.Identity;
                    CollectEvaluatedScene3Ds(
                        groupResource.Children,
                        canvasSize,
                        containerMatrix * enclosingTransform,
                        computeTransforms,
                        boundsCache,
                        evaluatedByModel
                    );
                    break;
                }
                case DrawableDecorator.Resource decoratorResource:
                {
                    if (!decoratorResource.IsEnabled)
                    {
                        break;
                    }

                    bool needsTransform = computeTransforms && decoratorResource.Transform is { IsEnabled: true };
                    foreach (Drawable.Resource child in decoratorResource.Children)
                    {
                        if (!ContainsScene3D(child))
                        {
                            continue;
                        }

                        Matrix containerMatrix = needsTransform
                            ? ComputeContainerTransform(
                                decoratorResource,
                                MeasureDrawableResourceBounds(child, canvasSize, boundsCache)
                            )
                            : Matrix.Identity;
                        CollectEvaluatedScene3Ds(
                            [child],
                            canvasSize,
                            containerMatrix * enclosingTransform,
                            computeTransforms,
                            boundsCache,
                            evaluatedByModel
                        );
                    }
                    break;
                }
                case DrawableTimeController.Resource controllerResource
                    when controllerResource.IsEnabled && controllerResource.Target is not null:
                    CollectEvaluatedScene3Ds(
                        [controllerResource.Target],
                        canvasSize,
                        enclosingTransform,
                        computeTransforms,
                        boundsCache,
                        evaluatedByModel
                    );
                    break;
                case ClipTransitionPresenter.Resource transitionResource when transitionResource.IsEnabled:
                {
                    (Matrix fromTransform, Matrix toTransform) = computeTransforms
                        ? ComputeTransitionSideTransforms(transitionResource, canvasSize)
                        : (Matrix.Identity, Matrix.Identity);
                    CollectEvaluatedScene3Ds(
                        transitionResource.From,
                        canvasSize,
                        fromTransform * enclosingTransform,
                        computeTransforms,
                        boundsCache,
                        evaluatedByModel
                    );
                    CollectEvaluatedScene3Ds(
                        transitionResource.To,
                        canvasSize,
                        toTransform * enclosingTransform,
                        computeTransforms,
                        boundsCache,
                        evaluatedByModel
                    );
                    break;
                }
            }
        }
    }

    private static (Matrix FromTransform, Matrix ToTransform) ComputeTransitionSideTransforms(
        ClipTransitionPresenter.Resource presenter,
        Size canvasSize
    )
    {
        float progress = presenter.Progress;
        switch (presenter.TransitionResource)
        {
            case PushTransition.Resource push:
            {
                Beutl.Graphics.Vector travel = GetTransitionTravel(push.Direction, canvasSize);
                return (
                    Matrix.CreateTranslation(travel * progress),
                    Matrix.CreateTranslation(travel * (progress - 1f))
                );
            }
            case SlideTransition.Resource slide:
            {
                Beutl.Graphics.Vector travel = GetTransitionTravel(slide.Direction, canvasSize);
                return (Matrix.Identity, Matrix.CreateTranslation(travel * (progress - 1f)));
            }
            case ZoomTransition.Resource zoom:
            {
                float targetScale =
                    zoom.Direction == ZoomTransitionDirection.Out
                        ? 1f / ClipTransitionContext.ZoomScale
                        : ClipTransitionContext.ZoomScale;
                float fromScale = 1f + ((targetScale - 1f) * progress);
                float toScale = targetScale - ((targetScale - 1f) * progress);
                return (ScaleAboutCanvasCenter(fromScale, canvasSize), ScaleAboutCanvasCenter(toScale, canvasSize));
            }
            default:
                return (Matrix.Identity, Matrix.Identity);
        }
    }

    private static Beutl.Graphics.Vector GetTransitionTravel(ClipTransitionDirection direction, Size canvasSize)
    {
        Beutl.Graphics.Vector vector = ClipTransitionContext.GetDirection(direction);
        return vector * (MathF.Abs(canvasSize.Width * vector.X) + MathF.Abs(canvasSize.Height * vector.Y));
    }

    private static Matrix ScaleAboutCanvasCenter(float scale, Size canvasSize)
    {
        Point center = new Rect(canvasSize).Center;
        return Matrix.CreateTranslation(-center.X, -center.Y)
            * Matrix.CreateScale(scale, scale)
            * Matrix.CreateTranslation(center.X, center.Y);
    }

    private static Matrix ComputeContainerTransform(Drawable.Resource container, Rect contentBounds)
    {
        Transform.Resource? transform = container.Transform;
        if (transform is null || !transform.IsEnabled)
        {
            return Matrix.Identity;
        }

        Point origin = container.TransformOrigin.ToPixels(contentBounds.Size);
        Matrix offset = Matrix.CreateTranslation(origin + contentBounds.Position);
        return (-offset) * transform.Matrix * offset;
    }

    private static Rect MeasureDrawableResourcesUnion(
        IEnumerable<Drawable.Resource> children,
        Size canvasSize,
        Dictionary<Drawable.Resource, Rect> boundsCache
    )
    {
        Rect union = Rect.Empty;
        foreach (Drawable.Resource child in children)
        {
            if (!child.IsEnabled)
            {
                continue;
            }

            Rect childBounds = MeasureDrawableResourceBounds(child, canvasSize, boundsCache);
            if (!childBounds.IsEmpty)
            {
                union = union.IsEmpty ? childBounds : union.Union(childBounds);
            }
        }

        return union;
    }

    private static Rect MeasureDrawableResourceBounds(
        Drawable.Resource resource,
        Size canvasSize,
        Dictionary<Drawable.Resource, Rect> boundsCache
    )
    {
        if (!resource.IsEnabled)
        {
            return Rect.Empty;
        }

        if (boundsCache.TryGetValue(resource, out Rect cached))
        {
            return cached;
        }

        Rect measured;
        switch (resource)
        {
            case Scene3D.Resource scene3DResource:
                measured = ComputeScene3DCanvasBounds(scene3DResource, canvasSize);
                break;
            case DrawableGroup.Resource groupResource:
            {
                Rect content = MeasureDrawableResourcesUnion(groupResource.Children, canvasSize, boundsCache);
                measured = content.IsEmpty
                    ? Rect.Empty
                    : TransformRect(content, ComputeContainerTransform(groupResource, content));
                break;
            }
            case DrawableDecorator.Resource decoratorResource:
            {
                Rect union = Rect.Empty;
                foreach (Drawable.Resource child in decoratorResource.Children)
                {
                    Rect childBounds = MeasureDrawableResourceBounds(child, canvasSize, boundsCache);
                    if (!childBounds.IsEmpty)
                    {
                        Rect transformed = TransformRect(
                            childBounds,
                            ComputeContainerTransform(decoratorResource, childBounds)
                        );
                        union = union.IsEmpty ? transformed : union.Union(transformed);
                    }
                }

                measured = union;
                break;
            }
            case DrawableTimeController.Resource controllerResource when controllerResource.Target is not null:
                measured = MeasureDrawableResourceBounds(controllerResource.Target, canvasSize, boundsCache);
                break;
            default:
            {
                RenderNodeMeasurement measurement = QueryTools.MeasureRenderNode(resource, canvasSize);
                measured = measurement.HasFragments ? measurement.QueryBounds : Rect.Empty;
                break;
            }
        }

        boundsCache[resource] = measured;
        return measured;
    }

    private static Scene3DStructureSummary BuildSceneSummary(
        Scene3DEntry entry,
        Scene3D.Resource resource,
        Matrix enclosingTransform,
        bool isActiveAtTime,
        Size canvasSize,
        MediaTime absoluteTime,
        FontManager fonts,
        bool includeBounds,
        bool includeMaterials,
        HashSet<EngineObject> consumed3DOriginals,
        List<Object3DBoundsMeasurement> allBounds
    )
    {
        Scene3D scene3D = entry.Scene3D;
        Element element = entry.Element;

        float renderWidth =
            float.IsFinite(resource.RenderWidth) && resource.RenderWidth > 0 ? resource.RenderWidth : 0f;
        float renderHeight =
            float.IsFinite(resource.RenderHeight) && resource.RenderHeight > 0 ? resource.RenderHeight : 0f;
        var renderSize = new Size(renderWidth, renderHeight);

        foreach (Object3D.Resource obj in EnumerateEnabledObjects(resource.Objects))
        {
            obj.UpdateLayout(renderSize, 1f);
        }

        PortalObject? precedingPortal = FindPrecedingPortal(element, scene3D);
        int? portalCount = null;
        bool? portalClear = null;
        string? inputLayerSpan = null;
        if (precedingPortal is not null)
        {
            var portalCtx = new CompositionContext(absoluteTime) { Fonts = fonts };
            int count = portalCtx.Get(precedingPortal.Count);
            bool clear = portalCtx.Get(precedingPortal.Clear);
            portalCount = count;
            portalClear = clear;
            inputLayerSpan =
                count > 0
                    ? $"{element.ZIndex.Value + 1}..{element.ZIndex.Value + count}"
                    : "none (same-element flow only)";
        }

        Matrix4x4? viewProjection = null;
        if (resource.Camera is { IsEnabled: true } activeCamera && renderWidth > 0 && renderHeight > 0)
        {
            float aspectRatio = renderWidth / renderHeight;
            viewProjection = activeCamera.GetViewMatrix() * activeCamera.GetProjectionMatrix(aspectRatio);
        }

        Matrix ownSceneTransform =
            renderWidth > 0 && renderHeight > 0 ? resource.GetTransformMatrix(canvasSize, renderSize) : Matrix.Identity;
        Matrix sceneTransform = ownSceneTransform * enclosingTransform;

        var nestedObjects = new HashSet<Object3D>(scene3D.Objects, ReferenceEqualityComparer.Instance);
        var nestedLights = new HashSet<Light3D>(scene3D.Lights, ReferenceEqualityComparer.Instance);

        int flowLightCount = 0;
        int nestedLightCount = 0;
        var lights = new List<Light3DSummary>(resource.Lights.Count);
        foreach (Light3D.Resource lightResource in resource.Lights)
        {
            Light3D? original = lightResource.GetOriginal();
            if (original is not null && isActiveAtTime)
            {
                consumed3DOriginals.Add(original);
            }

            Element? sourceElement = FindOwningElement(original);
            string sourceKind = ResolveTopLevelSourceKind(original, nestedLights, element, sourceElement);
            if (sourceKind == "nested")
            {
                nestedLightCount++;
            }
            else
            {
                flowLightCount++;
            }

            lights.Add(CreateLightSummary(lightResource, original, sourceKind, sourceElement));
        }

        int flowObjectCount = 0;
        int nestedObjectCount = 0;
        var diagnostics = new List<string>();
        var objects = new List<Object3DNodeSummary>(resource.Objects.Count);

        foreach (Object3D.Resource objResource in resource.Objects)
        {
            Object3D? original = objResource.GetOriginal();
            if (original is not null && isActiveAtTime)
            {
                consumed3DOriginals.Add(original);
            }

            Element? sourceElement = FindOwningElement(original);
            string sourceKind = ResolveTopLevelSourceKind(original, nestedObjects, element, sourceElement);
            if (sourceKind == "nested")
            {
                nestedObjectCount++;
            }
            else
            {
                flowObjectCount++;
            }

            (Object3DNodeSummary node, _) = BuildObjectNode(
                scene3D,
                objResource,
                Matrix4x4.Identity,
                Quaternion.Identity,
                parentEnabled: true,
                sourceKind,
                sourceElement,
                viewProjection,
                renderWidth,
                renderHeight,
                sceneTransform,
                includeBounds,
                includeMaterials,
                diagnostics,
                allBounds
            );
            objects.Add(node);
        }

        Camera3DSummary? cameraSummary = resource.Camera is not null ? CreateCameraSummary(resource.Camera) : null;
        Skybox3DSummary? skyboxSummary = resource.Skybox is not null ? CreateSkyboxSummary(resource.Skybox) : null;

        if (!isActiveAtTime)
        {
            diagnostics.Add(
                $"Scene3D is not active at the evaluated time (Element range: {element.Start.Value.ToTimeSpan():c} + {element.Length.Value.ToTimeSpan():c}). Flow inputs from sibling Elements are only collected when active."
            );
        }

        if (resource.Camera is null || !resource.Camera.IsEnabled)
        {
            diagnostics.Add("Scene3D has no enabled Camera; nothing will render.");
        }

        if (
            resource.Objects.Count == 0
            && (resource.Skybox is null || !resource.Skybox.IsEnabled || !resource.Skybox.HasContent)
        )
        {
            diagnostics.Add(
                "Scene3D has no 3D objects and no visible skybox at this time. Check PortalObject.Count and source Element ZIndex/timing."
            );
        }

        if (lights.All(light => !light.IsEnabled) && HasLitMaterial(resource.Objects))
        {
            diagnostics.Add(
                "Scene3D has no enabled lights; PBRMaterial and BasicMaterial surfaces will only receive ambient lighting."
            );
        }

        return new Scene3DStructureSummary(
            scene3D.Id.Value.ToString(),
            scene3D.Name.Value,
            element.Id.Value.ToString(),
            element.Name.Value,
            element.Start.Value.ToTimeSpan().ToString("c"),
            element.Length.Value.ToTimeSpan().ToString("c"),
            element.ZIndex.Value,
            scene3D.IsEnabled.Value,
            isActiveAtTime,
            renderWidth,
            renderHeight,
            resource.AntiAliasing.ToString(),
            resource.BackgroundColor.ToString(),
            resource.AmbientColor.ToString(),
            resource.AmbientIntensity,
            resource.AmbientOcclusion,
            resource.AmbientOcclusionRadius,
            portalCount,
            portalClear,
            inputLayerSpan,
            flowObjectCount,
            nestedObjectCount,
            flowLightCount,
            nestedLightCount,
            cameraSummary,
            skyboxSummary,
            lights,
            objects,
            diagnostics
        );
    }

    private static (Object3DNodeSummary Node, BoundsAccumulator SubtreeBounds) BuildObjectNode(
        Scene3D scene3D,
        Object3D.Resource objResource,
        Matrix4x4 parentMatrix,
        Quaternion parentOrientation,
        bool parentEnabled,
        string sourceKind,
        Element? sourceElement,
        Matrix4x4? viewProjection,
        float renderWidth,
        float renderHeight,
        Matrix sceneTransform,
        bool includeBounds,
        bool includeMaterials,
        List<string> diagnostics,
        List<Object3DBoundsMeasurement> allBounds
    )
    {
        Object3D? original = objResource.GetOriginal();
        bool effectiveEnabled = parentEnabled && objResource.IsEnabled;
        Matrix4x4 localMatrix = objResource.GetWorldMatrix();
        Matrix4x4 worldMatrix = localMatrix * parentMatrix;

        Quaternion localOrientation = Quaternion.CreateFromYawPitchRoll(
            MathUtilities.Deg2Rad(objResource.Rotation.Y),
            MathUtilities.Deg2Rad(objResource.Rotation.X),
            MathUtilities.Deg2Rad(objResource.Rotation.Z)
        );
        Quaternion worldOrientation = Quaternion.Normalize(Quaternion.Concatenate(localOrientation, parentOrientation));
        Vector3 worldPosition = Vector3.Transform(objResource.Position + objResource.ContentOffset, parentMatrix);
        Matrix4x4 objectTransformMatrix =
            Matrix4x4.CreateScale(objResource.Scale)
            * Matrix4x4.CreateFromQuaternion(localOrientation)
            * Matrix4x4.CreateTranslation(objResource.Position + objResource.ContentOffset)
            * parentMatrix;
        Vector3Value? worldScale = Matrix4x4.Decompose(objectTransformMatrix, out Vector3 decomposedScale, out _, out _)
            ? ToVector3Value(decomposedScale)
            : null;

        int ownVertexCount = 0;
        int ownTriangleCount = 0;
        var accumulator = new BoundsAccumulator();
        for (int part = 0; part < objResource.PartCount; part++)
        {
            Mesh.Resource? mesh = objResource.GetPartMesh(part);
            if (mesh is null)
            {
                continue;
            }

            int vertexCount = mesh.VertexCount;
            int indexCount = mesh.IndexCount;
            ownVertexCount += vertexCount;
            ownTriangleCount += indexCount / 3;
            if (vertexCount > 0)
            {
                accumulator.AddMesh(mesh, worldMatrix, viewProjection, renderWidth, renderHeight);
            }
        }

        IReadOnlyList<Object3D.Resource> childResources = objResource.GetChildResources();
        var childNodes = new List<Object3DNodeSummary>(childResources.Count);
        foreach (Object3D.Resource childResource in childResources)
        {
            Object3D? childOriginal = childResource.GetOriginal();
            string childSourceKind = childOriginal is MeshObject3D { Mesh.Value: ModelMesh { SourceMeshIndex: >= 0 } }
                ? "model-generated"
                : "child";
            Element? childElement = FindOwningElement(childOriginal) ?? sourceElement;
            (Object3DNodeSummary childNode, BoundsAccumulator childBounds) = BuildObjectNode(
                scene3D,
                childResource,
                worldMatrix,
                worldOrientation,
                effectiveEnabled,
                childSourceKind,
                childElement,
                viewProjection,
                renderWidth,
                renderHeight,
                sceneTransform,
                includeBounds,
                includeMaterials,
                diagnostics,
                allBounds
            );
            childNodes.Add(childNode);
            if (childResource.IsEnabled)
            {
                accumulator.MergeChild(childBounds, worldMatrix);
            }
        }

        string? modelSourcePath = null;
        int? modelMeshIndex = null;
        double? extrusionDepth = null;
        int? childDrawableCount = null;
        switch (original)
        {
            case Model3D model3D:
                modelSourcePath = model3D.Source.Value?.Uri?.LocalPath;
                if (model3D.Source.Value is null)
                {
                    diagnostics.Add($"Model3D '{DescribeObject(original)}' has no Source assigned.");
                }
                else if (childNodes.Count == 0)
                {
                    diagnostics.Add(
                        $"Model3D '{DescribeObject(original)}' has 0 mesh children (source may be missing or empty: '{modelSourcePath}')."
                    );
                }
                break;
            case MeshObject3D meshObj when meshObj.Mesh.Value is ModelMesh { SourceMeshIndex: >= 0 } modelMesh:
                modelMeshIndex = modelMesh.SourceMeshIndex;
                break;
            case Extrusion3D extrusion3D when objResource is Extrusion3D.Resource extrusionRes:
                extrusionDepth = extrusionRes.Depth;
                childDrawableCount = extrusionRes.Children.Count;
                if (extrusionRes.Children.Count == 0)
                {
                    diagnostics.Add($"Extrusion3D '{DescribeObject(original)}' has no input Drawables.");
                }
                break;
            case DrawableObject3D when objResource is DrawableObject3D.Resource drawableObjRes:
                childDrawableCount = drawableObjRes.Children.Count;
                if (drawableObjRes.Children.Count == 0)
                {
                    diagnostics.Add($"DrawableObject3D '{DescribeObject(original)}' has no input Drawables.");
                }
                break;
        }

        Material3DSummary? materialSummary = null;
        Material3DSummary? sideMaterialSummary = null;
        if (includeMaterials)
        {
            if (objResource.Material is not null)
            {
                materialSummary = CreateMaterialSummary(objResource.Material);
            }

            if (objResource is Extrusion3D.Resource { SideMaterial: { } sideMat })
            {
                sideMaterialSummary = CreateMaterialSummary(sideMat);
            }
        }

        string objectId = original?.Id.Value.ToString() ?? string.Empty;
        string objectName = original?.Name.Value ?? string.Empty;
        string objectType = original?.GetType().FullName
            ?? objResource.GetType().DeclaringType?.FullName
            ?? objResource.GetType().Name;

        Object3DBoundsMeasurement boundsMeasurement = accumulator.ToMeasurement(
            scene3D,
            sourceElement,
            objectId,
            objectName,
            objectType,
            effectiveEnabled,
            hiddenByDisabledAncestor: objResource.IsEnabled && !parentEnabled,
            sourceKind,
            objResource.Position,
            objResource.Rotation,
            objResource.Scale,
            worldPosition,
            worldOrientation,
            worldScale,
            viewProjection.HasValue,
            renderWidth,
            renderHeight,
            sceneTransform
        );
        allBounds.Add(boundsMeasurement);

        var nodeSummary = new Object3DNodeSummary(
            objectId,
            objectName,
            objectType,
            objResource.IsEnabled,
            sourceKind,
            sourceElement?.Id.Value.ToString(),
            sourceElement?.ZIndex.Value,
            ToVector3Value(objResource.Position),
            ToVector3Value(objResource.Rotation),
            ToVector3Value(objResource.Scale),
            ToVector3Value(worldPosition),
            ToQuaternionValue(worldOrientation),
            worldScale,
            objResource.CastShadows,
            objResource.ReceiveShadows,
            objResource.PartCount,
            ownVertexCount,
            ownTriangleCount,
            modelSourcePath,
            modelMeshIndex,
            extrusionDepth,
            childDrawableCount,
            materialSummary,
            sideMaterialSummary,
            includeBounds ? boundsMeasurement : null,
            GetAnimatedPropertyNames(original),
            childNodes
        );

        return (nodeSummary, accumulator);
    }

    private static Camera3DSummary CreateCameraSummary(Camera3D.Resource camera)
    {
        Camera3D? original = camera.GetOriginal();
        Vector3 delta = camera.Target - camera.Position;
        float distance = delta.Length();
        Vector3 forward = distance > 1e-6f ? delta / distance : Vector3.UnitZ;

        double? fov = camera is PerspectiveCamera.Resource perspective ? perspective.FieldOfView : null;
        double? width = camera is OrthographicCamera.Resource ortho ? ortho.Width : null;

        return new Camera3DSummary(
            original?.Id.Value.ToString() ?? string.Empty,
            original?.Name.Value ?? string.Empty,
            original?.GetType().Name ?? camera.GetType().DeclaringType?.Name ?? camera.GetType().Name,
            camera.IsEnabled,
            ToVector3Value(camera.Position),
            ToVector3Value(camera.Target),
            ToVector3Value(camera.Up),
            camera.NearPlane,
            camera.FarPlane,
            fov,
            width,
            ToVector3Value(forward),
            distance,
            GetAnimatedPropertyNames(original)
        );
    }

    private static Skybox3DSummary CreateSkyboxSummary(Skybox3D.Resource skybox)
    {
        Skybox3D? original = skybox.GetOriginal();
        return new Skybox3DSummary(
            original?.Id.Value.ToString() ?? string.Empty,
            original?.Name.Value ?? string.Empty,
            original?.GetType().Name ?? skybox.GetType().DeclaringType?.Name ?? skybox.GetType().Name,
            skybox.IsEnabled,
            skybox.Opacity,
            skybox.Intensity,
            skybox.Tint.ToString(),
            ToVector3Value(skybox.Rotation),
            skybox.HasContent,
            GetAnimatedPropertyNames(original)
        );
    }

    private static Light3DSummary CreateLightSummary(
        Light3D.Resource light,
        Light3D? original,
        string sourceKind,
        Element? sourceElement
    )
    {
        Vector3Value? position = null;
        Vector3Value? direction = null;
        double? range = null;
        double? innerCone = null;
        double? outerCone = null;

        switch (light)
        {
            case DirectionalLight3D.Resource directional:
                direction = ToVector3Value(directional.Direction);
                break;
            case PointLight3D.Resource point:
                position = ToVector3Value(point.Position);
                range = point.Range;
                break;
            case SpotLight3D.Resource spot:
                position = ToVector3Value(spot.Position);
                direction = ToVector3Value(spot.Direction);
                range = spot.Range;
                innerCone = spot.InnerConeAngle;
                outerCone = spot.OuterConeAngle;
                break;
        }

        return new Light3DSummary(
            original?.Id.Value.ToString() ?? string.Empty,
            original?.Name.Value ?? string.Empty,
            original?.GetType().Name ?? light.GetType().DeclaringType?.Name ?? light.GetType().Name,
            light.IsEnabled,
            sourceKind,
            sourceElement?.Id.Value.ToString(),
            sourceElement?.ZIndex.Value,
            light.Color.ToString(),
            light.Intensity,
            light.CastsShadow,
            position,
            direction,
            range,
            innerCone,
            outerCone,
            GetAnimatedPropertyNames(original)
        );
    }

    private static Material3DSummary CreateMaterialSummary(Material3D.Resource material)
    {
        Material3D? original = material.GetOriginal();
        string? baseColor = null;
        double? metallic = null;
        double? roughness = null;
        double? alphaCutoff = null;
        bool? doubleSided = null;
        double? opacity = null;
        double? ior = null;
        double? thickness = null;
        var maps = new List<string>();

        switch (material)
        {
            case PBRMaterial.Resource pbr:
                baseColor = pbr.Albedo.ToString();
                metallic = pbr.Metallic;
                roughness = pbr.Roughness;
                alphaCutoff = pbr.AlphaCutoff;
                doubleSided = pbr.DoubleSided;
                if (pbr.AlbedoMap is not null)
                    maps.Add(nameof(PBRMaterial.AlbedoMap));
                if (pbr.NormalMap is not null)
                    maps.Add(nameof(PBRMaterial.NormalMap));
                if (pbr.MetallicRoughnessMap is not null)
                    maps.Add(nameof(PBRMaterial.MetallicRoughnessMap));
                if (pbr.EmissiveMap is not null)
                    maps.Add(nameof(PBRMaterial.EmissiveMap));
                if (pbr.AOMap is not null)
                    maps.Add(nameof(PBRMaterial.AOMap));
                break;
            case BasicMaterial.Resource basic:
                baseColor = basic.DiffuseColor.ToString();
                if (basic.DiffuseMap is not null)
                    maps.Add(nameof(BasicMaterial.DiffuseMap));
                break;
            case UnlitMaterial.Resource unlit:
                baseColor = unlit.Color.ToString();
                opacity = unlit.Opacity;
                if (unlit.ColorMap is not null)
                    maps.Add(nameof(UnlitMaterial.ColorMap));
                break;
            case TransparentMaterial.Resource transparent:
                baseColor = transparent.Color.ToString();
                doubleSided = transparent.DoubleSided;
                opacity = transparent.Opacity;
                ior = transparent.IndexOfRefraction;
                thickness = transparent.Thickness;
                roughness = transparent.Roughness;
                if (transparent.ColorMap is not null)
                    maps.Add(nameof(TransparentMaterial.ColorMap));
                break;
        }

        return new Material3DSummary(
            original?.Id.Value.ToString() ?? string.Empty,
            original?.Name.Value ?? string.Empty,
            original?.GetType().Name ?? material.GetType().DeclaringType?.Name ?? material.GetType().Name,
            material.IsEnabled,
            material.IsTransparent,
            baseColor,
            metallic,
            roughness,
            alphaCutoff,
            doubleSided,
            opacity,
            ior,
            thickness,
            maps,
            GetAnimatedPropertyNames(original)
        );
    }

    private static IReadOnlyList<Orphaned3DItemSummary> FindOrphaned3DItems(
        Scene scene,
        MediaTime absoluteTime,
        HashSet<EngineObject> consumed3DOriginals
    )
    {
        var orphaned = new List<Orphaned3DItemSummary>();
        foreach (Element element in scene.Children.OrderBy(item => item.ZIndex.Value))
        {
            if (!element.IsEnabled.Value || !element.Range.Contains(absoluteTime))
            {
                continue;
            }

            foreach (EngineObject obj in element.Objects)
            {
                if (!obj.IsEnabled.Value)
                {
                    continue;
                }

                if (obj is Object3D or Light3D && !consumed3DOriginals.Contains(obj))
                {
                    orphaned.Add(
                        new Orphaned3DItemSummary(
                            obj.Id.Value.ToString(),
                            obj.Name.Value,
                            obj.GetType().Name,
                            obj is Object3D ? "Object3D" : "Light3D",
                            element.Id.Value.ToString(),
                            element.Name.Value,
                            element.ZIndex.Value
                        )
                    );
                }
            }
        }

        return orphaned;
    }

    private static IEnumerable<Object3D.Resource> EnumerateEnabledObjects(IEnumerable<Object3D.Resource> objects)
    {
        foreach (Object3D.Resource obj in objects)
        {
            if (!obj.IsEnabled)
            {
                continue;
            }

            yield return obj;
            foreach (Object3D.Resource child in EnumerateEnabledObjects(obj.GetChildResources()))
            {
                yield return child;
            }
        }
    }

    private static PortalObject? FindPrecedingPortal(Element element, Scene3D scene3D)
    {
        int index = element.Objects.IndexOf(scene3D);
        for (int i = index - 1; i >= 0; i--)
        {
            if (element.Objects[i] is PortalObject { IsEnabled.Value: true } portal)
            {
                return portal;
            }

            if (element.Objects[i] is IFlowOperator)
            {
                break;
            }
        }

        return null;
    }

    private static Element? FindOwningElement(EngineObject? obj) => obj?.FindHierarchicalParent<Element>();

    private static string ResolveTopLevelSourceKind<T>(
        T? original,
        HashSet<T> nestedSet,
        Element scene3DElement,
        Element? sourceElement
    )
        where T : EngineObject
    {
        if (original is not null && nestedSet.Contains(original))
        {
            return "nested";
        }

        if (ReferenceEquals(sourceElement, scene3DElement))
        {
            return "flow-same-element";
        }

        return "flow-portal";
    }

    private static bool HasLitMaterial(IEnumerable<Object3D.Resource> objects)
    {
        foreach (Object3D.Resource obj in objects)
        {
            if (!obj.IsEnabled)
            {
                continue;
            }

            for (int part = 0; part < obj.PartCount; part++)
            {
                if (obj.GetPartMaterial(part) is PBRMaterial.Resource or BasicMaterial.Resource)
                {
                    return true;
                }
            }

            if (HasLitMaterial(obj.GetChildResources()))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] GetAnimatedPropertyNames(EngineObject? obj)
    {
        if (obj is null)
        {
            return [];
        }

        return obj
            .Properties.Where(property => !obj.IsBaseField(property) && property.GetPropertyAnimation() is not null)
            .Select(property => property.Name)
            .ToArray();
    }

    private static string DescribeObject(EngineObject obj) =>
        string.IsNullOrWhiteSpace(obj.Name.Value) ? obj.Id.Value.ToString() : $"{obj.Name.Value} ({obj.Id.Value})";

    private static Vector3Value ToVector3Value(Vector3 v) => new(v.X, v.Y, v.Z);

    private static QuaternionValue ToQuaternionValue(Quaternion q) => new(q.X, q.Y, q.Z, q.W);

    private static BoundingBox3DValue ToBoundingBoxValue(Vector3 min, Vector3 max)
    {
        Vector3 center = (min + max) * 0.5f;
        Vector3 size = max - min;
        return new BoundingBox3DValue(
            ToVector3Value(min),
            ToVector3Value(max),
            ToVector3Value(center),
            ToVector3Value(size)
        );
    }

    private static Rect TransformRect(Rect rect, Matrix matrix)
    {
        Point p0 = matrix.Transform(new Point(rect.Left, rect.Top));
        Point p1 = matrix.Transform(new Point(rect.Right, rect.Top));
        Point p2 = matrix.Transform(new Point(rect.Right, rect.Bottom));
        Point p3 = matrix.Transform(new Point(rect.Left, rect.Bottom));

        float left = MathF.Min(MathF.Min(p0.X, p1.X), MathF.Min(p2.X, p3.X));
        float top = MathF.Min(MathF.Min(p0.Y, p1.Y), MathF.Min(p2.Y, p3.Y));
        float right = MathF.Max(MathF.Max(p0.X, p1.X), MathF.Max(p2.X, p3.X));
        float bottom = MathF.Max(MathF.Max(p0.Y, p1.Y), MathF.Max(p2.Y, p3.Y));
        return new Rect(left, top, MathF.Max(0f, right - left), MathF.Max(0f, bottom - top));
    }

    private sealed class BoundsAccumulator
    {
        private readonly List<(Mesh.Resource Mesh, Matrix4x4 WorldMatrix)> _exactMeshes = [];

        private bool _hasLocal;
        private Vector3 _localMin = new(float.PositiveInfinity);
        private Vector3 _localMax = new(float.NegativeInfinity);

        private bool _hasWorld;
        private Vector3 _worldMin = new(float.PositiveInfinity);
        private Vector3 _worldMax = new(float.NegativeInfinity);

        private bool _hasProjected;
        private float _projLeft = float.PositiveInfinity;
        private float _projTop = float.PositiveInfinity;
        private float _projRight = float.NegativeInfinity;
        private float _projBottom = float.NegativeInfinity;

        private bool _anyInFrontOfNear;
        private bool _anyBehindNear;
        private bool _anyOutsideClipXOrY;
        private bool _anyPastFar;
        private bool _anyIntersectsFrustum;
        private bool _usedCornerFallback;

        public void AddMesh(
            Mesh.Resource mesh,
            Matrix4x4 worldMatrix,
            Matrix4x4? viewProjection,
            float renderWidth,
            float renderHeight
        )
        {
            BoundingBox localBox = mesh.GetBoundingBox();
            ExpandLocal(localBox.Min);
            ExpandLocal(localBox.Max);

            ReadOnlySpan<Vertex3D> vertices = mesh.GetVertices();
            if (vertices.Length == 0)
            {
                return;
            }

            if (vertices.Length <= MaxExactProjectionVertices)
            {
                _exactMeshes.Add((mesh, worldMatrix));
                for (int i = 0; i < vertices.Length; i++)
                {
                    ExpandWorld(Vector3.Transform(vertices[i].Position, worldMatrix));
                }

                if (viewProjection is { } vp && renderWidth > 0 && renderHeight > 0)
                {
                    ProjectMeshGeometry(vertices, mesh.GetIndices(), worldMatrix, vp, renderWidth, renderHeight);
                }
            }
            else
            {
                _usedCornerFallback = true;
                Span<Vector3> worldCorners = stackalloc Vector3[8];
                FillWorldCorners(localBox, worldMatrix, worldCorners);
                for (int i = 0; i < 8; i++)
                {
                    ExpandWorld(worldCorners[i]);
                }

                if (viewProjection is { } vp && renderWidth > 0 && renderHeight > 0)
                {
                    ProjectBoxEdges(worldCorners, vp, renderWidth, renderHeight);
                }
            }
        }

        public void MergeChild(BoundsAccumulator child, Matrix4x4 parentWorldMatrix)
        {
            if (!child._hasWorld)
            {
                return;
            }

            ExpandWorld(child._worldMin);
            ExpandWorld(child._worldMax);

            if (Matrix4x4.Invert(parentWorldMatrix, out Matrix4x4 invParent))
            {
                if (!child._usedCornerFallback && child._exactMeshes.Count > 0)
                {
                    foreach ((Mesh.Resource childMesh, Matrix4x4 childWorldMatrix) in child._exactMeshes)
                    {
                        _exactMeshes.Add((childMesh, childWorldMatrix));
                        Matrix4x4 childToParentLocal = childWorldMatrix * invParent;
                        ReadOnlySpan<Vertex3D> vertices = childMesh.GetVertices();
                        for (int i = 0; i < vertices.Length; i++)
                        {
                            ExpandLocal(Vector3.Transform(vertices[i].Position, childToParentLocal));
                        }
                    }
                }
                else
                {
                    _usedCornerFallback = true;
                    Span<Vector3> localCorners = stackalloc Vector3[8];
                    FillWorldCorners(new BoundingBox(child._worldMin, child._worldMax), invParent, localCorners);
                    for (int i = 0; i < 8; i++)
                    {
                        ExpandLocal(localCorners[i]);
                    }
                }
            }
            else
            {
                _usedCornerFallback = true;
            }

            if (child._hasProjected)
            {
                ExpandProjected(child._projLeft, child._projTop);
                ExpandProjected(child._projRight, child._projBottom);
            }

            _anyInFrontOfNear |= child._anyInFrontOfNear;
            _anyBehindNear |= child._anyBehindNear;
            _anyOutsideClipXOrY |= child._anyOutsideClipXOrY;
            _anyPastFar |= child._anyPastFar;
            _anyIntersectsFrustum |= child._anyIntersectsFrustum;
            _usedCornerFallback |= child._usedCornerFallback;
        }

        public Object3DBoundsMeasurement ToMeasurement(
            Scene3D scene3D,
            Element? sourceElement,
            string objectId,
            string objectName,
            string objectType,
            bool isEnabled,
            bool hiddenByDisabledAncestor,
            string sourceKind,
            Vector3 position,
            Vector3 rotation,
            Vector3 scale,
            Vector3 worldPosition,
            Quaternion worldOrientation,
            Vector3Value? worldScale,
            bool hasCamera,
            float renderWidth,
            float renderHeight,
            Matrix sceneTransform
        )
        {
            BoundingBox3DValue? localBounds = _hasLocal ? ToBoundingBoxValue(_localMin, _localMax) : null;
            BoundingBox3DValue? worldBounds = _hasWorld ? ToBoundingBoxValue(_worldMin, _worldMax) : null;

            ObjectBoundsRect? projectedViewport = null;
            ObjectBoundsRect? projectedScene = null;
            string visibility;
            if (!_hasWorld)
            {
                visibility = "no-geometry";
            }
            else if (!hasCamera || renderWidth <= 0 || renderHeight <= 0)
            {
                visibility = "no-camera";
            }
            else if (!_anyInFrontOfNear)
            {
                visibility = "behind-camera";
            }
            else
            {
                if (_hasProjected)
                {
                    var vpRect = new Rect(
                        _projLeft,
                        _projTop,
                        MathF.Max(0f, _projRight - _projLeft),
                        MathF.Max(0f, _projBottom - _projTop)
                    );
                    projectedViewport = QueryTools.ToBoundsRect(vpRect);
                    projectedScene = QueryTools.ToBoundsRect(TransformRect(vpRect, sceneTransform));
                }

                if (!_anyIntersectsFrustum)
                {
                    visibility = "outside-frustum";
                }
                else if (!_anyBehindNear && !_anyOutsideClipXOrY && !_anyPastFar)
                {
                    visibility = "visible";
                }
                else
                {
                    visibility = "partially-clipped";
                }
            }

            string accuracy =
                !_hasWorld ? "none"
                : _usedCornerFallback ? "bounding-box-corners"
                : "mesh-vertices";

            string? note = visibility switch
            {
                "behind-camera" => "All geometry lies behind the camera near plane.",
                "outside-frustum" => "Geometry projects outside the camera frustum or beyond the far plane.",
                "partially-clipped" => "Geometry partially intersects the camera frustum boundaries.",
                "no-camera" => "Scene3D has no enabled camera, so 2D screen projection could not be computed.",
                _ => null,
            };
            if (hiddenByDisabledAncestor)
            {
                const string disabledNote = "Hidden because an ancestor Group3D/Model3D is disabled.";
                note = note is null ? disabledNote : $"{disabledNote} {note}";
            }

            return new Object3DBoundsMeasurement(
                scene3D.Id.Value.ToString(),
                scene3D.Name.Value,
                sourceElement?.Id.Value.ToString(),
                sourceElement?.Name.Value,
                sourceElement?.ZIndex.Value,
                objectId,
                objectName,
                objectType,
                isEnabled,
                sourceKind,
                ToVector3Value(position),
                ToVector3Value(rotation),
                ToVector3Value(scale),
                ToVector3Value(worldPosition),
                ToQuaternionValue(worldOrientation),
                worldScale,
                localBounds,
                worldBounds,
                projectedViewport,
                projectedScene,
                visibility,
                accuracy,
                note
            );
        }

        private void ProjectMeshGeometry(
            ReadOnlySpan<Vertex3D> vertices,
            ReadOnlySpan<uint> indices,
            Matrix4x4 worldMatrix,
            Matrix4x4 viewProjection,
            float renderWidth,
            float renderHeight
        )
        {
            Matrix4x4 mvp = worldMatrix * viewProjection;
            var clipPositions = new Vector4[vertices.Length];
            var meshProj = new MeshProjectionState();
            bool allInFront = true;
            for (int i = 0; i < vertices.Length; i++)
            {
                Vector4 clip = Vector4.Transform(new Vector4(vertices[i].Position, 1f), mvp);
                clipPositions[i] = clip;
                if (clip.Z >= 0f && clip.W > NearClipEpsilon)
                {
                    _anyInFrontOfNear = true;
                    RecordClipVertex(clip, renderWidth, renderHeight, ref meshProj);
                }
                else
                {
                    _anyBehindNear = true;
                    allInFront = false;
                }
            }

            // When a mesh straddles the near plane, clip triangle edges against clip.Z == 0 so projected
            // bounds stay finite and reach the viewport boundary accurately without inverted W division.
            if (!allInFront && _anyInFrontOfNear)
            {
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    int i0 = (int)indices[i];
                    int i1 = (int)indices[i + 1];
                    int i2 = (int)indices[i + 2];
                    if (
                        (uint)i0 >= (uint)clipPositions.Length
                        || (uint)i1 >= (uint)clipPositions.Length
                        || (uint)i2 >= (uint)clipPositions.Length
                    )
                    {
                        continue;
                    }

                    ProjectClippedEdge(clipPositions[i0], clipPositions[i1], renderWidth, renderHeight, ref meshProj);
                    ProjectClippedEdge(clipPositions[i1], clipPositions[i2], renderWidth, renderHeight, ref meshProj);
                    ProjectClippedEdge(clipPositions[i2], clipPositions[i0], renderWidth, renderHeight, ref meshProj);
                }
            }

            if (RectOverlapsViewport(in meshProj, renderWidth, renderHeight))
            {
                if (indices.Length >= 3)
                {
                    if (AnyTriangleIntersectsFrustum(clipPositions, indices))
                    {
                        _anyIntersectsFrustum = true;
                    }
                }
                else
                {
                    _anyIntersectsFrustum = true;
                }
            }
        }

        private void ProjectBoxEdges(
            ReadOnlySpan<Vector3> worldCorners,
            Matrix4x4 viewProjection,
            float renderWidth,
            float renderHeight
        )
        {
            Span<Vector4> clipCorners = stackalloc Vector4[8];
            var meshProj = new MeshProjectionState();
            for (int i = 0; i < 8; i++)
            {
                Vector4 clip = Vector4.Transform(new Vector4(worldCorners[i], 1f), viewProjection);
                clipCorners[i] = clip;
                if (clip.Z >= 0f && clip.W > NearClipEpsilon)
                {
                    _anyInFrontOfNear = true;
                    RecordClipVertex(clip, renderWidth, renderHeight, ref meshProj);
                }
                else
                {
                    _anyBehindNear = true;
                }
            }

            ReadOnlySpan<(int A, int B)> edges =
            [
                (0, 1),
                (1, 3),
                (3, 2),
                (2, 0),
                (4, 5),
                (5, 7),
                (7, 6),
                (6, 4),
                (0, 4),
                (1, 5),
                (2, 6),
                (3, 7),
            ];
            foreach ((int a, int b) in edges)
            {
                ProjectClippedEdge(clipCorners[a], clipCorners[b], renderWidth, renderHeight, ref meshProj);
            }

            CommitMeshProjection(in meshProj, renderWidth, renderHeight);
        }

        private void ProjectClippedEdge(
            Vector4 a,
            Vector4 b,
            float renderWidth,
            float renderHeight,
            ref MeshProjectionState meshProj
        )
        {
            bool aIn = a.Z >= 0f && a.W > NearClipEpsilon;
            bool bIn = b.Z >= 0f && b.W > NearClipEpsilon;
            if (aIn == bIn)
            {
                return;
            }

            float denom = a.Z - b.Z;
            if (MathF.Abs(denom) <= NearClipEpsilon)
            {
                return;
            }

            float t = Math.Clamp(a.Z / denom, 0f, 1f);
            Vector4 clipped = Vector4.Lerp(a, b, t);
            if (clipped.W > NearClipEpsilon)
            {
                RecordClipVertex(clipped, renderWidth, renderHeight, ref meshProj);
            }
        }

        private void RecordClipVertex(
            Vector4 clip,
            float renderWidth,
            float renderHeight,
            ref MeshProjectionState meshProj
        )
        {
            float ndcX = clip.X / clip.W;
            float ndcY = clip.Y / clip.W;
            float ndcZ = clip.Z / clip.W;
            if (!float.IsFinite(ndcX) || !float.IsFinite(ndcY) || !float.IsFinite(ndcZ))
            {
                return;
            }

            if (ndcX < -1f || ndcX > 1f || ndcY < -1f || ndcY > 1f)
            {
                _anyOutsideClipXOrY = true;
            }

            if (ndcZ > 1f)
            {
                _anyPastFar = true;
            }
            else
            {
                meshProj.AnyWithinFar = true;
            }

            float screenX = (ndcX + 1f) * 0.5f * renderWidth;
            float screenY = (1f - ndcY) * 0.5f * renderHeight;
            meshProj.Expand(screenX, screenY);
            ExpandProjected(screenX, screenY);
        }

        private void CommitMeshProjection(in MeshProjectionState meshProj, float renderWidth, float renderHeight)
        {
            if (RectOverlapsViewport(in meshProj, renderWidth, renderHeight))
            {
                _anyIntersectsFrustum = true;
            }
        }

        private static bool RectOverlapsViewport(in MeshProjectionState meshProj, float renderWidth, float renderHeight)
        {
            return meshProj.HasProjected
                && meshProj.AnyWithinFar
                && meshProj.Right >= 0f
                && meshProj.Left <= renderWidth
                && meshProj.Bottom >= 0f
                && meshProj.Top <= renderHeight;
        }

        private static bool AnyTriangleIntersectsFrustum(
            ReadOnlySpan<Vector4> clipPositions,
            ReadOnlySpan<uint> indices
        )
        {
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int i0 = (int)indices[i];
                int i1 = (int)indices[i + 1];
                int i2 = (int)indices[i + 2];
                if (
                    (uint)i0 >= (uint)clipPositions.Length
                    || (uint)i1 >= (uint)clipPositions.Length
                    || (uint)i2 >= (uint)clipPositions.Length
                )
                {
                    continue;
                }

                if (TriangleIntersectsFrustum(clipPositions[i0], clipPositions[i1], clipPositions[i2]))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TriangleIntersectsFrustum(Vector4 v0, Vector4 v1, Vector4 v2)
        {
            int c0 = ComputeClipOutcode(v0);
            int c1 = ComputeClipOutcode(v1);
            int c2 = ComputeClipOutcode(v2);
            if ((c0 & c1 & c2) != 0)
            {
                return false;
            }

            if (c0 == 0 || c1 == 0 || c2 == 0)
            {
                return true;
            }

            // Clip triangle against the 6 homogeneous clip-space frustum planes:
            // x + w >= 0, w - x >= 0, y + w >= 0, w - y >= 0, z >= 0, w - z >= 0.
            Span<Vector4> bufA = stackalloc Vector4[10];
            Span<Vector4> bufB = stackalloc Vector4[10];
            bufA[0] = v0;
            bufA[1] = v1;
            bufA[2] = v2;
            int count = 3;

            count = ClipPolygonAgainstPlane(bufA[..count], bufB, plane: 0);
            if (count == 0)
                return false;
            count = ClipPolygonAgainstPlane(bufB[..count], bufA, plane: 1);
            if (count == 0)
                return false;
            count = ClipPolygonAgainstPlane(bufA[..count], bufB, plane: 2);
            if (count == 0)
                return false;
            count = ClipPolygonAgainstPlane(bufB[..count], bufA, plane: 3);
            if (count == 0)
                return false;
            count = ClipPolygonAgainstPlane(bufA[..count], bufB, plane: 4);
            if (count == 0)
                return false;
            count = ClipPolygonAgainstPlane(bufB[..count], bufA, plane: 5);
            if (count == 0)
                return false;

            for (int i = 0; i < count; i++)
            {
                if (bufA[i].W > NearClipEpsilon)
                {
                    return true;
                }
            }

            return false;
        }

        private static int ComputeClipOutcode(Vector4 v)
        {
            int code = 0;
            if (v.X + v.W < 0f)
                code |= 1 << 0;
            if (v.W - v.X < 0f)
                code |= 1 << 1;
            if (v.Y + v.W < 0f)
                code |= 1 << 2;
            if (v.W - v.Y < 0f)
                code |= 1 << 3;
            if (v.Z < 0f)
                code |= 1 << 4;
            if (v.W - v.Z < 0f)
                code |= 1 << 5;
            if (v.W <= NearClipEpsilon)
                code |= 1 << 6;
            return code;
        }

        private static int ClipPolygonAgainstPlane(ReadOnlySpan<Vector4> input, Span<Vector4> output, int plane)
        {
            int outCount = 0;
            Vector4 prev = input[^1];
            float dPrev = SignedPlaneDistance(prev, plane);
            bool prevIn = dPrev >= 0f;

            for (int i = 0; i < input.Length; i++)
            {
                Vector4 curr = input[i];
                float dCurr = SignedPlaneDistance(curr, plane);
                bool currIn = dCurr >= 0f;

                if (prevIn != currIn)
                {
                    float denom = dPrev - dCurr;
                    if (denom != 0f && float.IsFinite(denom) && outCount < output.Length)
                    {
                        float t = Math.Clamp(dPrev / denom, 0f, 1f);
                        output[outCount++] = Vector4.Lerp(prev, curr, t);
                    }
                }

                if (currIn && outCount < output.Length)
                {
                    output[outCount++] = curr;
                }

                prev = curr;
                dPrev = dCurr;
                prevIn = currIn;
            }

            return outCount;
        }

        private static float SignedPlaneDistance(Vector4 v, int plane)
        {
            return plane switch
            {
                0 => v.X + v.W,
                1 => v.W - v.X,
                2 => v.Y + v.W,
                3 => v.W - v.Y,
                4 => v.Z,
                _ => v.W - v.Z,
            };
        }

        private struct MeshProjectionState
        {
            public bool HasProjected;
            public bool AnyWithinFar;
            public float Left;
            public float Top;
            public float Right;
            public float Bottom;

            public void Expand(float x, float y)
            {
                if (!HasProjected)
                {
                    HasProjected = true;
                    Left = Right = x;
                    Top = Bottom = y;
                    return;
                }

                Left = MathF.Min(Left, x);
                Top = MathF.Min(Top, y);
                Right = MathF.Max(Right, x);
                Bottom = MathF.Max(Bottom, y);
            }
        }

        private static void FillWorldCorners(BoundingBox box, Matrix4x4 matrix, Span<Vector3> destination)
        {
            Vector3 min = box.Min;
            Vector3 max = box.Max;
            destination[0] = Vector3.Transform(new Vector3(min.X, min.Y, min.Z), matrix);
            destination[1] = Vector3.Transform(new Vector3(max.X, min.Y, min.Z), matrix);
            destination[2] = Vector3.Transform(new Vector3(min.X, max.Y, min.Z), matrix);
            destination[3] = Vector3.Transform(new Vector3(max.X, max.Y, min.Z), matrix);
            destination[4] = Vector3.Transform(new Vector3(min.X, min.Y, max.Z), matrix);
            destination[5] = Vector3.Transform(new Vector3(max.X, min.Y, max.Z), matrix);
            destination[6] = Vector3.Transform(new Vector3(min.X, max.Y, max.Z), matrix);
            destination[7] = Vector3.Transform(new Vector3(max.X, max.Y, max.Z), matrix);
        }

        private void ExpandLocal(Vector3 p)
        {
            _hasLocal = true;
            _localMin = Vector3.Min(_localMin, p);
            _localMax = Vector3.Max(_localMax, p);
        }

        private void ExpandWorld(Vector3 p)
        {
            _hasWorld = true;
            _worldMin = Vector3.Min(_worldMin, p);
            _worldMax = Vector3.Max(_worldMax, p);
        }

        private void ExpandProjected(float x, float y)
        {
            _hasProjected = true;
            _projLeft = MathF.Min(_projLeft, x);
            _projTop = MathF.Min(_projTop, y);
            _projRight = MathF.Max(_projRight, x);
            _projBottom = MathF.Max(_projBottom, y);
        }
    }
}
