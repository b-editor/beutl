using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Editor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Live;

// Live routing for the stdio MCP server. A call that names an instanceId is forwarded to that main
// window of a running Beutl after proving its identity with the profile's live MCP token; a call without
// one runs the server's own headless tools on project files. The agent chooses per call, and a
// call to a window that has closed fails instead of reaching a replacement or the headless editor.
public sealed class LiveMcpBroker : ILoadedProjectLocator
{
    public const string ListInstancesToolName = "list_instances";
    private const string InstanceIdArgument = "instanceId";
    private const string SessionArgument = "session";

    private static readonly TimeSpan s_defaultWatchInterval = TimeSpan.FromSeconds(2);

    private readonly AgentHostInstanceRegistry _registry;
    private readonly Func<string> _tokenProvider;
    private readonly ILogger _logger;
    private readonly Guid? _agentThreadId;
    private readonly string _brokerId = Guid.NewGuid().ToString("N");
    private readonly object _lock = new();
    private AgentHostPeerClient? _peers;
    private McpServer? _server;
    private string[]? _advertisedKeys;
    // The keys of the editors that did not answer the last tools/list.
    private readonly HashSet<string> _silentKeys = new(StringComparer.Ordinal);

    public LiveMcpBroker(AgentHostInstanceRegistry registry, Func<string> tokenProvider, ILogger? logger = null,
        Guid? agentThreadId = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        _registry = registry;
        _tokenProvider = tokenProvider;
        _logger = logger ?? NullLogger.Instance;
        _agentThreadId = agentThreadId;
    }

    // Reads the same discovery directory and token store the editors of that profile use. The
    // token is resolved lazily so a missing or invalid store surfaces as a tool error, not a crash.
    public static LiveMcpBroker CreateForProfile(string profileDirectory, ILogger? logger = null, Guid? agentThreadId = null)
        => new(
            new AgentHostInstanceRegistry(AgentHostInstanceRegistry.GetDefaultDirectory(profileDirectory)),
            () => LiveMcpTokenStore.GetOrCreate(profileDirectory),
            logger, agentThreadId);

    public void ConfigureServer(McpServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ServerInstructions =
            "Beutl video editor. Call list_instances first; each main window of a running Beutl is an instance, and its "
            + "projects list names every project it has loaded, the one it shows and those it keeps in the background. If "
            + "the project the user is working on is loaded in one, pass its instanceId on every call so edits happen live "
            + "there, whether or not the window shows that project; scene operations there also take sceneId from list_scenes. "
            + "Without instanceId, calls work headlessly on project files through file sessions returned by "
            + "open_project/create_project. A running Beutl keeps its own copy of each project it has loaded, so after "
            + "writing such a project's scene or element files by any means, call reload_from_disk there with instanceId "
            + "and the sceneId of each changed scene. It does not read the project's list of scenes again, so add or remove "
            + "scenes of such a project with add_scene and remove_scene on that instance. "
            + "File paths passed to tools must be absolute. "
            + "Everything placed on the timeline is part of the Beutl project, whatever made it: HTML clips (pages written in "
            + "HTML, CSS and JavaScript that Beutl draws), Beutl's own elements and the tools of installed extensions mix "
            + "freely, and get_started says what each is good at. "
            + "A call naming the instanceId of a window that has closed returns instance_unavailable rather than editing "
            + "another project.";
        options.Capabilities ??= new ServerCapabilities();
        options.Capabilities.Tools ??= new ToolsCapability();
        options.Capabilities.Tools.ListChanged = true;
    }

    // Wraps the server's own tool pipeline: tools/list gains live targeting, tools/call is routed.
    public static void AddFilters(IMcpRequestFilterBuilder filters)
    {
        filters.AddListToolsFilter(next => async (context, cancellationToken) =>
        {
            ListToolsResult result = await next(context, cancellationToken).ConfigureAwait(false);
            var broker = context.Services!.GetRequiredService<LiveMcpBroker>();
            return await broker.DescribeToolsAsync(context.Server, result, cancellationToken).ConfigureAwait(false);
        });

        filters.AddCallToolFilter(next => (context, cancellationToken) =>
        {
            var broker = context.Services!.GetRequiredService<LiveMcpBroker>();
            return broker.RouteAsync(context, next, cancellationToken);
        });
    }

    // Sends tools/list_changed while editors start and exit, and once one that was too busy answers, so an agent
    // that connected before Beutl was open (or whose editor was replaced) refreshes the live-only tools.
    public Task WatchAsync(CancellationToken cancellationToken)
        => WatchAsync(s_defaultWatchInterval, cancellationToken);

    public async Task WatchAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                string[] current = ReadAdvertisedKeys();
                string[] answering = await FindAnsweringAsync(cancellationToken).ConfigureAwait(false);
                McpServer? server;
                bool changed;
                lock (_lock)
                {
                    // Compare against the set the last tools/list answer was based on; before any
                    // tools/list there is nothing a client could have cached.
                    changed = _advertisedKeys is not null && !current.SequenceEqual(_advertisedKeys);
                    if (changed)
                        _advertisedKeys = current;
                    foreach (string key in answering)
                        changed |= _silentKeys.Remove(key);
                    server = _server;
                }

                if (changed && server is not null)
                {
                    try
                    {
                        await server.SendMessageAsync(
                            new JsonRpcNotification { Method = NotificationMethods.ToolListChangedNotification },
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug(ex, "Could not notify the client that the MCP tools changed.");
                    }
                }

                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // Those whose tools the client does not know yet, as they did not answer when it asked for the list.
    private async Task<string[]> FindAnsweringAsync(CancellationToken cancellationToken)
    {
        string[] silent;
        lock (_lock)
            silent = [.. _silentKeys];
        if (silent.Length == 0 || !TryGetPeers(out AgentHostPeerClient? peers, out _))
            return [];

        string?[] answering = await Task.WhenAll(
            _registry.Read().Where(registration => silent.Contains(AdvertisedKey(registration))).Select(AskAsync)).ConfigureAwait(false);
        return [.. answering.OfType<string>()];

        async Task<string?> AskAsync(AgentHostInstanceRegistration registration)
        {
            try
            {
                return await peers.ListToolsAsync(registration, cancellationToken).ConfigureAwait(false) is null ? null : AdvertisedKey(registration);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The server would end with the watcher.
                _logger.LogDebug(ex, "An editor could not be asked for its MCP tools.");
                return null;
            }
        }
    }

    public async Task<ToolResult<ListAgentHostInstancesResponse>> ListInstancesAsync(CancellationToken cancellationToken)
    {
        if (!TryGetPeers(out AgentHostPeerClient? peers, out ToolError? unavailable))
            return new ToolResult<ListAgentHostInstancesResponse>(null, unavailable);

        AgentHostInstanceRegistration[] registrations = _registry.Read().ToArray();
        AgentHostInstanceInfo?[] infos = await Task.WhenAll(
            registrations.Select(entry => peers.ReadInfoAsync(entry, cancellationToken))).ConfigureAwait(false);
        // No connected instance: this server never picks one on the agent's behalf.
        return ToolResult<ListAgentHostInstancesResponse>.Success(
            new ListAgentHostInstancesResponse(null, LiveToolRouting.OrderByProcess(infos)));
    }

    // Asks every running window, oldest first. One that does not answer, or credentials that cannot be read, count as
    // not having the project, as nothing then proves that it is loaded.
    public async ValueTask<string?> FindInstanceAsync(string fullPath, CancellationToken cancellationToken)
    {
        AgentHostInstanceRegistration[] registrations = [.. OldestFirst(_registry.Read())];
        if (registrations.Length == 0 || !TryGetPeers(out AgentHostPeerClient? peers, out _))
            return null;

        AgentHostInstanceInfo?[] infos = await Task.WhenAll(
            registrations.Select(entry => peers.ReadInfoAsync(entry, cancellationToken))).ConfigureAwait(false);
        return infos.FirstOrDefault(info => info?.HasLoaded(fullPath) == true)?.InstanceId;
    }

    internal async ValueTask<ListToolsResult> DescribeToolsAsync(
        McpServer server, ListToolsResult local, CancellationToken cancellationToken)
    {
        Attach(server);
        var tools = new List<Tool>();
        var localNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (Tool tool in local.Tools)
        {
            localNames.Add(tool.Name);
            tools.Add(tool.Name == ListInstancesToolName ? tool : WithLiveTarget(tool));
        }

        IReadOnlyList<AgentHostInstanceRegistration> registrations = _registry.Read();
        var silent = new List<string>();

        // Tools that exist only inside an editor (scene discovery, extension tools)
        // always need an instanceId. Every running instance is asked, oldest first, so a package
        // loaded in only one editor is still listed and one unresponsive editor hides nothing.
        if (registrations.Count > 0 && TryGetPeers(out AgentHostPeerClient? peers, out _))
        {
            AgentHostInstanceRegistration[] ordered = OldestFirst(registrations).ToArray();
            IList<Tool>?[] remote = await Task.WhenAll(ordered
                .Select(registration => peers.ListToolsAsync(registration, cancellationToken))).ConfigureAwait(false);
            for (int i = 0; i < ordered.Length; i++)
            {
                if (remote[i] is not { } listed)
                {
                    silent.Add(AdvertisedKey(ordered[i]));
                    continue;
                }

                foreach (Tool tool in listed)
                {
                    if (localNames.Add(tool.Name))
                        tools.Add(RequireInstance(tool));
                }
            }
        }

        lock (_lock)
        {
            _advertisedKeys = registrations.Select(AdvertisedKey).Order(StringComparer.Ordinal).ToArray();
            _silentKeys.Clear();
            _silentKeys.UnionWith(silent);
        }

        local.Tools = tools;
        return local;
    }

    internal async ValueTask<CallToolResult> RouteAsync(
        RequestContext<CallToolRequestParams> context,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        CancellationToken cancellationToken)
    {
        Attach(context.Server);
        CallToolRequestParams? request = context.Params;
        if (request is null)
            return await next(context, cancellationToken).ConfigureAwait(false);

        IDictionary<string, JsonElement>? arguments = request.Arguments;
        JsonElement id = default;
        bool hasInstanceId = arguments is not null && arguments.TryGetValue(InstanceIdArgument, out id);
        if (!hasInstanceId)
        {
            // remove_scene takes a project member's ID directly in both hosts, and open_project the scene of a file session.
            if (arguments is not null && arguments.ContainsKey(AgentHostSceneRouting.SceneIdArgument)
                && request.Name is not (SceneTools.RemoveSceneToolName or SessionTools.OpenProjectToolName))
                return SceneWithoutInstance();
            if (!IsLocalTool(context.Server, request.Name))
                return LiveOnly(request.Name);
            // The advertised schema stops requiring a session so that live calls validate.
            if (RequiresSession(context.Server, request.Name) && arguments?.ContainsKey(SessionArgument) != true)
                return NoTarget(request.Name);
            // Headless: the server's own file-backed tools. The editor gets this session's id as the
            // client identity, so two MCP clients reaching the same broker stay distinct actors.
            string clientId = AgentHostPeerClient.SanitizeHeaderValue(context.Server.SessionId) ?? _brokerId;
            using (HistoryOriginScope.Enter(HistoryOrigin.ForExternalMcp(
                       clientId, AgentHostPeerClient.SanitizeHeaderValue(context.Server.ClientInfo?.Name))))
            {
                return await next(context, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!LiveToolRouting.TryGetInstanceId(request.Name, id, out string? instanceId))
            return LiveToolResults.InvalidInstanceId();

        if (AgentHostSceneRouting.SceneRequired.Contains(request.Name)
            && !arguments!.ContainsKey(AgentHostSceneRouting.SceneIdArgument))
        {
            return InstanceWithoutScene();
        }

        if (!TryGetPeers(out AgentHostPeerClient? peers, out ToolError? unavailable))
            return LiveToolResults.Error(unavailable);

        // An explicit target never moves: a window that has closed fails here even if a replacement is
        // registered, so an edit cannot land in another project or fall back to the headless editor.
        CallToolResult result = await peers.ForwardAsync(
                instanceId, LiveToolRouting.WithoutArgument(request, arguments!, InstanceIdArgument), context.Server,
                cancellationToken)
            .ConfigureAwait(false);
        return request.Name == QueryTools.GetStartedToolName
            ? WithServedSkills(result, context.Services?.GetService<AgentToolkitServedSkills>())
            : result;
    }

    // An editor's get_started recommends the skills its own host serves, and that host serves no optional skill. The
    // agent reads skills from this server, though, which serves the optional ones its launcher names, so the answer
    // recommends this server's skills instead, as a call without instanceId does. An answer without a list of them,
    // such as an error, is passed on as it is.
    private static CallToolResult WithServedSkills(CallToolResult forwarded, AgentToolkitServedSkills? servedSkills)
    {
        if (forwarded.Content.FirstOrDefault() is not TextContentBlock text)
            return forwarded;

        JsonObject? payload;
        try
        {
            payload = JsonNode.Parse(text.Text) as JsonObject;
        }
        catch (JsonException)
        {
            return forwarded;
        }

        if (payload?["value"] is JsonObject value && value["recommendedSkills"] is JsonArray)
        {
            value["recommendedSkills"] = JsonSerializer.SerializeToNode(
                QueryTools.CreateRecommendedSkills(servedSkills?.OptionalGroups ?? AgentToolkitOptionalGroups.None),
                ToolResultExtensions.ToolSerializerOptions);
            text.Text = payload.ToJsonString(ToolResultExtensions.ToolSerializerOptions);
        }

        return forwarded;
    }

    private bool TryGetPeers([NotNullWhen(true)] out AgentHostPeerClient? peers, [NotNullWhen(false)] out ToolError? unavailable)
    {
        lock (_lock)
        {
            if (_peers is null)
            {
                try
                {
                    _peers = new AgentHostPeerClient(_registry, new AgentHostInstanceAuthentication(_tokenProvider(), _brokerId),
                        _agentThreadId, _agentThreadId is null ? _brokerId : null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _logger.LogWarning(ex, "The live MCP token of the Beutl profile could not be read.");
                    peers = null;
                    unavailable = new ToolError(ErrorCode.LiveUnavailable,
                        "The live MCP credentials of this Beutl profile could not be read: " + ex.Message,
                        "token",
                        "Start Beutl once so it creates the profile's live MCP token, or point BEUTL_HOME of this server entry at the profile Beutl uses. Headless calls without instanceId still work.");
                    return false;
                }
            }

            peers = _peers;
            unavailable = null;
            return true;
        }
    }

    private void Attach(McpServer server)
    {
        lock (_lock)
            _server ??= server;
    }

    // Instance ID plus tools version: a package that added or removed tools in a running editor is
    // announced the same way a started or exited editor is.
    private string[] ReadAdvertisedKeys()
        => _registry.Read().Select(AdvertisedKey).Order(StringComparer.Ordinal).ToArray();

    private static string AdvertisedKey(AgentHostInstanceRegistration registration)
        => registration.InstanceId + ":" + registration.ToolsVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static IEnumerable<AgentHostInstanceRegistration> OldestFirst(IReadOnlyList<AgentHostInstanceRegistration> registrations)
        => registrations
            .OrderBy(entry => entry.ProcessStartTime)
            .ThenBy(entry => entry.InstanceId, StringComparer.Ordinal);

    private static bool IsLocalTool(McpServer server, string name)
        => server.ServerOptions.ToolCollection is { } collection && collection.TryGetPrimitive(name, out _);

    private static bool RequiresSession(McpServer server, string name)
        => server.ServerOptions.ToolCollection is { } collection
           && collection.TryGetPrimitive(name, out McpServerTool? tool)
           && tool.ProtocolTool.InputSchema.TryGetProperty("required", out JsonElement required)
           && required.EnumerateArray().Any(item => item.ValueEquals(SessionArgument));

    // The headless schema plus the live target: instanceId selects a running editor, sceneId its
    // scene, and the file session stops being required because live calls never carry one.
    private static Tool WithLiveTarget(Tool tool)
        => LiveToolRouting.EditSchema(tool, (schema, properties) =>
        {
            properties[InstanceIdArgument] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "ID of the running Beutl instance (from list_instances) to run this call in; the edit then appears live in its editor. Omit to work headlessly on project files."
            };
            // Only the tools the editor scene-routes take a scene; on any other tool the editor would
            // reject sceneId as an unknown argument.
            if (AgentHostSceneRouting.AcceptsScene(tool.Name))
            {
                properties[AgentHostSceneRouting.SceneIdArgument] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Live only: ID of the target scene in that instance (from list_scenes there). Pass it together with instanceId; omit it for headless file sessions."
                };
            }

            if (properties[SessionArgument] is JsonObject session)
            {
                string description = session["description"]?.GetValue<string>() ?? "";
                session["description"] = (description.Length == 0 ? "" : description.TrimEnd() + " ")
                                         + "Headless only; omit when instanceId is given.";
            }

            LiveToolRouting.RemoveRequired(schema, SessionArgument);
        });

    private static Tool RequireInstance(Tool tool)
    {
        Tool live = LiveToolRouting.EditSchema(tool, (schema, properties) =>
        {
            properties[InstanceIdArgument] ??= new JsonObject
            {
                ["type"] = "string",
                ["description"] = "ID of the running Beutl instance (from list_instances) that runs this tool."
            };
            var required = schema["required"] as JsonArray;
            if (required is null)
                schema["required"] = required = new JsonArray();
            if (!required.Any(item => item?.GetValue<string>() == InstanceIdArgument))
                required.Add(InstanceIdArgument);
        });
        live.Description = "Live only (requires instanceId). " + (tool.Description ?? "");
        return live;
    }

    private static CallToolResult SceneWithoutInstance()
        => LiveToolResults.Error(ErrorCode.ValidationRejected,
            "sceneId targets a scene in a running Beutl instance; pass instanceId as well.", InstanceIdArgument,
            "Call list_instances for the instanceId, or omit sceneId and use a headless session from open_project/create_project. Such a session edits one scene at a time: save_project, then open_project with sceneId, goes to another scene of the project.");

    private static CallToolResult InstanceWithoutScene()
        => LiveToolResults.Error(ErrorCode.ValidationRejected,
            AgentHostSceneRouting.InvalidSceneMessage, AgentHostSceneRouting.SceneIdArgument,
            AgentHostSceneRouting.InvalidSceneHint);

    private static CallToolResult NoTarget(string toolName)
        => LiveToolResults.Error(ErrorCode.ValidationRejected,
            $"'{toolName}' needs a session, or an instanceId and sceneId for a running Beutl instance.", SessionArgument,
            "Use the session from open_project/create_project, or call list_instances for the instanceId.");

    private static CallToolResult LiveOnly(string toolName)
        => LiveToolResults.Error(ErrorCode.ValidationRejected,
            $"'{toolName}' runs only inside a running Beutl instance.", InstanceIdArgument,
            "Call list_instances and pass the instanceId of the instance to use.");
}
