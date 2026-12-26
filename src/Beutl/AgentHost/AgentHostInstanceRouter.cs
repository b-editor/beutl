using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.AgentToolkit.Live;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentHost;

// Routes a tool call carrying an instanceId to the right main window of this profile, in this process or
// in another one. Discovery, identity proof and forwarding are the AgentHostPeerClient the live MCP broker
// uses as well.
internal sealed class AgentHostInstanceRouter
{
    internal const string InstanceHeader = AgentHostPeerClient.InstanceHeader;

    private readonly AgentHostInstanceRegistry _registry;
    private readonly ProjectService _projects;
    private readonly EditorService _editors;
    private readonly AgentHostInstanceAuthentication _authentication;
    private readonly AgentHostPeerClient _peers;

    public AgentHostInstanceRouter(
        AgentHostInstanceRegistry registry,
        ProjectService projects,
        EditorService editors,
        string token,
        string? instanceId = null
    )
    {
        _registry = registry;
        _projects = projects;
        _editors = editors;
        _authentication = new AgentHostInstanceAuthentication(token, instanceId ?? Guid.NewGuid().ToString("N"));
        _peers = new AgentHostPeerClient(registry, _authentication);
    }

    public string InstanceId => _authentication.InstanceId;

    public AgentHostIdentityProof CreateIdentityProof(string challenge) => _authentication.CreateProof(challenge);

    public bool IsForwardToken(string provided) => _authentication.IsForwardToken(provided);

    public async Task<AgentHostInstanceInfo> GetInfoAsync(CancellationToken cancellationToken) =>
        await Dispatcher.UIThread.InvokeAsync(
            () =>
            {
                Project? project = _projects.CurrentProject.Value;
                var editor = _editors.SelectedTabItem.Value?.Context.Value as EditViewModel;
                string? projectPath = project?.Uri is { IsFile: true } uri ? uri.LocalPath : null;
                return new AgentHostInstanceInfo(
                    InstanceId,
                    Environment.ProcessId,
                    ProjectNameOf(project, projectPath),
                    projectPath,
                    editor?.Scene.Id.Value.ToString(),
                    editor?.Scene.Name.Value
                )
                {
                    Projects =
                    [
                        .. _projects
                            .Sessions.Sessions.Where(session => session.FilePath is not null)
                            .Select(session => new AgentHostInstanceProject(
                                ProjectNameOf(session.Project, session.FilePath),
                                session.FilePath!,
                                ReferenceEquals(session.Project, project)
                            )),
                    ],
                };
            },
            DispatcherPriority.Normal,
            cancellationToken
        );

    private static string? ProjectNameOf(Project? project, string? projectPath) =>
        string.IsNullOrWhiteSpace(project?.Name.Value)
            ? Path.GetFileNameWithoutExtension(projectPath)
            : project.Name.Value;

    public async Task<ListAgentHostInstancesResponse> ListAsync(CancellationToken cancellationToken)
    {
        AgentHostInstanceInfo self = await GetInfoAsync(cancellationToken).ConfigureAwait(false);
        Task<AgentHostInstanceInfo?>[] tasks = _registry
            .Read()
            .Where(entry => entry.InstanceId != InstanceId)
            .Select(entry => _peers.ReadInfoAsync(entry, cancellationToken))
            .ToArray();
        AgentHostInstanceInfo?[] instances = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new ListAgentHostInstancesResponse(InstanceId, LiveToolRouting.OrderByProcess(instances.Prepend(self)));
    }

    public ValueTask<CallToolResult> ForwardAsync(
        string instanceId,
        CallToolRequestParams parameters,
        McpServer server,
        CancellationToken cancellationToken
    ) => _peers.ForwardAsync(instanceId, parameters, server, cancellationToken);

    public static void AddFilters(IMcpRequestFilterBuilder filters)
    {
        filters.AddListToolsFilter(next =>
            async (context, cancellationToken) =>
            {
                ListToolsResult result = await next(context, cancellationToken).ConfigureAwait(false);
                // Clone protocol tools: they are cached by the SDK and must keep their local schemas.
                result.Tools = result
                    .Tools.Select(tool =>
                    {
                        if (tool.Name == "list_instances")
                            return tool;

                        return LiveToolRouting.EditSchema(tool, (_, properties) =>
                            properties["instanceId"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] =
                                    "Target Beutl instance ID from list_instances, which lists one for each main window. Pass the same ID on every call, including scene discovery, read, edit, history, render and job polling. Omit to operate on the connected instance.",
                            }
                        );
                    })
                    .ToArray();
                return result;
            }
        );

        filters.AddCallToolFilter(next =>
            async (context, cancellationToken) =>
            {
                CallToolRequestParams original = context.Params;
                if (
                    original?.Arguments is not { } arguments
                    || !arguments.TryGetValue("instanceId", out JsonElement id)
                )
                    return await next(context, cancellationToken).ConfigureAwait(false);

                if (!LiveToolRouting.TryGetInstanceId(original.Name, id, out string? instanceId))
                    return LiveToolResults.InvalidInstanceId();

                CallToolRequestParams parameters = LiveToolRouting.WithoutArgument(original, arguments, "instanceId");
                var router = context.Services!.GetRequiredService<AgentHostInstanceRouter>();
                if (instanceId != router.InstanceId)
                    return await router
                        .ForwardAsync(instanceId, parameters, context.Server, cancellationToken)
                        .ConfigureAwait(false);

                context.Params = parameters;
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
}
