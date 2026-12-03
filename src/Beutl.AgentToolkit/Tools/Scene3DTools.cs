using System.ComponentModel;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record ReadScene3DResponse(
    string SchemaVersion,
    string Session,
    string Source,
    string SceneId,
    string EvaluatedTime,
    string CoordinateSystemNote,
    IReadOnlyList<Scene3DStructureSummary> Scenes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<Orphaned3DItemSummary>? OrphanedItems = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? UsageHint = null);

// Inspects 3D scenes (Scene3D) on the CPU without requiring a GPU 3D rendering context.
[McpServerToolType]
public sealed class Scene3DTools(AgentSessionManager sessions, DecoderRegistry? decoders = null) : ToolBase
{
    [McpServerTool(Name = "read_scene3d")]
    [Description("Inspects evaluated 3D scene structure (Scene3D) in the current scene without requiring a GPU: cameras, skyboxes, lights, recursive Object3D hierarchies (including PortalObject flow inputs, Group3D, Model3D generated MeshObject3D children, DrawableObject3D, Extrusion3D), materials, world orientations (Quaternion), 3D bounding boxes, 2D camera-projected bounds, and diagnostics. Omit scene3dId for a whole-scene read; orphanedItems (unconsumed Object3D/Light3D Elements) are reported only when scene3dId is omitted. In live MCP, pass sceneId on each call.")]
    public ToolResult<ReadScene3DResponse> ReadScene3D(
        [Description("Optional Id of a Scene3D object or of an Element that contains exactly one Scene3D in its hierarchy (including nested inside a DrawableGroup). If an Element contains multiple Scene3D instances, pass the specific Scene3D Id. Omit to inspect all Scene3D instances and check for orphanedItems.")]
        string? scene3dId = null,
        [Description("Optional scene-relative evaluation time in seconds. Defaults to 0, or to the target Scene3D Element's Start time when scene3dId is given and it is inactive at 0.")]
        double? timeSeconds = null,
        [Description("When true (default), includes per-object 3D local/world AABBs and 2D camera-projected screen bounds.")]
        bool includeBounds = true,
        [Description("When true (default), includes per-object Material and SideMaterial summaries.")]
        bool includeMaterials = true)
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            return session.ReadOnSession(() => ReadScene3DCore(session, scene3dId, timeSeconds, includeBounds, includeMaterials));
        });
    }

    private ReadScene3DResponse ReadScene3DCore(
        IEditingSession session,
        string? scene3dId,
        double? timeSeconds,
        bool includeBounds,
        bool includeMaterials)
    {
        Scene scene = RequireSceneRoot(session);
        MediaTime requestedTime = ParseTime(timeSeconds, scene.Start.Value);
        Scene3DInspector.Scene3DEntry? selected = ResolveSelectedScene3D(scene, scene3dId);

        MediaTime evalTime = requestedTime;
        if (!timeSeconds.HasValue
            && selected is not null
            && !selected.Element.Range.Contains(evalTime + scene.Start.Value))
        {
            MediaTime relativeStart = selected.Element.Start.Value - scene.Start.Value;
            evalTime = relativeStart > MediaTime.Zero ? relativeStart : MediaTime.Zero;
        }

        Scene3DInspector.InspectionResult inspection = Scene3DInspector.Inspect(
            scene,
            session.Fonts,
            decoders,
            evalTime,
            selectedScene3D: selected?.Scene3D,
            includeBounds: includeBounds,
            includeMaterials: includeMaterials);

        string? usageHint = inspection.Scenes.Count == 0
            ? "No Scene3D exists in the current scene. Call get_examples(name: 'insert-scene3d-cube-and-lights') or get_examples(name: 'insert-scene3d-camera-rig') for 3D authoring recipes."
            : inspection.OrphanedItems.Count > 0
                ? "Some active Object3D or Light3D Elements are not consumed by any Scene3D at this time (listed in orphanedItems). Check PortalObject.Count and ZIndex placement."
                : null;

        return new ReadScene3DResponse(
            SchemaVersion.Current,
            session.SessionId,
            session.Source.ToString(),
            scene.Id.Value.ToString(),
            inspection.EvaluatedRelativeTime.ToTimeSpan().ToString("c"),
            Scene3DInspector.CoordinateSystemNote,
            inspection.Scenes,
            inspection.OrphanedItems.Count > 0 ? inspection.OrphanedItems : null,
            usageHint);
    }

    private static Scene3DInspector.Scene3DEntry? ResolveSelectedScene3D(Scene scene, string? scene3dId)
    {
        if (string.IsNullOrWhiteSpace(scene3dId))
        {
            return null;
        }

        if (!Guid.TryParse(scene3dId, out Guid targetGuid))
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "scene3dId must be a GUID.",
                scene3dId));
        }

        IReadOnlyList<Scene3DInspector.Scene3DEntry> entries = Scene3DInspector.FindAllScene3Ds(scene);
        Scene3DInspector.Scene3DEntry? byScene3D = entries.FirstOrDefault(entry => entry.Scene3D.Id.Value == targetGuid);
        if (byScene3D is not null)
        {
            return byScene3D;
        }

        Scene3DInspector.Scene3DEntry[] byElement = entries.Where(entry => entry.Element.Id.Value == targetGuid).ToArray();
        if (byElement.Length == 1)
        {
            return byElement[0];
        }

        if (byElement.Length > 1)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"Element '{scene3dId}' contains multiple Scene3D objects.",
                scene3dId,
                "Pass the specific Scene3D object Id instead of the Element Id."));
        }

        object? entity = scene.FindById(targetGuid);
        if (entity is null)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.StaleHandle,
                $"No Scene3D or Element with Id '{scene3dId}' exists in the current scene.",
                scene3dId));
        }

        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"Entity '{scene3dId}' is a {entity.GetType().FullName}, not a Scene3D.",
            scene3dId,
            "Pass a Scene3D object Id (or an Element Id containing a Scene3D), or omit scene3dId to inspect all 3D scenes."));
    }

    private static MediaTime ParseTime(double? timeSeconds, MediaTime sceneStart)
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
}
