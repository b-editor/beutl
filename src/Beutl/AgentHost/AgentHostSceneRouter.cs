using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Sessions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentHost;

internal static class AgentHostSceneRouter
{
    // Shared with the installed server, which advertises sceneId on exactly these tools.
    private static readonly FrozenSet<string> s_required = AgentHostSceneRouting.SceneRequired;
    private static readonly FrozenSet<string> s_optional = AgentHostSceneRouting.SceneOptional;

    public static void AddFilters(IMcpRequestFilterBuilder filters)
    {
        filters.AddListToolsFilter(next =>
            async (context, cancellationToken) =>
            {
                ListToolsResult result = await next(context, cancellationToken).ConfigureAwait(false);
                result.Tools = result
                    .Tools.Select(tool =>
                    {
                        if (!s_required.Contains(tool.Name) && !s_optional.Contains(tool.Name))
                            return tool;

                        // The SDK caches local schemas. Publish a clone with the host-specific target.
                        return LiveToolRouting.EditSchema(tool, (schema, properties) =>
                        {
                            properties.Remove("session");
                            properties[AgentHostSceneRouting.SceneIdArgument] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] =
                                    "Target scene ID from list_scenes or open_project/create_project/add_scene, of any project loaded in the window, shown or kept in the background. Pass it on every scene call. The project the window shows and the visible editor selection stay unchanged. Closed scenes receive an unselected background tab for normal history and save lifecycle; no attach or shared selected scene is used.",
                            };
                            LiveToolRouting.RemoveRequired(schema, "session");
                            if (s_required.Contains(tool.Name))
                            {
                                var required = schema["required"] as JsonArray;
                                if (required is null)
                                    schema["required"] = required = new JsonArray();
                                required.Add(AgentHostSceneRouting.SceneIdArgument);
                            }
                        });
                    })
                    .ToArray();
                return result;
            }
        );

        filters.AddCallToolFilter(next =>
            async (context, cancellationToken) =>
            {
                CallToolRequestParams original = context.Params;
                bool required = s_required.Contains(original.Name);
                if (!required && !s_optional.Contains(original.Name))
                    return await next(context, cancellationToken).ConfigureAwait(false);

                if (
                    original.Arguments is not { } arguments
                    || !arguments.TryGetValue(AgentHostSceneRouting.SceneIdArgument, out JsonElement id)
                )
                    return required ? InvalidTarget() : await next(context, cancellationToken).ConfigureAwait(false);
                if (
                    id.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(id.GetString(), out Guid sceneId)
                    || sceneId == Guid.Empty
                )
                    return InvalidTarget();

                // Session handles are not part of the live API, including legacy add_scene/save_project.
                if (arguments.ContainsKey("session"))
                    return InvalidTarget("Live MCP uses sceneId on each call; remove the session argument.");

                var localArguments = new Dictionary<string, JsonElement>(arguments, StringComparer.Ordinal);
                localArguments.Remove(AgentHostSceneRouting.SceneIdArgument);
                if (original.Name == "add_scene")
                    localArguments["session"] = JsonSerializer.SerializeToElement(sceneId.ToString());

                IServiceProvider services = context.Services!;
                var sessions = services.GetRequiredService<AgentSessionManager>();
                var gateway = services.GetRequiredService<EditorProjectSessionGateway>();
                sessions.UseRequestTarget(() => gateway.ResolveScene(sceneId));
                context.Params = LiveToolRouting.WithArguments(original, localArguments);
                try
                {
                    return await next(context, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    context.Params = original;
                }
            }
        );
    }

    private static CallToolResult InvalidTarget(string? message = null) =>
        new()
        {
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(
                        ToolResult<object?>.Failure(
                            ErrorCode.ValidationRejected,
                            message ?? AgentHostSceneRouting.InvalidSceneMessage,
                            AgentHostSceneRouting.SceneIdArgument,
                            AgentHostSceneRouting.InvalidSceneHint
                        ),
                        ToolResultExtensions.JsonOptions
                    ),
                },
            ],
        };
}
