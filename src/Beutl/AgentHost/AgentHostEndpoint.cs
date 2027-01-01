using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Beutl.AgentToolkit;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Feedback;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Reactive.Bindings;

namespace Beutl.AgentHost;

public sealed class AgentHostEndpoint : IAsyncDisposable
{
    internal const int DefaultPort = 59737;

    private static readonly TimeSpan s_shutdownTimeout = TimeSpan.FromSeconds(2);
    private static readonly ILogger s_logger = Log.CreateLogger<AgentHostEndpoint>();
    private readonly ProjectService _projectService;
    private readonly EditorService _editorService;
    private readonly AiAgentConfig _config;
    private readonly string? _feedbackTraceId;
    private readonly int _preferredPort;
    private readonly Func<CancellationToken, Task>? _beforeStart;
    private readonly Func<EndPoint, Socket>? _createBoundListenSocket;
    private readonly Func<string>? _tokenFactory;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private readonly AgentHostInstanceRegistry _instanceRegistry;
    private AgentHostInstanceRouter? _instanceRouter;
    private readonly ExtensionToolCatalog _extensionTools;
    private readonly AgentEditFollower _editFollower;
    private readonly object _lifecycleLock = new();
    private readonly CancellationTokenSource _startupCancellation = new();
    private bool _stopRequested;
    private WebApplication? _application;
    private Uri? _endpointUri;
    private Task? _startupTask;
    private Task? _stopTask;
    private AgentHostInstanceLease? _instanceRegistration;
    private long _toolsVersion;

    internal AgentHostEndpoint(ProjectService projectService, EditorService editorService,
        string? feedbackTraceId = null)
        : this(projectService, editorService,
            editorService.AppServices.GetRequiredService<GlobalConfiguration>().AiAgentConfig,
            feedbackTraceId: feedbackTraceId)
    {
    }

    internal AgentHostEndpoint(ProjectService projectService, EditorService editorService,
        AiAgentConfig config, string? tokenStoreDirectory = null, string? feedbackTraceId = null)
        : this(projectService, editorService, DefaultPort, "", config,
            tokenFactory: () => ResolveToken(config, tokenStoreDirectory), feedbackTraceId: feedbackTraceId)
    {
    }

    internal static string ResolveToken(AiAgentConfig config, string? tokenStoreDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        return LiveMcpTokenStore.GetOrCreate(
            tokenStoreDirectory ?? BeutlEnvironment.GetHomeDirectoryPath(), config.LiveMcpToken.Value);
    }

    internal AgentHostEndpoint(
        ProjectService projectService,
        EditorService editorService,
        int preferredPort,
        string token,
        Func<CancellationToken, Task>? beforeStart = null,
        string? registryDirectory = null,
        Func<EndPoint, Socket>? createBoundListenSocket = null,
        string? feedbackTraceId = null)
        : this(
            projectService,
            editorService,
            preferredPort,
            token,
            editorService.AppServices.GetRequiredService<GlobalConfiguration>().AiAgentConfig,
            beforeStart,
            registryDirectory,
            createBoundListenSocket: createBoundListenSocket,
            feedbackTraceId: feedbackTraceId)
    {
    }

    private AgentHostEndpoint(
        ProjectService projectService,
        EditorService editorService,
        int preferredPort,
        string token,
        AiAgentConfig config,
        Func<CancellationToken, Task>? beforeStart = null,
        string? registryDirectory = null,
        Func<string>? tokenFactory = null,
        Func<EndPoint, Socket>? createBoundListenSocket = null,
        string? feedbackTraceId = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (preferredPort is < 1 or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(preferredPort));
        }

        if (string.IsNullOrWhiteSpace(token) && tokenFactory is null)
        {
            throw new ArgumentException("Token must not be empty.", nameof(token));
        }

        _projectService = projectService;
        _editorService = editorService;
        _config = config;
        _feedbackTraceId = feedbackTraceId;
        _preferredPort = preferredPort;
        _beforeStart = beforeStart;
        _createBoundListenSocket = createBoundListenSocket;
        _tokenFactory = tokenFactory;
        Token = token;
        // The same directory the live MCP broker reads, so an agent launched outside this process
        // discovers every editor of the profile.
        _instanceRegistry = new AgentHostInstanceRegistry(registryDirectory
            ?? AgentHostInstanceRegistry.GetDefaultDirectory(BeutlEnvironment.GetHomeDirectoryPath()));
        if (tokenFactory is null)
            _instanceRouter = CreateInstanceRouter(token);
        _extensionTools = new ExtensionToolCatalog(
            editorService.ExtensionProvider,
            new EditorExtensionToolRunner(
                editorService, new EditorContextServices(editorService, editorService.ExtensionProvider)),
            Log.CreateLogger<ExtensionToolCatalog>());
        _extensionTools.ToolsChanged += OnExtensionToolsChanged;
        _editFollower = new AgentEditFollower(editorService, config);
        TurnHistory = new() { ReadHtmlTexts = history => FindEditor(history)?.HtmlCompositions?.Texts };
    }

    public string Token { get; private set; }

    public string InstanceId => _instanceId;

    // Correlates agent feedback with the launch's telemetry logs, both for the
    // in-app client and for the stdio server's environment.
    internal string? FeedbackTraceId => _feedbackTraceId;

    internal AgentTurnHistoryTracker TurnHistory { get; }

    // Test seam: exports with these encoders instead of the registered ones.
    internal EncoderRegistration? Encoders { get; init; }

    // Test seam: presets of the test's own.
    internal IOutputPresetStore Presets { get; init; } = OutputPresetService.Instance;

    internal IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> RunningOutputs => _editorService.RunningOutputs;

    // The open editor that owns the history: a tab of the active project, a background one, or one of another loaded project.
    internal EditViewModel? FindEditor(HistoryManager history)
        => _editorService.TabItems.Concat(_editorService.InactiveTabItems).Select(tab => tab.Context.Value)
            .OfType<EditViewModel>().FirstOrDefault(editor => ReferenceEquals(editor.HistoryManager, history));

    internal IReadOnlyList<EditViewModel> EditorsOf(string projectFile)
        => [.. _editorService.TabItems.Concat(_editorService.InactiveTabItems).Select(tab => tab.Context.Value).OfType<EditViewModel>()
            .Where(editor => AgentTurnHistoryTracker.ProjectFileOf(editor.Scene) is { } file
                && FilePathComparison.AreSameCanonicalPath(file, projectFile))];

    private AgentHostInstanceRouter InstanceRouter => _instanceRouter
        ?? throw new InvalidOperationException("The live MCP credentials have not been initialized.");

    private AgentHostInstanceRouter CreateInstanceRouter(string token)
        => new(_instanceRegistry, _projectService, _editorService, token, _instanceId);

    public Uri? EndpointUri
    {
        get
        {
            lock (_lifecycleLock)
                return _endpointUri;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
                return _application is not null;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        Task startup;
        TaskCompletionSource? completion = null;
        CancellationToken startupToken = default;
        lock (_lifecycleLock)
        {
            // This endpoint is a one-shot application-lifetime resource. Sharing the startup task
            // makes concurrent callers observe the same result and gives StopAsync something
            // concrete to join before project services are torn down.
            if (_stopRequested)
                return Task.CompletedTask;

            if (_startupTask is null)
            {
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _startupTask = completion.Task;
                startupToken = _startupCancellation.Token;
            }
            startup = _startupTask;
        }

        if (completion is not null)
            _ = Task.Run(() => CompleteStartupAsync(startupToken, completion));
        return cancellationToken.CanBeCanceled
            ? startup.WaitAsync(cancellationToken)
            : startup;
    }

    private async Task CompleteStartupAsync(CancellationToken token, TaskCompletionSource completion)
    {
        try
        {
            await StartCoreAsync(token).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (OperationCanceledException ex) when (token.IsCancellationRequested)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        if (_beforeStart is { } beforeStart)
            await beforeStart(cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (_tokenFactory is { } tokenFactory)
        {
            // This path runs on the shared startup task, away from editor construction.
            // Store failures are observed by StartInBackground without stopping the editor.
            string token = tokenFactory();
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(_config.LiveMcpToken.Value))
            {
                // Only remove the legacy copy after durable publication. Configuration events
                // and their auto-save must stay on the UI thread with other settings changes.
                await Dispatcher.UIThread.InvokeAsync(() => _config.LiveMcpToken.Value = "",
                    DispatcherPriority.Normal, cancellationToken);
            }
            Token = token;
            _instanceRouter = CreateInstanceRouter(token);
        }

        int port = _preferredPort;
        while (true)
        {
            WebApplication app = CreateApplication(port);

            try
            {
                await app.StartAsync(cancellationToken).ConfigureAwait(false);

                IServerAddressesFeature addresses = app.Services
                    .GetRequiredService<IServer>()
                    .Features
                    .Get<IServerAddressesFeature>()!;
                string address = addresses.Addresses.Single();

                var endpointUri = new Uri(new Uri(address), "/mcp");

                bool stopRequested;
                lock (_lifecycleLock)
                {
                    stopRequested = _stopRequested;
                    if (!stopRequested)
                    {
                        try { _instanceRegistration = _instanceRegistry.Register(InstanceId, endpointUri, _toolsVersion); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            s_logger.LogWarning(ex,
                                "Could not register the agent host for discovery. Direct live MCP access remains available.");
                        }
                        _application = app;
                        // Publish EndpointUri only after the stop check: TakeApplication already
                        // cleared it (while still null), so setting it before this check would leave
                        // a dead URL visible to the settings page after a stop-during-startup race.
                        _endpointUri = endpointUri;
                    }
                }

                // StopAsync ran while app.StartAsync was in flight (so it couldn't see/take
                // _application): stop the just-started host here instead of leaving it running.
                if (stopRequested)
                    await StopAndDisposeWithTimeoutAsync(app).ConfigureAwait(false);

                return;
            }
            catch (Exception ex) when (IsPortUnavailable(ex))
            {
                await app.DisposeAsync().ConfigureAwait(false);
                if (port >= IPEndPoint.MaxPort)
                {
                    throw;
                }

                port++;
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    public void StartInBackground()
    {
        _ = ObserveBackgroundStartAsync(StartAsync());
    }

    private async Task ObserveBackgroundStartAsync(Task startup)
    {
        try
        {
            await startup.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_startupCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogError(
                ex,
                "The agent host endpoint failed to start; the live MCP endpoint is unavailable.");
        }
    }

    // The installed server only watches the registry, so a package that adds or removes tools in
    // this editor is announced to its clients by republishing the registration.
    private void OnExtensionToolsChanged(object? sender, EventArgs e)
    {
        lock (_lifecycleLock)
        {
            _toolsVersion++;
            try { _instanceRegistration?.UpdateTools(_toolsVersion); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                s_logger.LogWarning(ex, "Could not announce the changed MCP tools for discovery.");
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stop;
        lock (_lifecycleLock)
        {
            _stopRequested = true;
            _endpointUri = null;
            _instanceRegistration?.Dispose();
            _instanceRegistration = null;
            WebApplication? application = _application;
            _application = null;
            stop = _stopTask ??= StopCoreAsync(application);
        }

        _extensionTools.ToolsChanged -= OnExtensionToolsChanged;
        _extensionTools.Dispose();
        try
        {
            _startupCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return cancellationToken.CanBeCanceled
            ? stop.WaitAsync(cancellationToken)
            : stop;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _startupCancellation.Dispose();
    }

    private async Task StopCoreAsync(WebApplication? app)
    {
        Task? startup;
        lock (_lifecycleLock)
            startup = _startupTask;

        if (startup is not null)
        {
            try
            {
                await startup.WaitAsync(s_shutdownTimeout).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_startupCancellation.IsCancellationRequested)
            {
            }
            catch (TimeoutException)
            {
                s_logger.LogWarning(
                    "Timed out waiting for the agent host startup path during shutdown.");
            }
            catch (Exception ex)
            {
                // StartAsync exposes the startup failure to its caller. Shutdown still has to
                // continue and dispose any partially-created host.
                s_logger.LogWarning(ex, "The agent host startup failed before shutdown completed.");
            }
        }

        if (app is not null)
            await StopAndDisposeWithTimeoutAsync(app).ConfigureAwait(false);
    }

    private WebApplication CreateApplication(int port)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(AgentHostEndpoint).Assembly.FullName
        });

        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        if (_createBoundListenSocket is { } createBoundListenSocket)
            builder.Services.Configure<SocketTransportOptions>(options => options.CreateBoundListenSocket = createBoundListenSocket);

        builder.Services
            .AddSingleton(_editorService.AppServices.GetRequiredService<LibraryService>())
            .AddSingleton(_editorService.AppServices.GetRequiredService<ObjectTemplateService>())
            .AddSingleton<Beutl.AgentToolkit.Schema.SchemaGenerator>()
            .AddSingleton(_projectService.Fonts)
            .AddSingleton<Beutl.AgentToolkit.Sessions.IOpenProjectFonts>(new OpenProjectFonts(_projectService))
            .AddSingleton(_editorService.AppServices.GetRequiredService<DecoderRegistry>())
            .AddSingleton(_editorService.AppServices.GetRequiredService<GlobalConfiguration>())
            .AddSingleton(_projectService)
            .AddSingleton(_editorService)
            .AddSingleton(InstanceRouter)
            .AddSingleton(_editFollower)
            .AddSingleton<IExtensionCapabilitySource>(_extensionTools)
            .AddSingleton<EditorProjectSessionGateway>()
            .AddSingleton<IProjectSessionGateway>(services => services.GetRequiredService<EditorProjectSessionGateway>())
            .AddSingleton(new ProjectTemplateLocation(BeutlEnvironment.GetHomeDirectoryPath()))
            .AddSingleton<CompositionPlanStore>()
            .AddSingleton(_ => FeedbackClient.CreateDefault(traceId: _feedbackTraceId))
            .AddScoped<AgentSessionManager>()
            .AddScoped(services => new AgentOutputHost(_editorService, services.GetRequiredService<AgentSessionManager>()))
            .AddScoped<IOutputOperationLeaseProvider>(services => services.GetRequiredService<AgentOutputHost>())
            .AddScoped<IExportObserver>(services => services.GetRequiredService<AgentOutputHost>())
            .AddSingleton<IExtensionEncoders>(new EditorExtensionEncoders(_editorService.ExtensionProvider))
            .AddSingleton<IExportPresets>(new EditorExportPresets(Presets))
            .AddSingleton<IExportComputers>(services => new AgentExportComputers(
                _editorService, services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping))
            .AddAgentToolkitRendering()
            .AddSingleton<ProxyTools.JobHistory>()
            .AddSingleton<Beutl.AgentToolkit.Browser.IBrowserDriver>(new EditorBrowserDriver(_editorService));
        if (Encoders is { } encoders)
            builder.Services.AddSingleton(encoders);
        // The one of the Transcript tab, so that both have the same text.
        if (_editorService.AppServices.GetService<Speech.TranscriptionService>() is { } transcription)
            builder.Services.AddSingleton(transcription);

        JsonSerializerOptions toolSerializerOptions = ToolResultExtensions.CreateToolSerializerOptions();
        builder.Services
            .AddMcpServer()
            .WithHttpTransport(options =>
            {
                options.Stateless = true;
                options.ConfigureSessionOptions = (_, serverOptions, _) =>
                {
                    _extensionTools.AddTo(serverOptions);
                    return Task.CompletedTask;
                };
            })
            .WithRequestFilters(filters =>
            {
                // Fill in the name the MCP client gave at initialization, which the raw identity
                // headers may lack, before any tool runs or forwards to another instance.
                filters.AddCallToolFilter(next => async (context, cancellationToken) =>
                {
                    // The name comes from the peer, so it gets the same header hygiene as the raw
                    // identity headers before it becomes part of a history origin.
                    string? clientName = AgentHostPeerClient.SanitizeHeaderValue(context.Server.ClientInfo?.Name);
                    if (clientName is not null
                        && HistoryOriginScope.Current is { Kind: HistoryOriginKind.ExternalMcp, ClientName: null } origin)
                    {
                        using (HistoryOriginScope.Enter(
                                   HistoryOrigin.ForExternalMcp(origin.ClientId, clientName)))
                        {
                            return await next(context, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    return await next(context, cancellationToken).ConfigureAwait(false);
                });
                AgentHostInstanceRouter.AddFilters(filters);
                AgentEditFollower.AddFilters(filters);
                AgentHostSceneRouter.AddFilters(filters);
                filters.AddCallToolFilter(next => (context, cancellationToken) =>
                    _extensionTools.TryCreateRemovedToolResult(context, out var removed)
                        ? ValueTask.FromResult(removed)
                        : next(context, cancellationToken));
                filters.AddFontRefreshFilter();
                filters.AddToolkitCallToolErrorFilter();
            })
            .WithTools<AgentHostInstanceTools>(toolSerializerOptions)
            .WithTools<AgentHostTools>(toolSerializerOptions)
            .WithTools<AgentHostViewTools>(toolSerializerOptions)
            .WithTools<AgentHostProjectTools>(toolSerializerOptions)
            .WithTools<AgentHostUiTools>(toolSerializerOptions)
            .WithTools<AgentHostExtensionTools>(toolSerializerOptions)
            .WithTools<AgentHostStoreTools>(toolSerializerOptions)
            .WithTools<ProxyTools>(toolSerializerOptions)
            .WithTools<Beutl.AgentToolkit.Browser.BrowserTools>(toolSerializerOptions)
            .WithSharedAgentToolkitTools(toolSerializerOptions)
            .WithAgentToolkitSkills();

        WebApplication app = builder.Build();
        app.Use(RequireToken);
        app.MapGet("/agent-host/identity", (string? challenge) =>
            AgentHostInstanceAuthentication.IsValidChallenge(challenge)
                ? Results.Json(InstanceRouter.CreateIdentityProof(challenge!))
                : Results.BadRequest());
        app.MapGet("/agent-host", (CancellationToken cancellationToken) => InstanceRouter.GetInfoAsync(cancellationToken));
        app.MapMcp("/mcp");
        return app;
    }

    private static async Task StopAndDisposeWithTimeoutAsync(WebApplication app)
    {
        using var cts = new CancellationTokenSource(s_shutdownTimeout);

        try
        {
            await StopAndDisposeAsync(app, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "The agent host endpoint failed to stop cleanly.");
        }
    }

    private static async Task StopAndDisposeAsync(WebApplication app, CancellationToken cancellationToken)
    {
        try
        {
            await app.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool IsPortUnavailable(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AddressInUseException)
            {
                return true;
            }

            if (current is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })
            {
                return true;
            }
        }

        return false;
    }

    // The token travels only in the standard Authorization header — never in
    // the URL, where it would leak into client configs, logs, and history.
    private async Task RequireToken(HttpContext context, RequestDelegate next)
    {
        const string scheme = "Bearer ";
        string? authorization = context.Request.Headers.Authorization;

        if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/agent-host/identity")
        {
            if (context.Request.Headers.TryGetValue(AgentHostInstanceRouter.InstanceHeader, out var expectedId)
                && !string.Equals(expectedId, InstanceId, StringComparison.Ordinal))
                context.Response.StatusCode = StatusCodes.Status409Conflict;
            else
                await next(context).ConfigureAwait(false);
            return;
        }

        if (authorization is null
            || !authorization.StartsWith(scheme, StringComparison.Ordinal)
            || !(FixedTimeTokenEquals(authorization[scheme.Length..], Token)
                 || InstanceRouter.IsForwardToken(authorization[scheme.Length..])))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (context.Request.Headers.TryGetValue(AgentHostInstanceRouter.InstanceHeader, out var instanceId)
            && !string.Equals(instanceId, InstanceId, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        if (Guid.TryParse(context.Request.Headers[AgentHostPeerClient.AgentThreadHeader].ToString(), out Guid threadId))
        {
            // The request's turn, not only its thread, so the stamp names the agent turn that made
            // the edit. Agents that send only the thread header still count as that thread's actor.
            await TurnHistory.RunRequestAsync(threadId, async () =>
            {
                using (HistoryOriginScope.Enter(
                           HistoryOrigin.ForAgentTurn(threadId, AgentTurnHistoryTracker.RequestTurn?.Id)))
                {
                    await next(context).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            return;
        }

        string? clientId = ReadOptionalHeader(context, AgentHostPeerClient.AgentClientIdHeader);
        string? clientName = ReadOptionalHeader(context, AgentHostPeerClient.AgentClientNameHeader);
        using (HistoryOriginScope.Enter(HistoryOrigin.ForExternalMcp(clientId, clientName)))
        {
            await next(context).ConfigureAwait(false);
        }
    }

    private static string? ReadOptionalHeader(HttpContext context, string name)
        => AgentHostPeerClient.SanitizeHeaderValue(context.Request.Headers[name].ToString());

    // Constant-time compare: the token drives the editing surface even on loopback.
    private static bool FixedTimeTokenEquals(string provided, string expected)
    {
        if (provided.Length != expected.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(provided),
            Encoding.UTF8.GetBytes(expected));
    }
}
