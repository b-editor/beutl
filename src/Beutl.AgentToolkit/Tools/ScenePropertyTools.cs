using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record ScenePropertyDescriptor(
    Guid Id, string Name, Guid ElementId, Guid ObjectId, string PropertyName, string ValueType,
    JsonNode? DefaultValue, bool IsOverridden, JsonNode? OverrideValue);

public sealed record ReadScenePropertiesResponse(
    Guid SourceSceneId, Guid? PlacementId, IReadOnlyList<ScenePropertyDescriptor> Properties);

public sealed record SetScenePropertyResponse(Guid PlacementId, Guid PropertyId, bool Changed, bool IsOverridden);

[McpServerToolType]
public sealed class ScenePropertyTools(AgentSessionManager sessions) : ToolBase
{
    [McpServerTool(Name = "read_scene_props", ReadOnly = true)]
    [Description("Lists the public properties of the current scene, or of a SceneDrawable placement in that scene. For a placement, returns both stored source values and explicit overrides. In live MCP, pass sceneId.")]
    public ToolResult<ReadScenePropertiesResponse> ReadSceneProperties(
        [Description("Optional object ID of a SceneDrawable in the current scene. Omit to read this scene's own exposed properties.")]
        string? placementId = null)
    {
        return Execute(() =>
        {
            Guid? id = ParseOptionalGuid(placementId, nameof(placementId));
            IEditingSession session = sessions.RequireSession();
            return session.ReadOnSession(() =>
            {
                Scene scene = RequireSceneRoot(session);
                SceneDrawable? placement = id is { } target ? FindPlacement(scene, target).Placement : null;
                Scene source = placement is null ? scene : RequireSource(placement);

                var descriptors = new List<ScenePropertyDescriptor>();
                foreach (SceneExposedProperty exposure in source.ExposedProperties)
                {
                    if (source.ResolveExposedProperty(exposure) is not { } property)
                        continue;

                    ScenePropertyOverride? activeOverride = FindOverride(placement, exposure.Id.Value);
                    bool isOverridden = TryReadStoredValue(activeOverride, out JsonNode? overrideValue);
                    descriptors.Add(new ScenePropertyDescriptor(
                        exposure.Id.Value, exposure.DisplayName.Value, exposure.ElementId.Value,
                        exposure.ObjectId.Value, exposure.PropertyName.Value, property.ValueType.FullName ?? property.ValueType.Name,
                        JsonNode.Parse(ScenePropertyOverrideCodec.Serialize(property)), isOverridden, overrideValue));
                }

                return new ReadScenePropertiesResponse(source.Id.Value, placement?.Id.Value, descriptors);
            });
        });
    }

    [McpServerTool(Name = "set_scene_prop_override")]
    [Description("Sets or resets an exposed property on one SceneDrawable placement without changing its source. The edit is undoable and honors the placement's clip and layer locks. Call read_scene_props for property IDs and value types. In a file session, follow with save_project.")]
    public ValueTask<ToolResult<SetScenePropertyResponse>> SetScenePropertyOverride(
        [Description("Object ID of the SceneDrawable placement, not the source scene ID.")] string placementId,
        [Description("Stable exposed property ID returned by read_scene_props.")] string propertyId,
        [Description("An object containing either value (a typed JSON value, including null if supported), or reset: true to inherit the source value.")]
        JsonObject change,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            Guid target = ParseOptionalGuid(placementId, nameof(placementId))
                          ?? throw ReconcileException.Rejected("Supply a placement ID.", nameof(placementId));
            Guid id = ParseOptionalGuid(propertyId, nameof(propertyId))
                      ?? throw ReconcileException.Rejected("Supply an exposed property ID.", nameof(propertyId));
            if (change is null || change.Count != 1)
                throw InvalidChange();

            bool isValue = change.TryGetPropertyValue("value", out JsonNode? value);
            if (!isValue && !(change["reset"] is JsonValue reset && reset.TryGetValue(out bool resetValue) && resetValue))
                throw InvalidChange();
            string? json = isValue ? value?.ToJsonString() ?? "null" : null;
            IEditingSession session = sessions.RequireSession();

            return await MutateSceneAsync(session, (scene, history) =>
            {
                (Element owner, SceneDrawable placement) = FindPlacement(scene, target);
                if (scene.IsElementLocked(owner))
                    throw LockedEdit(scene, owner);

                Scene source = RequireSource(placement);
                SceneExposedProperty? exposure = source.ExposedProperties.FirstOrDefault(entry => entry.Id.Value == id);
                if (exposure is null || source.ResolveExposedProperty(exposure) is null)
                {
                    throw new ReconcileException(new ToolError(ErrorCode.StaleHandle,
                        "The source scene no longer exposes this property.", propertyId));
                }

                ScenePropertyOverride? prior = FindOverride(placement, id);
                string? before = prior?.JsonValue.Value;
                if (isValue)
                {
                    if (before != json)
                    {
                        history.ExecuteInTransaction(() =>
                        {
                            if (!placement.TrySetPropertyOverride(id, json!))
                                throw ReconcileException.Rejected("The value does not match the exposed property's type or constraints.", "change.value");
                        }, "Set Scene Property Override", cancellationToken: cancellationToken);
                    }
                }
                else if (prior is not null)
                {
                    history.ExecuteInTransaction(() => placement.PropertyOverrides.Remove(prior),
                        "Reset Scene Property Override", cancellationToken: cancellationToken);
                }

                ScenePropertyOverride? after = FindOverride(placement, id);
                bool changed = !string.Equals(before, after?.JsonValue.Value, StringComparison.Ordinal);
                return (changed, new SetScenePropertyResponse(target, id, changed, after is not null));
            }, cancellationToken).ConfigureAwait(false);
        });
    }

    private static ReconcileException InvalidChange()
        => ReconcileException.Rejected("Supply an object with a value field or a reset field set to true.", "change");

    private static (Element Owner, SceneDrawable Placement) FindPlacement(Scene scene, Guid id)
    {
        (Element Owner, SceneDrawable Placement)? match = null;
        foreach (Element element in scene.Children)
        {
            if (element.FindById(id) is not SceneDrawable placement)
                continue;

            if (match is not null)
                throw ReconcileException.Rejected("More than one placement matches this object ID.", "placementId");
            match = (element, placement);
        }

        return match ?? throw new ReconcileException(new ToolError(ErrorCode.StaleHandle,
            "No SceneDrawable with this object ID exists in the current scene.", id.ToString()));
    }

    private static Scene RequireSource(SceneDrawable placement)
        => placement.ResolveSourceScene() ?? throw ReconcileException.Rejected(
            "This placement has no resolved source scene.", "placementId");

    private static ScenePropertyOverride? FindOverride(SceneDrawable? placement, Guid propertyId)
        => placement?.PropertyOverrides.FirstOrDefault(entry => entry.ExposureId.Value == propertyId);

    private static bool TryReadStoredValue(ScenePropertyOverride? entry, out JsonNode? value)
    {
        value = null;
        if (entry is null)
            return false;

        try
        {
            value = JsonNode.Parse(entry.JsonValue.Value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
