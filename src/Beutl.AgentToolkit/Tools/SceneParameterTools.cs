using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Animation;
using Beutl.Language;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record SceneParameterTargetInfo(string ObjectId, string PropertyName);

public sealed record SceneParameterInfo(
    string Id,
    string Name,
    string ValueKind,
    JsonNode? DefaultValue,
    JsonNode? Value,
    bool IsOverridden,
    IReadOnlyList<SceneParameterTargetInfo> Targets)
{
    public bool IsAnimated { get; init; }

    public bool HasExpression { get; init; }
}

public sealed record ReadSceneParametersResponse(
    string SourceSceneId,
    string? PlacementId,
    IReadOnlyList<SceneParameterInfo> Parameters);

public sealed record SetSceneParameterResponse(bool Changed, SceneParameterInfo Parameter);

[McpServerToolType]
public sealed class SceneParameterTools(AgentSessionManager sessions) : ToolBase
{
    [McpServerTool(Name = "read_scene_parameters")]
    [Description("Lists named scene parameters, their type, source default and connected properties. Pass a placement ID to read its stored override values and whether they have animation or an expression. Animated values are reported before time-based evaluation. In the running editor, pass sceneId.")]
    public ToolResult<ReadSceneParametersResponse> ReadSceneParameters(
        [Description("SceneDrawable object ID in the current scene. Omit to list the current scene's own published parameters.")]
        string? placementId = null)
        => Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            return session.ReadOnSession(() =>
            {
                Scene scene = RequireSceneRoot(session);
                SceneDrawable? placement = placementId is null ? null : FindPlacement(scene, placementId);
                Scene source = placement is null ? scene : FindSource(placement);
                return new ReadSceneParametersResponse(
                    source.Id.Value.ToString(),
                    placement?.Id.Value.ToString(),
                    source.Parameters.Select(parameter => Describe(parameter, placement)).ToArray());
            });
        });

    [McpServerTool(Name = "set_scene_parameter_override")]
    [Description("Changes the base value of one published parameter on one scene placement without removing its animation or expression. Pass reset to clear the local override and inherit the source default again. The edit is undoable. In the running editor, pass sceneId.")]
    public ValueTask<ToolResult<SetSceneParameterResponse>> SetSceneParameterOverride(
        [Description("SceneDrawable object ID in the current scene.")]
        string placementId,
        [Description("Parameter ID from read_scene_parameters for that placement.")]
        string parameterId,
        [Description("The new value encoded as JSON, e.g. 42 or \"#FF0000\". Omit when reset is true.")]
        string? valueJson = null,
        [Description("True to remove the override and inherit the source default.")]
        bool reset = false,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(() =>
        {
            if (reset == (valueJson is not null))
                throw ReconcileException.Rejected("Supply either valueJson or reset=true, not both.", nameof(valueJson));

            Guid id = ParseId(parameterId, nameof(parameterId));
            return MutateSceneAsync(sessions.RequireSession(), (scene, history) =>
            {
                SceneDrawable placement = FindPlacement(scene, placementId);
                if (placement.FindHierarchicalParent<Element>() is { } element && scene.IsElementLocked(element))
                    throw LockedEdit(scene, element);

                Scene source = FindSource(placement);
                SceneParameter parameter = source.Parameters.FirstOrDefault(p => p.Id.Value == id)
                    ?? throw new ReconcileException(new ToolError(
                        ErrorCode.StaleHandle, "That parameter is no longer published by the referenced scene.", parameterId));

                string? before = placement.FindParameterOverride(id)?.GetJsonValue();
                history.ExecuteInTransaction(() =>
                {
                    if (reset)
                    {
                        placement.ResetParameterOverride(id);
                    }
                    else if (!placement.TrySetParameterOverride(parameter, valueJson!))
                    {
                        throw ReconcileException.Rejected(
                            $"Supply valid JSON for the parameter's {parameter.ValueKind.Value} value.", nameof(valueJson));
                    }
                }, CommandNames.EditProperty, cancellationToken: cancellationToken);

                bool changed = !string.Equals(before, placement.FindParameterOverride(id)?.GetJsonValue(), StringComparison.Ordinal);
                return (changed, new SetSceneParameterResponse(changed, Describe(parameter, placement)));
            }, cancellationToken);
        });

    private static SceneParameterInfo Describe(SceneParameter parameter, SceneDrawable? placement)
    {
        string defaults = parameter.GetDefaultJson();
        SceneParameterOverride? item = placement?.FindParameterOverride(parameter.Id.Value);
        IExpressionProperty? input = placement?.FindParameterInputProperty(parameter);
        return new SceneParameterInfo(
            parameter.Id.Value.ToString(),
            parameter.Name.Value,
            parameter.ValueKind.Value,
            ReadJson(defaults),
            ReadJson(placement?.GetEffectiveParameterJson(parameter) ?? defaults),
            item is not null,
            parameter.Targets.Select(target =>
                new SceneParameterTargetInfo(target.ObjectId.Value.ToString(), target.PropertyName.Value)).ToArray())
        {
            IsAnimated = input?.GetPropertyAnimation() is not null,
            HasExpression = input?.HasExpression == true
        };
    }

    // A malformed persisted value must not hide unrelated parameters from discovery.
    private static JsonNode? ReadJson(string json)
    {
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }

    private static SceneDrawable FindPlacement(Scene scene, string id)
        => scene.FindById(ParseId(id, nameof(id))) as SceneDrawable
            ?? throw new ReconcileException(new ToolError(ErrorCode.StaleHandle, "The scene placement was not found.", id));

    private static Scene FindSource(SceneDrawable placement)
        => placement.TryGetReferencedScene()
            ?? throw ReconcileException.Rejected("Select a resolvable scene reference on the placement first.", placement.Id.Value.ToString());

    private static Guid ParseId(string value, string parameter)
        => Guid.TryParse(value, out Guid id) && id != Guid.Empty
            ? id
            : throw ReconcileException.Rejected("Supply a valid object ID.", parameter);
}
