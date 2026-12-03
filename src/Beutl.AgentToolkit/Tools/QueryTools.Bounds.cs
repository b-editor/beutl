using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class QueryTools
{
    [McpServerTool(Name = "measure_object_bounds")]
    [Description("Measures contributing RenderNode query bounds for Drawable objects and 3D world/projected screen bounds for Scene3D and Object3D objects in the current scene. Use before positioning text, backing plates, centered 2D objects, or aligning 2D overlays with 3D objects; default Drawable TranslateTransform values are offsets from the alignment-resolved position, not top-left coordinates. For full 3D hierarchy, cameras, lights, and materials, use read_scene3d.")]
    public ToolResult<ObjectBoundsMeasurementResponse> MeasureObjectBounds(
        string? objectId = null,
        string? elementId = null,
        double? timeSeconds = null)
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            // Walk the live scene on the session dispatcher: this positioning tool runs while the
            // Avalonia editor may be mutating scene.Children / drawables on the UI thread.
            return session.ReadOnSession(() => MeasureObjectBoundsCore(session, objectId, elementId, timeSeconds));
        });
    }

    private ObjectBoundsMeasurementResponse MeasureObjectBoundsCore(
        IEditingSession session, string? objectId, string? elementId, double? timeSeconds)
    {
        Scene scene = RequireSceneRoot(session);
        Guid? objectGuid = ParseOptionalGuid(objectId, nameof(objectId));
        Guid? elementGuid = ParseOptionalGuid(elementId, nameof(elementId));
        MediaTime time = ParseMeasurementTime(timeSeconds, scene.Start.Value);
        bool timeFiltered = timeSeconds.HasValue;

        Element? selectedElement = ResolveSelectedElement(scene, elementGuid, elementId);
        (Drawable? selectedDrawable, Object3D? selectedObject3D) = ResolveSelectedTarget(scene, objectGuid, objectId);
        IReadOnlyList<Scene3DInspector.Scene3DEntry> scene3DEntries = Scene3DInspector.FindAllScene3Ds(scene);
        ValidateSelectedScene3DElement(selectedElement, selectedDrawable, scene3DEntries, objectId, elementId);
        MediaTime effectiveTime = ResolveEffectiveMeasurementTime(
            scene,
            session.Fonts,
            time,
            timeFiltered,
            selectedDrawable,
            selectedObject3D,
            scene3DEntries);

        Size canvasSize = new(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height);
        // timeSeconds is scene-relative like every other tool, but Element.Range and the engine's
        // composition clock live on the absolute timeline axis (renderers evaluate time + scene.Start).
        MediaTime absoluteTime = effectiveTime + scene.Start.Value;
        // Auxiliary graph nodes (Measure / Preview) evaluate their own subtree during ToResource, before any
        // render request exists, and a bounds-unknown effect leaves them nothing finite to resolve against.
        // The frame is the domain the measurement itself composes into, so seed it the way SceneCompositor does.
        var context = new CompositionContext(absoluteTime) { Fonts = session.Fonts, Decoders = decoders, TargetDomain = new Rect(default, canvasSize) };
        var measurements = new List<ObjectBoundsMeasurement>();
        if (selectedObject3D is null)
        {
            foreach (Element element in scene.Children)
            {
                if (ShouldSkipElement(element, selectedElement, timeFiltered, absoluteTime))
                {
                    continue;
                }

                foreach (EngineObject obj in element.Objects)
                {
                    if (obj is not Drawable drawable)
                    {
                        continue;
                    }

                    if (ShouldSkipDrawable(drawable, selectedDrawable, timeFiltered))
                    {
                        continue;
                    }

                    measurements.Add(MeasureDrawable(element, drawable, canvasSize, context));
                }
            }
        }

        (IReadOnlyList<Object3DBoundsMeasurement>? objects3D, Scene3DInspector.Scene3DPlacement? selectedScene3DPlacement) = Measure3DObjects(
            scene,
            session.Fonts,
            effectiveTime,
            timeFiltered,
            selectedElement,
            selectedDrawable,
            selectedObject3D,
            scene3DEntries,
            objectId);

        if (selectedDrawable is Scene3D nestedScene3D
            && measurements.Count == 0
            && selectedScene3DPlacement is { } placement
            && (!timeFiltered || (placement.IsActiveAtTime && placement.IsEnabled)))
        {
            measurements.Add(MeasureNestedScene3D(nestedScene3D, placement));
        }

        ThrowIfSelectionUnmeasured(
            scene,
            selectedElement,
            selectedDrawable,
            selectedObject3D,
            measurements.Count,
            objects3D?.Count ?? 0,
            objectId,
            elementId);

        return new ObjectBoundsMeasurementResponse(
            SchemaVersion.Current,
            session.SessionId,
            session.Source.ToString(),
            scene.Id.Value.ToString(),
            scene.FrameSize.Value.Width,
            scene.FrameSize.Value.Height,
            new ObjectBoundsPoint(scene.FrameSize.Value.Width / 2d, scene.FrameSize.Value.Height / 2d),
            effectiveTime.ToTimeSpan().ToString("c"),
            timeFiltered,
            "Scene pixel coordinates. For measurementKind 'render-node-query-bounds', TransformedBounds are authoritative axis-aligned scene-space RenderNodeMeasurement.QueryBounds from contributing query fragments and LocalBounds are normalized from those query extents for size only. For measurementKind 'scene3d-render-target-bounds', TransformedBounds is the CPU fallback rectangle of Scene3D's transformed render target (not fragment-measured content).",
            "Default Drawable AlignmentX/AlignmentY is Center. Choose Left/Center/Right and Top/Center/Bottom independently to suit the object, layout, and intended motion, and check for unintended anchor shifts when animating alignment or drawable size. A pure TranslateTransform(x, y) offsets the chosen alignment-resolved position; for a normal centered drawable in a 1920x1080 scene, TranslateTransform(0, 0) centers it at (960, 540). 2D Drawable bounds are measured through DrawableRenderNode and RenderNodeRenderer.Measure().QueryBounds; when no GPU 3D context is active, Scene3D falls back to measurementKind 'scene3d-render-target-bounds' (its transformed RenderWidth x RenderHeight target, not measured pixel content). When Scene3D or Object3D objects are measured, Objects3D reports CPU-evaluated 3D local/world AABBs, world orientation quaternions, and 2D camera-projected bounds without requiring a GPU.",
            measurements,
            objects3D);
    }

    private static void ValidateSelectedScene3DElement(
        Element? selectedElement,
        Drawable? selectedDrawable,
        IReadOnlyList<Scene3DInspector.Scene3DEntry> scene3DEntries,
        string? objectId,
        string? elementId)
    {
        if (selectedElement is null || selectedDrawable is not Scene3D selectedScene3D)
        {
            return;
        }

        Element? owningElement = scene3DEntries
            .FirstOrDefault(item => ReferenceEquals(item.Scene3D, selectedScene3D))?.Element
            ?? selectedScene3D.FindHierarchicalParent<Element>();
        if (!ReferenceEquals(owningElement, selectedElement))
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"Scene3D '{objectId}' does not belong to Element '{elementId}'.",
                objectId,
                "Measure the Scene3D without elementId, or pass the Element that contains this Scene3D."));
        }
    }

    private MediaTime ResolveEffectiveMeasurementTime(
        Scene scene,
        FontManager fonts,
        MediaTime requestedTime,
        bool timeFiltered,
        Drawable? selectedDrawable,
        Object3D? selectedObject3D,
        IReadOnlyList<Scene3DInspector.Scene3DEntry> scene3DEntries)
    {
        if (timeFiltered)
        {
            return requestedTime;
        }

        MediaTime requestedAbsolute = requestedTime + scene.Start.Value;
        if (selectedDrawable is Scene3D selectedScene3D)
        {
            Scene3DInspector.Scene3DEntry? entry = scene3DEntries.FirstOrDefault(item => ReferenceEquals(item.Scene3D, selectedScene3D));
            if (entry is not null && !entry.Element.Range.Contains(requestedAbsolute))
            {
                return ClampSceneRelative(entry.Element.Start.Value - scene.Start.Value);
            }

            return requestedTime;
        }

        if (selectedObject3D is not null)
        {
            Element? ownerElement = selectedObject3D.FindHierarchicalParent<Element>();
            if (ownerElement is null)
            {
                return requestedTime;
            }

            // If the object is nested inside a Scene3D, align with that Scene3D's Element.
            if (selectedObject3D.FindHierarchicalParent<Scene3D>() is { } enclosingScene3D)
            {
                Scene3DInspector.Scene3DEntry? entry = scene3DEntries.FirstOrDefault(item => ReferenceEquals(item.Scene3D, enclosingScene3D));
                if (entry is not null && !entry.Element.Range.Contains(requestedAbsolute))
                {
                    return ClampSceneRelative(entry.Element.Start.Value - scene.Start.Value);
                }

                return requestedTime;
            }

            // For a flow/portal Object3D, pick a time where both the object's Element and a consuming Scene3D are active
            // and the evaluated graph actually feeds the object into a Scene3D.
            bool hasRequestedOverlap = false;
            var candidateTimes = new SortedSet<MediaTime>();
            foreach (Scene3DInspector.Scene3DEntry entry in scene3DEntries)
            {
                if (!entry.Element.IsEnabled.Value || !entry.Scene3D.IsEnabled.Value)
                {
                    continue;
                }

                if (!CanElementFeedScene3D(ownerElement, entry))
                {
                    continue;
                }

                MediaTime overlapStart = ownerElement.Range.Start > entry.Element.Range.Start
                    ? ownerElement.Range.Start
                    : entry.Element.Range.Start;
                MediaTime overlapEnd = ownerElement.Range.End < entry.Element.Range.End
                    ? ownerElement.Range.End
                    : entry.Element.Range.End;
                if (overlapEnd <= overlapStart || overlapEnd <= scene.Start.Value)
                {
                    continue;
                }

                if (requestedAbsolute >= overlapStart && requestedAbsolute < overlapEnd)
                {
                    hasRequestedOverlap = true;
                }

                MediaTime candidateAbsolute = overlapStart > scene.Start.Value
                    ? overlapStart
                    : scene.Start.Value;
                candidateTimes.Add(candidateAbsolute - scene.Start.Value);

                // Include start times of intermediate relay PortalObject elements that open a multi-hop chain
                // partway through the overlap window (e.g. Scene3D Z10 4..10s, relay Z11 6..10s, Cube Z12 0..10s).
                int sceneZ = entry.Element.ZIndex.Value;
                int objZ = ownerElement.ZIndex.Value;
                if (objZ > sceneZ + 1)
                {
                    foreach (Element relay in scene.Children)
                    {
                        if (!relay.IsEnabled.Value)
                        {
                            continue;
                        }

                        int relayZ = relay.ZIndex.Value;
                        if (relayZ <= sceneZ || relayZ >= objZ)
                        {
                            continue;
                        }

                        if (!HasActivePortal(relay))
                        {
                            continue;
                        }

                        MediaTime relayStart = relay.Range.Start;
                        if (relayStart > candidateAbsolute && relayStart < overlapEnd)
                        {
                            candidateTimes.Add(relayStart - scene.Start.Value);
                        }
                    }
                }
            }

            if (hasRequestedOverlap
                && Scene3DInspector.IsObject3DConsumedAtTime(scene, fonts, decoders, requestedTime, selectedObject3D))
            {
                return requestedTime;
            }

            foreach (MediaTime candidate in candidateTimes)
            {
                if (hasRequestedOverlap && candidate == requestedTime)
                {
                    continue;
                }

                if (Scene3DInspector.IsObject3DConsumedAtTime(scene, fonts, decoders, candidate, selectedObject3D))
                {
                    return candidate;
                }
            }

            if (hasRequestedOverlap)
            {
                return requestedTime;
            }

            if (candidateTimes.Count > 0)
            {
                return candidateTimes.Min;
            }

            if (!ownerElement.Range.Contains(requestedAbsolute))
            {
                return ClampSceneRelative(ownerElement.Start.Value - scene.Start.Value);
            }
        }

        return requestedTime;
    }

    private static MediaTime ClampSceneRelative(MediaTime relative)
        => relative > MediaTime.Zero ? relative : MediaTime.Zero;

    private static bool CanElementFeedScene3D(Element objectElement, Scene3DInspector.Scene3DEntry scene3DEntry)
    {
        if (ReferenceEquals(objectElement, scene3DEntry.Element))
        {
            return true;
        }

        int objZ = objectElement.ZIndex.Value;
        int sceneZ = scene3DEntry.Element.ZIndex.Value;
        if (objZ <= sceneZ)
        {
            return false;
        }

        // Be conservative for indirect portal chains (e.g. Z10 -> Z11 -> Z12) and expression/animated counts:
        // any enabled PortalObject that can pull higher layers qualifies as a candidate, and
        // ResolveEffectiveMeasurementTime confirms actual consumption via IsObject3DConsumedAtTime.
        return HasActivePortal(scene3DEntry.Element);
    }

    private static bool HasActivePortal(Element element)
    {
        foreach (EngineObject obj in element.Objects)
        {
            if (obj is PortalObject { IsEnabled.Value: true } portal
                && (portal.Count.Value > 0 || portal.Count.HasExpression))
            {
                return true;
            }
        }

        return false;
    }

    private (IReadOnlyList<Object3DBoundsMeasurement>? Objects3D, Scene3DInspector.Scene3DPlacement? SelectedScene3DPlacement) Measure3DObjects(
        Scene scene,
        FontManager fonts,
        MediaTime evalTime,
        bool timeFiltered,
        Element? selectedElement,
        Drawable? selectedDrawable,
        Object3D? selectedObject3D,
        IReadOnlyList<Scene3DInspector.Scene3DEntry> scene3DEntries,
        string? objectId)
    {
        if (selectedDrawable is not null and not Scene3D)
        {
            return (null, null);
        }

        if (scene3DEntries.Count == 0)
        {
            if (selectedObject3D is not null)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Object3D '{objectId}' does not belong to any Scene3D in the current scene.",
                    objectId,
                    "Add a Scene3D that consumes this Object3D via PortalObject flow or Scene3D.Objects, then call measure_object_bounds or read_scene3d."));
            }

            return (null, null);
        }

        Scene3D? selectedScene3D = selectedDrawable as Scene3D;
        Scene3DInspector.InspectionResult inspection = Scene3DInspector.Inspect(
            scene,
            fonts,
            decoders,
            evalTime,
            selectedScene3D: selectedScene3D,
            includeBounds: true,
            includeMaterials: false);

        Scene3DInspector.Scene3DPlacement? selectedPlacement = selectedScene3D is not null
            && inspection.Placements.TryGetValue(selectedScene3D, out Scene3DInspector.Scene3DPlacement placement)
            ? placement
            : null;

        IEnumerable<Object3DBoundsMeasurement> filtered = inspection.AllObjectBounds;
        if (selectedObject3D is not null)
        {
            string targetId = selectedObject3D.Id.Value.ToString();
            filtered = filtered.Where(item => string.Equals(item.ObjectId, targetId, StringComparison.Ordinal));
            if (selectedElement is not null)
            {
                string elemId = selectedElement.Id.Value.ToString();
                filtered = filtered.Where(item => string.Equals(item.ElementId, elemId, StringComparison.Ordinal));
            }
        }
        else if (selectedElement is not null && selectedScene3D is null)
        {
            string elemId = selectedElement.Id.Value.ToString();
            HashSet<string> elementScene3DIds = scene3DEntries
                .Where(entry => ReferenceEquals(entry.Element, selectedElement))
                .Select(entry => entry.Scene3D.Id.Value.ToString())
                .ToHashSet(StringComparer.Ordinal);
            filtered = filtered.Where(item =>
                string.Equals(item.ElementId, elemId, StringComparison.Ordinal)
                || elementScene3DIds.Contains(item.Scene3DId));
        }

        if (timeFiltered)
        {
            HashSet<string> activeScene3DIds = inspection.Scenes
                .Where(item => item.IsActiveAtTime && item.IsEnabled)
                .Select(item => item.Scene3DId)
                .ToHashSet(StringComparer.Ordinal);
            filtered = filtered.Where(item => item.IsEnabled && activeScene3DIds.Contains(item.Scene3DId));
        }

        Object3DBoundsMeasurement[] results = filtered.ToArray();
        if (results.Length == 0 && selectedObject3D is null && selectedScene3D is null)
        {
            return (null, selectedPlacement);
        }

        return (results, selectedPlacement);
    }

    private static Element? ResolveSelectedElement(Scene scene, Guid? elementGuid, string? elementId)
    {
        if (elementGuid is not { } elementGuidValue)
        {
            return null;
        }

        Element? selectedElement = scene.Children.FirstOrDefault(item => item.Id.Value == elementGuidValue);
        if (selectedElement is null)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.StaleHandle,
                $"No Element with Id '{elementId}' exists in the current scene.",
                elementId));
        }

        return selectedElement;
    }

    private static (Drawable? Drawable, Object3D? Object3D) ResolveSelectedTarget(Scene scene, Guid? objectGuid, string? objectId)
    {
        if (objectGuid is not { } objectGuidValue)
        {
            return (null, null);
        }

        var entity = scene.FindById(objectGuidValue);
        if (entity is null)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.StaleHandle,
                $"No object with Id '{objectId}' exists in the current scene.",
                objectId));
        }

        if (entity is Drawable drawable)
        {
            return (drawable, null);
        }

        if (entity is Object3D object3D)
        {
            return (null, object3D);
        }

        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"Object '{objectId}' is a {entity.GetType().FullName}, not a Drawable or Object3D.",
            objectId,
            "Pass a Drawable or Object3D Id from read_document_summary/read_scene3d, or omit objectId to measure all objects."));
    }

    private static bool ShouldSkipElement(Element element, Element? selectedElement, bool timeFiltered, MediaTime absoluteTime)
    {
        return (selectedElement is not null && element != selectedElement)
               || (timeFiltered && (!element.IsEnabled.Value || !element.Range.Contains(absoluteTime)));
    }

    private static bool ShouldSkipDrawable(Drawable drawable, Drawable? selectedDrawable, bool timeFiltered)
    {
        return (selectedDrawable is not null && drawable != selectedDrawable)
               || (timeFiltered && !drawable.IsEnabled.Value);
    }

    private static void ThrowIfSelectionUnmeasured(
        Scene scene,
        Element? selectedElement,
        Drawable? selectedDrawable,
        Object3D? selectedObject3D,
        int measurementCount,
        int measurement3DCount,
        string? objectId,
        string? elementId)
    {
        if (selectedObject3D is not null && measurement3DCount == 0 && selectedElement is not null)
        {
            Element? actualElement = selectedObject3D.FindHierarchicalParent<Element>();
            if (!ReferenceEquals(actualElement, selectedElement))
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Object3D '{objectId}' does not belong to Element '{elementId}'.",
                    objectId,
                    "Measure the object without elementId, or pass the Element that contains this Object3D."));
            }
        }

        if (selectedElement is not null && selectedDrawable is not null && selectedDrawable is not Scene3D && measurementCount == 0)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"Drawable '{objectId}' is not a direct object of Element '{elementId}' at the requested time.",
                objectId,
                "Measure the object without elementId, or use the Element that directly contains the object."));
        }

        // A nested (flow/group) drawable exists in the scene but is never a direct element object, so
        // the caller's loop measures nothing. Key the unsupported-nesting error on that fact rather than on
        // timeFiltered — otherwise a time-filtered request silently returns an empty, successful result.
        // Nested Scene3D instances are measured with their evaluated enclosing container transforms.
        bool selectedDrawableIsDirectObject = selectedDrawable is not null
            && scene.Children.Any(element => element.Objects.Contains(selectedDrawable));
        if (selectedDrawable is not null && selectedDrawable is not Scene3D && measurementCount == 0 && !selectedDrawableIsDirectObject)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"Drawable '{objectId}' is not a direct object of any Element in the current scene.",
                objectId,
                "measure_object_bounds currently measures direct Drawable objects in timeline Elements. Nested flow/group drawables are reported as an unsupported improvement area."));
        }
    }

    private static ObjectBoundsMeasurement MeasureNestedScene3D(
        Scene3D scene3D,
        Scene3DInspector.Scene3DPlacement placement)
    {
        Element element = placement.OwnerElement;
        Rect transformedBounds = placement.CanvasBounds;
        Rect localBounds = NormalizeBoundsSize(transformedBounds);
        Matrix userTransform = placement.UserTransform;
        ObjectBoundsPoint? userTranslate = userTransform.TryDecomposeTransform(out Vector translate, out _, out _, out _)
            ? new ObjectBoundsPoint(translate.X, translate.Y)
            : null;
        string note = "Measured from Scene3D.RenderWidth/RenderHeight, its 2D alignment/transform, and enclosing DrawableGroup/DrawableDecorator transforms without requiring a GPU 3D context. LocalBounds is normalized from query extents for size only.";

        return new ObjectBoundsMeasurement(
            element.Id.Value.ToString(),
            element.Name.Value,
            element.Start.Value.ToTimeSpan().ToString("c"),
            element.Length.Value.ToTimeSpan().ToString("c"),
            element.ZIndex.Value,
            scene3D.Id.Value.ToString(),
            scene3D.Name.Value,
            scene3D.GetType().FullName ?? scene3D.GetType().Name,
            placement.IsEnabled,
            placement.AlignmentX.ToString(),
            placement.AlignmentY.ToString(),
            "scene3d-render-target-bounds",
            ToBoundsRect(localBounds),
            ToBoundsRect(transformedBounds),
            ToBoundsPoint(transformedBounds.Center),
            userTranslate,
            ToTransformMatrix(userTransform),
            note,
            null);
    }

    private static Guid? ParseOptionalGuid(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Guid.TryParse(value, out Guid id))
        {
            return id;
        }

        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"{parameterName} must be a GUID.",
            value));
    }

    private static MediaTime ParseMeasurementTime(double? timeSeconds, MediaTime sceneStart)
    {
        if (timeSeconds is not { } seconds)
        {
            return MediaTime.Zero;
        }

        if (!double.IsFinite(seconds) || seconds < 0)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "timeSeconds must be a finite non-negative number.",
                seconds.ToString("R")));
        }

        try
        {
            MediaTime relative = MediaTime.FromSeconds(seconds);
            _ = relative + sceneStart;
            return relative;
        }
        catch (OverflowException)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "timeSeconds is outside the supported timeline range.",
                "timeSeconds"));
        }
    }

    private static ObjectBoundsMeasurement MeasureDrawable(
        Element element,
        Drawable drawable,
        Size canvasSize,
        CompositionContext context)
    {
        RenderNodeBounds renderNodeBounds = MeasureDrawableRenderNodeBounds(drawable, canvasSize, context);
        Rect transformedBounds = renderNodeBounds.Bounds;
        Rect localBounds = NormalizeBoundsSize(transformedBounds);
        AlignmentX alignmentX = context.Get(drawable.AlignmentX);
        AlignmentY alignmentY = context.Get(drawable.AlignmentY);
        Transform? transform = context.Get(drawable.Transform);
        // A disabled transform moves nothing, as in rendering.
        Matrix userTransform = transform != null && transform.IsEnabled.Value
            ? transform.CreateMatrix(context)
            : Matrix.Identity;
        ObjectBoundsPoint? userTranslate = userTransform.TryDecomposeTransform(out Vector translate, out _, out _, out _)
            ? new ObjectBoundsPoint(translate.X, translate.Y)
            : null;
        string? note = renderNodeBounds.Note is null
            ? "Measured through DrawableRenderNode and RenderNodeRenderer.Measure().QueryBounds from contributing query fragments. LocalBounds is normalized from query extents for size only."
            : $"{renderNodeBounds.Note} LocalBounds is normalized from query extents for size only.";

        ObjectBoundsPoint? geometryBoundsOrigin = null;
        if (drawable is Shape shapeDrawable)
        {
            using var shapeResource = (Shape.Resource)shapeDrawable.ToResource(context);
            if (shapeResource.GetGeometry() is { } geometryResource)
            {
                Rect geometryBounds = geometryResource.Bounds;
                geometryBoundsOrigin = new ObjectBoundsPoint(geometryBounds.X, geometryBounds.Y);
                if (Math.Abs(geometryBounds.X) > 0.5f || Math.Abs(geometryBounds.Y) > 0.5f)
                {
                    note += $" Geometry path bounds start at ({geometryBounds.X:0.##}, {geometryBounds.Y:0.##}) instead of (0, 0), so the drawn path is offset from the alignment-resolved box by exactly that amount. Author path coordinates with the artwork's top-left at (0, 0), or add TranslateTransform({-geometryBounds.X:0.##}, {-geometryBounds.Y:0.##}).";
                }
            }
        }

        return new ObjectBoundsMeasurement(
            element.Id.Value.ToString(),
            element.Name.Value,
            element.Start.Value.ToTimeSpan().ToString("c"),
            element.Length.Value.ToTimeSpan().ToString("c"),
            element.ZIndex.Value,
            drawable.Id.Value.ToString(),
            drawable.Name.Value,
            drawable.GetType().FullName ?? drawable.GetType().Name,
            drawable.IsEnabled.Value,
            alignmentX.ToString(),
            alignmentY.ToString(),
            renderNodeBounds.MeasurementKind,
            ToBoundsRect(localBounds),
            ToBoundsRect(transformedBounds),
            ToBoundsPoint(transformedBounds.Center),
            userTranslate,
            ToTransformMatrix(userTransform),
            note,
            geometryBoundsOrigin);
    }

    private static RenderNodeBounds MeasureDrawableRenderNodeBounds(
        Drawable drawable,
        Size canvasSize,
        CompositionContext context)
    {
        using var resource = (Drawable.Resource)drawable.ToResource(context);
        using var node = new DrawableRenderNode(resource);
        using (var graphicsContext = new GraphicsContext2D(node, canvasSize, outputScale: 1f))
        {
            resource.Render(graphicsContext);
        }

        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = new Rect(default, canvasSize),
                OutputScale = 1,
                MaxWorkingScale = 1,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            });
        RenderNodeMeasurement measurement = renderer.Measure();

        if (measurement.HasFragments)
        {
            return new RenderNodeBounds(measurement.QueryBounds, "render-node-query-bounds", null);
        }

        if (resource is Scene3D.Resource scene3DResource && scene3DResource.IsEnabled)
        {
            Rect fallbackBounds = Scene3DInspector.ComputeScene3DCanvasBounds(scene3DResource, canvasSize);
            if (!fallbackBounds.IsEmpty)
            {
                return new RenderNodeBounds(
                    fallbackBounds,
                    "scene3d-render-target-bounds",
                    "Measured from Scene3D.RenderWidth/RenderHeight and its 2D alignment/transform without requiring a GPU 3D context. See Objects3D for per-object 3D world and camera-projected bounds.");
            }
        }

        return new RenderNodeBounds(
            Rect.Empty,
            "render-node-query-bounds",
            "The drawable produced no contributing RenderNode query fragments at the requested time.");
    }

    private static Rect NormalizeBoundsSize(Rect bounds)
    {
        return new Rect(0, 0, MathF.Max(0f, bounds.Width), MathF.Max(0f, bounds.Height));
    }

    private sealed record RenderNodeBounds(Rect Bounds, string MeasurementKind, string? Note);

    private static ObjectBoundsRect ToBoundsRect(Rect rect)
    {
        return new ObjectBoundsRect(rect.Left, rect.Top, rect.Right, rect.Bottom, rect.Width, rect.Height);
    }

    private static ObjectBoundsPoint ToBoundsPoint(Point point)
    {
        return new ObjectBoundsPoint(point.X, point.Y);
    }

    private static ObjectTransformMatrix ToTransformMatrix(Matrix matrix)
    {
        return new ObjectTransformMatrix(
            matrix.M11,
            matrix.M12,
            matrix.M13,
            matrix.M21,
            matrix.M22,
            matrix.M23,
            matrix.M31,
            matrix.M32,
            matrix.M33);
    }
}
