using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.Agents;

public sealed record AgentTurnCallbacks(
    Action<AgentTimelineEvent> Timeline,
    Func<AgentPermissionRequest, CancellationToken, Task<AgentPermissionDecision>> Permission,
    Func<AgentUserQuestionRequest, CancellationToken, Task<IReadOnlyDictionary<string, string[]>>> Question
)
{
    // Told when another party, such as a phone, answered a permission request first (RespondToPermission), just before
    // the token given to Permission is cancelled, so the prompt can show that answer. Called on the answering thread.
    public Action<AgentPermissionRequest, AgentPermissionDecision>? PermissionAnsweredElsewhere { get; init; }

    // Told when another party answered a question first (AnswerQuestion), as PermissionAnsweredElsewhere.
    public Action<
        AgentUserQuestionRequest,
        IReadOnlyDictionary<string, string[]>
    >? QuestionAnsweredElsewhere { get; init; }
}

public sealed partial class AgentRuntimeManager : IAsyncDisposable
{
    // Each open session keeps a provider process, so only the most recently used idle ones stay open.
    private const int MaxIdleProviderSessions = 3;
    private readonly IAgentRuntimeBridge _bridge;
    private readonly AgentThreadStore _store;
    private readonly AgentModelStore _models;
    private readonly AgentBinaryLocator _locator;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<TimelineWork> _timeline = Channel.CreateUnbounded<TimelineWork>(
        new UnboundedChannelOptions { SingleReader = true }
    );
    private readonly Task _timelineReader;
    private readonly object _gate = new();
    private Task? _disposal;
    private long _lastUsedSequence;
    private int _activeTrims;
    private TaskCompletionSource? _trimsDrained;

    public AgentRuntimeManager(
        IAgentRuntimeBridge? bridge = null,
        AgentThreadStore? store = null,
        AgentBinaryLocator? locator = null,
        ILogger? logger = null
    )
    {
        _bridge = bridge ?? new WorkerAgentRuntimeBridge(logger: logger);
        _store = store ?? new AgentThreadStore();
        _models = new AgentModelStore(_store.BeutlHome);
        _locator = locator ?? new AgentBinaryLocator();
        _logger = logger ?? NullLogger.Instance;
        _bridge.TimelineEventReceived += EnqueueEvent;
        _bridge.PermissionHandler = DecidePermissionAsync;
        _bridge.QuestionHandler = AnswerQuestionAsync;
        _timelineReader = ReadTimelineAsync();
    }

    public event Action<AgentComposerSuggestionsChanged>? ComposerSuggestionsChanged;

    // An event that belongs to no running turn: what a command in the background came to after its turn had ended, an
    // AgentBackgroundWorkChanged or an AgentNextMessagePredicted. The first argument is the project path. Raised in order with
    // the callbacks of the thread's turns, on the runtime's timeline thread, so a handler must not block.
    public event Action<string, AgentTimelineEvent>? BackgroundEventReceived;

    // The packages leave out Node.js, which runs the adapters of the agents, so it is installed when the first one is asked
    // for something. The event is raised on any thread.
    public event Action? NodeStatusChanged
    {
        add => _bridge.NodeStatusChanged += value;
        remove => _bridge.NodeStatusChanged -= value;
    }

    public RuntimeComponentStatus NodeStatus => _bridge.NodeStatus;

    // Completes when the installation, if there has to be one, has ended. Fails with an AgentNodeException.
    public Task PrepareAsync(bool isAskedFor, CancellationToken cancellationToken = default) =>
        _bridge.PrepareAsync(isAskedFor, cancellationToken);

    // What goes on in the background of a thread, or null when nothing does.
    public AgentBackgroundWorkChanged? GetBackgroundWork(Guid threadId) =>
        _sessions.TryGetValue(threadId, out var session) && session.BackgroundWork is { HasWork: true } work
            ? work
            : null;

    // Whether agents that can are to tell what the user may write next (GetPredictedMessage). It takes a little of the user's plan
    // after each turn. A session begins or stops doing so with its next turn.
    public bool PredictsNextMessages { get; set; }

    // What the agent expects the user to write next, since the thread's last turn has ended. Null when it has not told.
    public string? GetPredictedMessage(Guid threadId) =>
        _sessions.TryGetValue(threadId, out var session) ? session.PredictedMessage : null;

    public Task<AgentProviderProbeResult> ProbeProviderAsync(
        AgentProviderDescriptor provider,
        CancellationToken cancellationToken = default
    ) => _locator.ProbeAsync(provider, cancellationToken);

    public void RefreshSearchPath() => _locator.RefreshSearchPath();

    public async Task<bool?> CheckProviderAuthenticationAsync(
        AgentProviderDescriptor provider,
        CancellationToken cancellationToken = default
    )
    {
        var probe = await ProbeProviderAsync(provider, cancellationToken).ConfigureAwait(false);
        return await _locator.CheckAuthenticationAsync(probe, cancellationToken).ConfigureAwait(false);
    }

    // The provider's models as it last reported them, or the built-in ones before that. Its CLI is not started.
    public async Task<IReadOnlyList<AgentModelDescriptor>> GetKnownModelsAsync(
        AgentProviderDescriptor provider,
        CancellationToken cancellationToken = default
    ) =>
        await _models.LoadAsync(provider, cancellationToken).ConfigureAwait(false) is { Count: > 0 } models
            ? models
            : AgentModelCatalog.GetFallback(provider);

    // The models that the provider's CLI lists now, which are stored. Null when the CLI is missing or did not answer.
    public async Task<IReadOnlyList<AgentModelDescriptor>?> ListModelsAsync(
        string projectPath,
        AgentProviderDescriptor provider,
        Guid? threadId = null,
        CancellationToken cancellationToken = default
    )
    {
        var models = await DiscoverAsync(
                provider,
                (executable, environment, ct) =>
                    _bridge.ListModelsAsync(
                        new AgentModelListRequest(
                            provider.Id,
                            provider.Kind,
                            executable,
                            GetWorkingDirectory(projectPath),
                            provider.Arguments,
                            environment,
                            threadId
                        ),
                        ct
                    ),
                "Could not discover models for agent provider {ProviderId}.",
                cancellationToken
            )
            .ConfigureAwait(false);
        if (models is null)
            return null;

        // An empty answer is kept too: the provider lists no models any more.
        await _models.SaveAsync(provider, models).ConfigureAwait(false);
        return models.Count > 0 ? models : AgentModelCatalog.GetFallback(provider);
    }

    public async Task<IReadOnlyList<AgentComposerSuggestion>> ListComposerSuggestionsAsync(
        string projectPath,
        AgentProviderDescriptor provider,
        Guid? threadId = null,
        CancellationToken cancellationToken = default
    ) =>
        await DiscoverAsync(
                provider,
                (executable, environment, ct) =>
                    _bridge.ListComposerSuggestionsAsync(
                        new AgentComposerSuggestionRequest(
                            provider.Kind,
                            executable,
                            GetWorkingDirectory(projectPath),
                            provider.Arguments,
                            environment,
                            threadId
                        ),
                        ct
                    ),
                "Could not discover commands and skills for agent provider {ProviderId}.",
                cancellationToken
            )
            .ConfigureAwait(false)
        ?? [];

    // Asks the provider's CLI without starting a turn. Null when the CLI is missing or did not answer.
    private async Task<IReadOnlyList<T>?> DiscoverAsync<T>(
        AgentProviderDescriptor provider,
        Func<string, IReadOnlyDictionary<string, string>, CancellationToken, Task<IReadOnlyList<T>>> query,
        string failure,
        CancellationToken cancellationToken
    )
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            var probe = await ProbeProviderAsync(provider, linked.Token).ConfigureAwait(false);
            if (probe.ExecutablePath is { } executable)
                return await query(executable, GetEnvironment(probe), linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!linked.IsCancellationRequested)
        {
            _logger.LogDebug(ex, failure, provider.Id);
        }
        linked.Token.ThrowIfCancellationRequested();
        return null;
    }

    public static string GetWorkingDirectory(string projectPath)
    {
        string path = Path.GetFullPath(projectPath);
        return Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;
    }

    private static IReadOnlyDictionary<string, string> GetEnvironment(AgentProviderProbeResult probe)
    {
        var environment = new Dictionary<string, string>(
            probe.Provider.Environment ?? new Dictionary<string, string>(),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        if (probe.SearchPath is { } path)
            environment.TryAdd("PATH", path);
        return environment;
    }

    private Session GetSession(string path, Guid threadId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            return _sessions.GetOrAdd(threadId, _ => new Session(path));
        }
    }

    internal static bool IsSamePath(string path, string other) =>
        string.Equals(
            path,
            other,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
        );

    private async Task<T> RunWithSessionGateAsync<T>(
        string projectPath,
        Guid threadId,
        bool failIfBusy,
        Func<Session, CancellationTokenSource, Task<T>> action,
        CancellationToken cancellationToken,
        bool cancelActive = false
    )
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        var session = GetSession(path, threadId);
        bool otherPath = !IsSamePath(session.ProjectPath, path);
        if (cancelActive && !otherPath)
            await CancelTurnAsync(threadId, linked.Token).ConfigureAwait(false);
        if (failIfBusy || otherPath)
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                Task? closingIdle = null;
                lock (session.Sync)
                {
                    // An automatic close takes the gate and marks ClosingIdle under this lock, so a caller can tell
                    // an idle close from a running turn. A turn arriving during the close waits for it to finish and
                    // then races for the gate; the others immediately see the thread as busy.
                    if (!otherPath && session.ClosingIdle is { } closing)
                    {
                        closingIdle = closing.Task;
                    }
                    else if (session.ClosingIdle is null && session.Gate.Wait(0))
                    {
                        // The gate is held until the finally block below.
                        break;
                    }
                    else
                    {
                        throw new InvalidOperationException("This agent thread is already busy.");
                    }
                }

                await closingIdle.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        else
        {
            await session.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
        }

        try
        {
            // Threads follow the project's Id, so an idle session moves to another path; its provider works in the old folder.
            if (!IsSamePath(session.ProjectPath, path))
            {
                await CloseIdleSessionAsync(session, threadId, linked.Token).ConfigureAwait(false);
                session.ProjectPath = path;
            }
            return await action(session, linked).ConfigureAwait(false);
        }
        finally
        {
            var finished = session.Active;
            session.Active = null;
            if (session.ProviderOpen)
                Volatile.Write(ref session.LastUsed, Interlocked.Increment(ref _lastUsedSequence));
            session.Gate.Release();
            finished?.Completed.TrySetResult();
            if (finished is not null)
            {
                RaiseThreadActivityChanged(session.ProjectPath, threadId);
                await TrimIdleSessionsAsync(threadId).ConfigureAwait(false);
            }
        }
    }

    private Task<T> RunWithSessionGateAsync<T>(
        string projectPath,
        Guid threadId,
        bool failIfBusy,
        Func<Session, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken,
        bool cancelActive = false
    ) =>
        RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy,
            (session, linked) => action(session, linked.Token),
            cancellationToken,
            cancelActive
        );

    private async Task<AgentThreadMetadata> GetThreadForProviderAsync(
        string projectPath,
        Guid threadId,
        AgentProviderDescriptor provider,
        CancellationToken cancellationToken
    )
    {
        var thread = await _store.GetAsync(projectPath, threadId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Agent thread {threadId} does not exist.");
        if (thread.ProviderId != provider.Id)
            throw new ArgumentException("The provider must match the agent thread.", nameof(provider));
        return thread;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        foreach (var session in _sessions.Values)
        {
            await session.Gate.WaitAsync().ConfigureAwait(false);
            session.Gate.Release();
        }
        await WaitForTrimsAsync().ConfigureAwait(false);

        try
        {
            await _bridge.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _bridge.TimelineEventReceived -= EnqueueEvent;
            _bridge.PermissionHandler = null;
            _bridge.QuestionHandler = null;
            _timeline.Writer.TryComplete();
            await _timelineReader.ConfigureAwait(false);
            _lifetime.Dispose();
        }
    }

    private bool TryBeginTrim(out CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_disposal != null || _lifetime.IsCancellationRequested)
            {
                cancellationToken = default;
                return false;
            }
            _activeTrims++;
            cancellationToken = _lifetime.Token;
            return true;
        }
    }

    private void EndTrim()
    {
        lock (_gate)
        {
            if (--_activeTrims != 0)
                return;
            var drained = _trimsDrained;
            _trimsDrained = null;
            drained?.TrySetResult();
        }
    }

    private Task WaitForTrimsAsync()
    {
        lock (_gate)
        {
            if (_activeTrims == 0)
                return Task.CompletedTask;
            return (
                _trimsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            ).Task;
        }
    }

    private sealed class Session(string projectPath)
    {
        public readonly object Sync = new();
        public volatile string ProjectPath = projectPath;
        public SemaphoreSlim Gate { get; } = new(1);
        public ConcurrentDictionary<
            (string? Server, string Tool, string? Description),
            AgentPermissionDecision
        > RememberedDecisions { get; } = new();
        public volatile ActiveTurn? Active;
        public volatile bool ProviderOpen;

        // The provider that the session was last opened with.
        public volatile string? ProviderId;
        public volatile AgentBackgroundWorkChanged? BackgroundWork;

        // What the project's instructions were as it was last opened (AgentProjectInstructions.GetVersion).
        public volatile string? InstructionsVersion;

        // Whether it was last opened to tell what the user may write next, and what it told.
        public volatile bool PredictsNextMessage;
        public volatile string? PredictedMessage;
        public long LastUsed;

        // The completion source of the automatic idle close that holds Gate now; null when no close does.
        public TaskCompletionSource? ClosingIdle;
    }

    private sealed class ActiveTurn(
        Guid id,
        AgentPermissionMode mode,
        CancellationTokenSource cancellation,
        AgentTurnCallbacks callbacks,
        string? model
    )
    {
        public Guid Id { get; } = id;
        public AgentPermissionMode Mode { get; } = mode;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public CancellationToken Token { get; } = cancellation.Token;
        public AgentTurnCallbacks Callbacks { get; } = callbacks;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long StartTimestamp { get; } = Stopwatch.GetTimestamp();

        // Permission requests and questions that wait for the user's answer now.
        public int WaitingForUser;
        public long? InputTokens { get; set; }
        public long? OutputTokens { get; set; }
        public long? CachedInputTokens { get; set; }
        public AgentContextUsage? ContextUsage { get; set; }
        public ConcurrentDictionary<string, byte> PresentedPermissions { get; } = new(StringComparer.Ordinal);

        // Permission requests and questions waiting for an answer, by request ID.
        public ConcurrentDictionary<string, PendingAnswer> PendingAnswers { get; } = new(StringComparer.Ordinal);
        public ConcurrentQueue<AgentTurnRequest> AcceptedSteers { get; } = new();
        public string? Model { get; set; } = model;
        public bool TerminalEventReceived { get; set; }
        public bool HasAssistantActivity { get; set; }
        public bool TurnStartedRecorded { get; set; }
        public bool UserMessageRecorded { get; set; }
        public bool SkipNextUserMessage { get; set; }
        public bool SuppressMissingSessionFailure { get; set; }
        public string? SuppressedMissingSessionError { get; set; }
        public Exception? PersistenceError { get; set; }

        // A failure saying the provider lost the session before the turn did anything, so the turn can start again in a new one.
        public bool CanRecoverMissingSession(string? error) =>
            SuppressMissingSessionFailure
            && !HasAssistantActivity
            && AgentDiagnosticClassifier.IsMissingProviderSession(error);
    }

    // Entry is an event to store and publish; Action runs in its place, in order with the events.
    private sealed record TimelineWork(
        AgentTimelineEvent? Entry,
        TaskCompletionSource? Completion,
        long ReceivedTimestamp = 0,
        Func<Task>? Action = null
    );
}
