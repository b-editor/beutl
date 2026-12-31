using System.Text.Json.Serialization;
using Beutl.RuntimeComponents;

namespace Beutl.Agents;

public sealed record AgentWorkerHealth(int ProcessId, string NodeVersion, string NodeExecutablePath);

public sealed record AgentSessionOpenRequest(
    Guid ThreadId,
    AgentProviderKind Provider,
    string ExecutablePath,
    string WorkingDirectory,
    AgentPermissionMode PermissionMode,
    IReadOnlyList<McpServerSpec> McpServers,
    IReadOnlyList<string>? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyDictionary<AgentPermissionMode, string>? PermissionModes = null,
    string? Model = null,
    string? ExternalSessionId = null,
    string? ReasoningEffort = null,
    AgentSessionPoint? ForkFrom = null,
    bool PredictsNextMessage = false);

public sealed record AgentSessionInfo(string? ExternalSessionId, bool IsNewSession = false);
public enum AgentBackgroundStopResult { Unavailable, Requested, Unsupported }
public enum AgentCompactionStatus { Completed, Unsupported, Failed, Cancelled }
public sealed record AgentCompactionResult(AgentCompactionStatus Status, string? Error = null);

// A question to a model that belongs to no thread. It goes to a small model of the provider's, or to Model where there is none.
public sealed record AgentTextRequest(
    AgentProviderKind Provider,
    string ExecutablePath,
    string WorkingDirectory,
    string Instructions,
    string Prompt,
    IReadOnlyList<string>? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyDictionary<AgentPermissionMode, string>? PermissionModes = null,
    string? Model = null);

public sealed record AgentSkillInstruction(string Name, string Instructions);
public sealed record AgentConversationMessage(string Role, string Text);

public sealed record AgentTurnRequest(Guid ThreadId, Guid TurnId, string Text, AgentContextSnapshot? Context = null)
{
    public IReadOnlyList<AgentSkillInstruction>? BundledSkills { get; init; }
    public IReadOnlyList<string>? ProviderSkills { get; init; }
    public IReadOnlyList<AgentUserAttachment>? Attachments { get; init; }
    public bool? IncludeSceneContext { get; init; }
    public IReadOnlyList<AgentContextMention>? Mentions { get; init; }
    public IReadOnlyList<AgentReviewNote>? Notes { get; init; }
    public IReadOnlyList<AgentConversationMessage>? PreviousMessages { get; init; }
    // AgentKeptEdits that the agent has not been told of.
    public IReadOnlyList<string>? KeptEdits { get; init; }

    // Sends nothing, and takes what the agent does by itself (AgentBackgroundWorkChanged.WaitsForTurn). When a turn that a
    // message started has taken it meanwhile, the turn completes without an event.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsContinuation { get; init; }
}

public interface IAgentRuntimeBridge : IAsyncDisposable
{
    event Action<AgentTimelineEvent>? TimelineEventReceived;
    // The connection to the worker ended by itself, and with it every open session, which say nothing as they go. It comes
    // before any event of the worker that takes its place. Raised on any thread, so a handler must not block.
    event Action? ConnectionLost;
    Func<AgentPermissionRequest, CancellationToken, Task<AgentPermissionDecision>>? PermissionHandler { get; set; }
    Func<AgentUserQuestionRequest, CancellationToken, Task<IReadOnlyDictionary<string, string[]>>>? QuestionHandler { get; set; }

    // Whether Node.js is there. Without it, what needs the provider's CLI installs it first.
    bool HasNode { get; }
    // The installation of Node.js, which what needs it starts by itself. The event is raised on any thread.
    RuntimeComponentStatus NodeStatus { get; }
    event Action? NodeStatusChanged;
    // Completes when Node.js is there. Fails with an AgentNodeException, at once when the user did not ask for it and it has just failed,
    // or they have canceled or uninstalled it.
    Task PrepareAsync(bool isAskedFor, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentModelDescriptor>> ListModelsAsync(AgentModelListRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentComposerSuggestion>> ListComposerSuggestionsAsync(
        AgentComposerSuggestionRequest request, CancellationToken cancellationToken = default);
    // The limits of the provider's plan, or none without a plan, as with an API key.
    Task<IReadOnlyList<AgentUsageLimit>> ReadUsageLimitsAsync(AgentUsageLimitRequest request, CancellationToken cancellationToken = default);
    Task<string> GenerateTextAsync(AgentTextRequest request, CancellationToken cancellationToken = default);
    Task<AgentSessionInfo> OpenSessionAsync(AgentSessionOpenRequest request, CancellationToken cancellationToken = default);
    Task<AgentTurnSummary> RunTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default);
    Task<AgentCompactionResult> CompactContextAsync(Guid threadId, Guid turnId, CancellationToken cancellationToken = default);
    Task<bool> SteerTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default);
    Task<AgentBackgroundStopResult> StopBackgroundTaskAsync(
        Guid threadId, Guid turnId, string toolCallId, CancellationToken cancellationToken = default);
    Task CancelTurnAsync(Guid threadId, Guid turnId, CancellationToken cancellationToken = default);
    Task SetPermissionModeAsync(Guid threadId, AgentPermissionMode mode, CancellationToken cancellationToken = default);
    // OpenSessionAsync does so too, before a turn that a message starts.
    Task SetModelAsync(Guid threadId, string? model, string? reasoningEffort, CancellationToken cancellationToken = default);
    Task CloseSessionAsync(Guid threadId, CancellationToken cancellationToken = default);
}
