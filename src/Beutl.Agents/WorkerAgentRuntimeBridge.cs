using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;

namespace Beutl.Agents;

public sealed class WorkerAgentRuntimeBridge : IAgentRuntimeBridge
{
    private const string WorkerName = "Beutl.Agents.Worker";
    private static readonly TimeSpan s_shutdownTimeout = TimeSpan.FromSeconds(5);
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly RuntimeComponentInstaller? _nodeInstaller;
    private readonly NodeComponent? _node;
    private WorkerConnection? _worker;
    private Task? _disposal;

    // nodeInstaller is that of a NodeComponent. Without it the worker has to have a library of its own, as that of a build does.
    public WorkerAgentRuntimeBridge(RuntimeComponentInstaller? nodeInstaller = null, ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _nodeInstaller = nodeInstaller;
        _node = (NodeComponent?)nodeInstaller?.Component;
        nodeInstaller?.StatusChanged += OnNodeStatusChanged;
    }

    public event Action<AgentTimelineEvent>? TimelineEventReceived;
    public event Action? NodeStatusChanged;

    public bool HasNode => _node is null or { IsInstalled: true };
    public RuntimeComponentStatus NodeStatus => _nodeInstaller?.Status ?? RuntimeComponentStatus.Idle;
    public Func<
        AgentPermissionRequest,
        CancellationToken,
        Task<AgentPermissionDecision>
    >? PermissionHandler { get; set; }
    public Func<
        AgentUserQuestionRequest,
        CancellationToken,
        Task<IReadOnlyDictionary<string, string[]>>
    >? QuestionHandler { get; set; }

    // For tests: the worker's process id and its embedded Node.
    internal Task<AgentWorkerHealth> PingAsync(CancellationToken cancellationToken = default) =>
        RequestAsync<AgentWorkerHealth>("ping", null, cancellationToken);

    public async Task<IReadOnlyList<AgentModelDescriptor>> ListModelsAsync(
        AgentModelListRequest request,
        CancellationToken cancellationToken = default
    ) => await RequestAsync<AgentModelDescriptor[]>("models/list", request, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<AgentComposerSuggestion>> ListComposerSuggestionsAsync(
        AgentComposerSuggestionRequest request,
        CancellationToken cancellationToken = default
    ) =>
        await RequestAsync<AgentComposerSuggestion[]>("suggestions/list", request, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<AgentUsageLimit>> ReadUsageLimitsAsync(
        AgentUsageLimitRequest request,
        CancellationToken cancellationToken = default
    ) => await RequestAsync<AgentUsageLimit[]>("limits/read", request, cancellationToken).ConfigureAwait(false);

    public Task<string> GenerateTextAsync(AgentTextRequest request, CancellationToken cancellationToken = default) =>
        RequestAsync<string>("text/generate", request, cancellationToken);

    // For a message that the user has sent.
    public Task<AgentSessionInfo> OpenSessionAsync(
        AgentSessionOpenRequest request,
        CancellationToken cancellationToken = default
    ) => RequestAsync<AgentSessionInfo>("session/open", request, cancellationToken, isAskedFor: true);

    public Task PrepareAsync(bool isAskedFor, CancellationToken cancellationToken = default) =>
        GetRunningWorker() is null ? CreateWorkerStartInfoAsync(isAskedFor, cancellationToken) : Task.CompletedTask;

    private async Task<TResult> RequestAsync<TResult>(
        string method,
        object? request,
        CancellationToken cancellationToken,
        bool isAskedFor = false
    )
    {
        JsonElement? parameters = request is null ? null : AgentJson.ToElement(request);
        var worker = await GetWorkerAsync(isAskedFor, cancellationToken).ConfigureAwait(false);
        return AgentJson.Read<TResult>(
            await worker.Rpc.RequestAsync(method, parameters, cancellationToken).ConfigureAwait(false)
        );
    }

    public Task<AgentTurnSummary> RunTurnAsync(
        AgentTurnRequest request,
        CancellationToken cancellationToken = default
    ) =>
        RunTurnOperationAsync<AgentTurnSummary>(
            "turn/run",
            AgentJson.ToElement(request),
            request.ThreadId,
            request.TurnId,
            cancellationToken
        );

    public Task<AgentCompactionResult> CompactContextAsync(
        Guid threadId,
        Guid turnId,
        CancellationToken cancellationToken = default
    ) =>
        RunTurnOperationAsync<AgentCompactionResult>(
            "turn/compact",
            AgentJson.ToElement(new { threadId, turnId }),
            threadId,
            turnId,
            cancellationToken
        );

    private async Task<T> RunTurnOperationAsync<T>(
        string method,
        JsonElement parameters,
        Guid threadId,
        Guid turnId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var worker = GetRunningWorker()
            ?? throw new AgentWorkerDisconnectedException("Open the agent session before starting a turn.");
        var running = worker.Rpc.RequestAsync(method, parameters, CancellationToken.None);
        try
        {
            return AgentJson.Read<T>(await running.WaitAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            using var timeout = new CancellationTokenSource(s_shutdownTimeout);
            try
            {
                await worker
                    .Rpc.RequestAsync("turn/cancel", AgentJson.ToElement(new { threadId, turnId }), timeout.Token)
                    .ConfigureAwait(false);
                await running.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is AgentRpcException or IOException or OperationCanceledException)
            {
                if (timeout.IsCancellationRequested)
                    worker.Terminate();
                _logger.LogDebug(ex, "Agent turn stopped while waiting for cancellation.");
            }
            throw;
        }
    }

    public async Task<bool> SteerTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetRunningWorker() is not { } worker)
            return false;
        var result = await worker
            .Rpc.RequestAsync("turn/steer", AgentJson.ToElement(request), cancellationToken)
            .ConfigureAwait(false);
        return result.GetProperty("steered").GetBoolean();
    }

    public Task CancelTurnAsync(Guid threadId, Guid turnId, CancellationToken cancellationToken = default) =>
        RequestIfRunningAsync("turn/cancel", new { threadId, turnId }, cancellationToken);

    public async Task<AgentBackgroundStopResult> StopBackgroundTaskAsync(
        Guid threadId,
        Guid turnId,
        string toolCallId,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetRunningWorker() is not { } worker)
            return AgentBackgroundStopResult.Unavailable;
        var result = await worker
            .Rpc.RequestAsync(
                "turn/stopTask",
                AgentJson.ToElement(
                    new
                    {
                        threadId,
                        turnId,
                        toolCallId,
                    }
                ),
                cancellationToken
            )
            .ConfigureAwait(false);
        return AgentJson.Read<AgentBackgroundStopResult>(result);
    }

    public Task SetPermissionModeAsync(
        Guid threadId,
        AgentPermissionMode mode,
        CancellationToken cancellationToken = default
    ) => RequestIfRunningAsync("session/setMode", new { threadId, mode }, cancellationToken);

    public Task SetModelAsync(
        Guid threadId,
        string? model,
        string? reasoningEffort,
        CancellationToken cancellationToken = default
    ) =>
        RequestIfRunningAsync(
            "session/setModel",
            new
            {
                threadId,
                model,
                reasoningEffort,
            },
            cancellationToken
        );

    public Task CloseSessionAsync(Guid threadId, CancellationToken cancellationToken = default) =>
        RequestIfRunningAsync("session/close", new { threadId }, cancellationToken);

    private async Task RequestIfRunningAsync<T>(string method, T request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetRunningWorker() is { } worker)
            await worker
                .Rpc.RequestAsync(method, AgentJson.ToElement(request), cancellationToken)
                .ConfigureAwait(false);
    }

    private WorkerConnection? GetRunningWorker()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            return _worker is { Rpc.IsConnected: true } ? _worker : null;
        }
    }

    private async Task<WorkerConnection> GetWorkerAsync(bool isAskedFor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return GetRunningWorker()
            ?? StartWorker(await CreateWorkerStartInfoAsync(isAskedFor, cancellationToken).ConfigureAwait(false));
    }

    // Installs Node.js first when the worker needs it.
    private async Task<ProcessStartInfo> CreateWorkerStartInfoAsync(
        bool isAskedFor,
        CancellationToken cancellationToken
    )
    {
        var start = CreateStartInfo(AppContext.BaseDirectory);
        if (_nodeInstaller is { } installer)
        {
            var result = isAskedFor
                ? await installer.InstallAsync(reinstall: false, cancellationToken).ConfigureAwait(false)
                : await installer.EnsureInstalledAsync(cancellationToken).ConfigureAwait(false);
            if (result.Failure is { } failure)
                throw new AgentNodeException(failure.Message);
        }
        if (_node?.UseLibrary() is { } library)
        {
            start.ArgumentList.Add(NodeComponent.WorkerOption);
            start.ArgumentList.Add(library);
        }
        return start;
    }

    private WorkerConnection StartWorker(ProcessStartInfo start)
    {
        lock (_gate)
        {
            if (GetRunningWorker() is { } existing)
                return existing;

            var process = Process.Start(start)
                ?? throw new InvalidOperationException("Could not start the agent worker.");
            SafeFileHandle? job = null;
            try
            {
                if (OperatingSystem.IsWindows())
                    job = AgentWorkerProcess.CreateJob(process);

                var rpc = new AgentJsonRpc(
                    process.StandardOutput,
                    process.StandardInput,
                    HandleRequestAsync,
                    OnNotification
                );
                var worker = new WorkerConnection(process, job, rpc);
                rpc.Start();
                worker.Completion = ObserveAsync(worker);
                _worker = worker;
                return worker;
            }
            catch
            {
                job?.Dispose();
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // It already exited.
                }
                finally
                {
                    process.Dispose();
                }
                throw;
            }
        }
    }

    private static string ExecutableName => OperatingSystem.IsWindows() ? WorkerName + ".exe" : WorkerName;

    // Beside Beutl once it is published, and in a folder of its own in a build.
    internal static string FindWorkerDirectory(string applicationDirectory)
    {
        string location = Path.GetFullPath(applicationDirectory);
        string nested = Path.Combine(location, WorkerName);
        return
            File.Exists(Path.Combine(nested, ExecutableName)) || File.Exists(Path.Combine(nested, WorkerName + ".dll"))
            ? nested
            : location;
    }

    internal static ProcessStartInfo CreateStartInfo(string applicationDirectory)
    {
        string location = FindWorkerDirectory(applicationDirectory);
        string executable = Path.Combine(location, ExecutableName);
        string dll = Path.Combine(location, WorkerName + ".dll");

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var start = new ProcessStartInfo
        {
            WorkingDirectory = location,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = encoding,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (File.Exists(executable))
        {
            start.FileName = executable;
        }
        else if (File.Exists(dll))
        {
            start.FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            start.ArgumentList.Add(dll);
        }
        else
        {
            throw new FileNotFoundException($"Could not find {WorkerName} beside Beutl.", executable);
        }
        return start;
    }

    private async Task<JsonElement?> HandleRequestAsync(
        string method,
        JsonElement? parameters,
        CancellationToken cancellationToken
    )
    {
        // Host callbacks may synchronously dispatch to UI code. Keep the RPC reader free.
        await Task.Yield();
        switch (method)
        {
            case "agent/permission":
                var request = AgentJson.Read<AgentPermissionRequest>(parameters);
                var decision = PermissionHandler is { } permission
                    ? await permission(request, cancellationToken).ConfigureAwait(false)
                    : AgentPermissionDecision.RejectOnce;
                return AgentJson.ToElement(decision);
            case "agent/question":
                var question = AgentJson.Read<AgentUserQuestionRequest>(parameters);
                var answers = QuestionHandler is { } ask
                    ? await ask(question, cancellationToken).ConfigureAwait(false)
                    : new Dictionary<string, string[]>();
                return AgentJson.ToElement(answers);
            default:
                throw new AgentRpcException(-32601, $"Unknown host method {method}.");
        }
    }

    internal void OnNotification(string method, JsonElement? parameters)
    {
        if (method != "agent/event")
            return;

        AgentTimelineEvent entry;
        try
        {
            entry = AgentJson.Read<AgentTimelineEvent>(parameters);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Every thread shares this connection, so one event from a newer provider must not end it.
            _logger.LogWarning(
                ex,
                "Skipped an agent event of type {EventType} that could not be read.",
                EventType(parameters)
            );
            return;
        }

        try
        {
            TimelineEventReceived?.Invoke(entry);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An agent timeline consumer failed.");
        }
    }

    // Only a string type is a protocol name; anything else could carry provider content into the log.
    private static string? EventType(JsonElement? parameters) =>
        parameters is { ValueKind: JsonValueKind.Object } value
        && value.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;

    private async Task ObserveAsync(WorkerConnection worker)
    {
        // Capture stderr immediately so the worker can always write diagnostics.
        Task stderr = ReadErrorsAsync(worker.Process.StandardError);
        await worker.Rpc.Completion.ConfigureAwait(false);
        if (worker.ExpectedExit)
        {
            try
            {
                using var timeout = new CancellationTokenSource(s_shutdownTimeout);
                await worker.Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                _logger.LogDebug("Agent worker exited with code {ExitCode}.", worker.Process.ExitCode);
            }
            catch (OperationCanceledException)
            {
                // Terminate below if the worker could not exit on its own.
            }
        }
        worker.Terminate();
        await stderr.ConfigureAwait(false);
        worker.Process.Dispose();

        lock (_gate)
        {
            if (ReferenceEquals(_worker, worker))
                _worker = null;
        }
    }

    private async Task ReadErrorsAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                _logger.LogDebug("Agent worker: {Line}", line);
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "The agent worker diagnostic stream closed.");
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_worker is { } worker)
                worker.ExpectedExit = true;
            return new ValueTask(_disposal ??= ShutdownAsync(_worker));
        }
    }

    private void OnNodeStatusChanged(RuntimeComponentStatus status) => NodeStatusChanged?.Invoke();

    private async Task ShutdownAsync(WorkerConnection? worker)
    {
        _nodeInstaller?.StatusChanged -= OnNodeStatusChanged;
        if (worker == null)
            return;
        using var timeout = new CancellationTokenSource(s_shutdownTimeout);
        try
        {
            await worker.Rpc.RequestAsync("shutdown", null, timeout.Token).ConfigureAwait(false);
            worker.Process.StandardInput.Close();
        }
        catch (Exception ex)
            when (ex is AgentRpcException or IOException or InvalidOperationException or OperationCanceledException)
        {
            _logger.LogDebug(ex, "The agent worker did not acknowledge shutdown.");
            worker.Terminate();
        }
        await worker.Completion.ConfigureAwait(false);
    }

    private sealed class WorkerConnection(Process process, SafeFileHandle? job, AgentJsonRpc rpc)
    {
        private readonly int _processId = process.Id;
        private int _terminated;
        public Process Process { get; } = process;
        public AgentJsonRpc Rpc { get; } = rpc;
        public Task Completion { get; set; } = Task.CompletedTask;
        public volatile bool ExpectedExit;

        public void Terminate()
        {
            if (Interlocked.Exchange(ref _terminated, 1) != 0)
                return;

            job?.Dispose();
            AgentWorkerProcess.KillUnixGroup(_processId);
            AgentWorkerProcess.TryKillProcessTree(Process);
        }
    }
}
