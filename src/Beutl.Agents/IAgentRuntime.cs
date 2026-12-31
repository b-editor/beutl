using Beutl.RuntimeComponents;

namespace Beutl.Agents;

// Whoever runs the agents of the projects that an Agent tab shows: this computer (AgentRuntimeManager), or another one that has the
// project. What only this computer can do is not there for the projects of others, and says so.
public interface IAgentRuntime
{
    event Action<AgentComposerSuggestionsChanged>? ComposerSuggestionsChanged { add { } remove { } }

    // An event that belongs to no running turn. The first argument is the project path.
    event Action<string, AgentTimelineEvent>? BackgroundEventReceived;

    event Action? NodeStatusChanged { add { } remove { } }

    event Action<string>? UsageLimitsChanged { add { } remove { } }

    // What GetAuthState says for a provider has changed.
    event Action<string>? AuthStatusChanged { add { } remove { } }

    event Action<string, AgentThreadMetadata>? ThreadNamed;

    // A turn runs that nobody here has asked for, as when somebody writes to the thread on the computer that has it. The arguments are
    // the project path, the thread and the turn, which a continuation with its ID goes along with (AgentTurnRequest.IsContinuation).
    event Action<string, Guid, Guid>? TurnStartedElsewhere { add { } remove { } }

    // ---- threads

    Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string projectPath, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentThreadSearchHit>> SearchThreadsAsync(
        string projectPath, string query, bool includeArchived, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentTimelineEvent>> LoadTimelineAsync(string projectPath, Guid threadId, CancellationToken cancellationToken = default);

    Task<AgentThreadMetadata> CreateThreadAsync(
        string projectPath, AgentProviderDescriptor provider, string title, AgentPermissionMode mode = AgentPermissionMode.Auto, string? model = null,
        CancellationToken cancellationToken = default, string? reasoningEffort = null, bool hasPlaceholderTitle = false, bool hasAutomaticTitle = false);

    Task<AgentThreadMetadata> SetPinnedAsync(string projectPath, Guid threadId, bool pinned, CancellationToken cancellationToken = default);

    Task<AgentThreadMetadata> SetArchivedAsync(string projectPath, Guid threadId, bool archived, CancellationToken cancellationToken = default);

    Task<AgentThreadMetadata> MarkReadAsync(
        string projectPath, Guid threadId, CancellationToken cancellationToken = default, DateTimeOffset? observedThrough = null);

    Task<AgentThreadMetadata> RenameThreadAsync(
        string projectPath, Guid threadId, string title, CancellationToken cancellationToken = default, bool isAutomatic = false);

    Task<AgentThreadMetadata> RegenerateTitleAsync(
        string projectPath, Guid threadId, AgentProviderDescriptor provider, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    Task<(AgentThreadMetadata Thread, AgentThreadModelChanged? Change)> SetModelAsync(
        string projectPath, Guid threadId, string? model, string? effort, CancellationToken cancellationToken = default);

    Task<(AgentThreadMetadata Thread, AgentTimelineEvent? Change)> SetProviderAsync(
        string projectPath, Guid threadId, string providerId, string? model, string? effort, CancellationToken cancellationToken = default);

    Task<AgentThreadMetadata> SetPermissionModeAsync(
        string projectPath, Guid threadId, AgentPermissionMode mode, CancellationToken cancellationToken = default);

    Task<bool> DeleteThreadAsync(string projectPath, Guid threadId, CancellationToken cancellationToken = default);

    Task<(AgentThreadMetadata Thread, AgentContextCleared Marker)> ClearContextAsync(
        string projectPath, Guid threadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    Task<AgentThreadMetadata> ForkThreadAsync(
        string projectPath, Guid threadId, Guid? turnId, string title, bool includeTurn = true, CancellationToken cancellationToken = default,
        IReadOnlyList<string>? keptEdits = null) => throw new NotSupportedException();

    Task<(AgentThreadMetadata Thread, IReadOnlyList<AgentTimelineEvent> Timeline)> RewindTurnAsync(
        string projectPath, Guid threadId, Guid turnId, CancellationToken cancellationToken = default, IReadOnlyList<string>? keptEdits = null)
        => throw new NotSupportedException();

    Task RecordUiSurfaceStateAsync(string projectPath, AgentUiSurfaceStateChanged entry, CancellationToken cancellationToken = default);

    Task RecordNoticeAsync(string projectPath, AgentErrorNotice notice, CancellationToken cancellationToken = default) => Task.CompletedTask;

    // ---- turns

    IReadOnlyList<AgentThreadActivity> GetActiveThreads();

    Task CancelTurnAsync(Guid threadId, CancellationToken cancellationToken = default);

    Task CloseSessionAsync(string projectPath, Guid threadId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task CloseSessionsAsync(string projectPath, CancellationToken cancellationToken = default) => Task.CompletedTask;

    // The answers of somebody who has not been asked here, such as a phone.
    AgentAnswerResult RespondToPermission(Guid threadId, string requestId, AgentPermissionDecision decision) => throw new NotSupportedException();

    AgentAnswerResult AnswerQuestion(Guid threadId, string requestId, IReadOnlyDictionary<string, string[]> answers) => throw new NotSupportedException();

    // What goes on in the background of a thread, or null when nothing does.
    AgentBackgroundWorkChanged? GetBackgroundWork(Guid threadId);

    Task<AgentBackgroundStopResult> StopBackgroundTaskAsync(
        Guid threadId, Guid turnId, string toolCallId, CancellationToken cancellationToken = default) => Task.FromResult(AgentBackgroundStopResult.Unsupported);

    // What the agent expects the user to write next. Null when it has not told.
    string? GetPredictedMessage(Guid threadId) => null;

    // ---- the agents

    RuntimeComponentStatus NodeStatus { get; }

    Task PrepareAsync(bool isAskedFor, CancellationToken cancellationToken = default) => Task.CompletedTask;

    void RefreshSearchPath() { }

    Task<AgentProviderProbeResult> ProbeProviderAsync(AgentProviderDescriptor provider, CancellationToken cancellationToken = default);

    Task<bool?> CheckProviderAuthenticationAsync(AgentProviderDescriptor provider, CancellationToken cancellationToken = default) => Task.FromResult<bool?>(null);

    Task<IReadOnlyList<AgentModelDescriptor>> GetKnownModelsAsync(AgentProviderDescriptor provider, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentModelDescriptor>?> ListModelsAsync(
        string projectPath, AgentProviderDescriptor provider, Guid? threadId = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentComposerSuggestion>> ListComposerSuggestionsAsync(
        string projectPath, AgentProviderDescriptor provider, Guid? threadId = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<AgentComposerSuggestion>>([]);

    // Whether the user has to sign in to a provider. Another computer does not tell it, so it stays unknown for its projects.
    AgentAuthState GetAuthState(string providerId) => AgentAuthState.Unknown;

    AgentUsageLimits? GetUsageLimits(string providerId) => null;

    Task RequestUsageLimitsAsync(AgentProviderDescriptor provider, Guid? threadId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
