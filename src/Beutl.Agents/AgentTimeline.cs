using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.Agents;

public sealed record AgentThreadMetadata(
    Guid Id,
    string ProviderId,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    AgentPermissionMode PermissionMode,
    string? Model = null,
    string? ExternalSessionId = null,
    string? ReasoningEffort = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RestorePreviousMessages = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsPinned = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsArchived = false,
    DateTimeOffset? LastReadAt = null,
    DateTimeOffset? LastActivityAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasPlaceholderTitle = false,
    AgentSessionPoint? ForkFrom = null,
    IReadOnlyList<AgentKeptEdits>? KeptEdits = null,
    // The title is a line of the first message, or what the agent calls the session that began with it. The agent can change it
    // as long as the thread goes on in that session, and until the user gives it another.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasAutomaticTitle = false,
    int Version = AgentThreadStore.FormatVersion)
{
    [JsonIgnore]
    public bool IsUnread => LastActivityAt is { } activity && (LastReadAt is null || activity > LastReadAt);

    // What this computer is called, when the conversation has come from another one and nothing was sent here since. The next turn
    // begins with an AgentThreadMoved then.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? ContinuesOn { get; init; }

    // Members a newer build wrote, kept so that saving the thread here does not drop them.
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

// An entry of a provider's own record of a conversation: the last message of a Claude session, or a turn of a Codex thread.
// Another session of the provider can branch off after it. A thread's ForkFrom is where its next session does so; without
// one, or once the provider has lost the entry, RestorePreviousMessages stands in for it.
public sealed record AgentSessionPoint(string SessionId, string EntryId);

// What turns edited that left the conversation while the scene kept it, and the turn whose message told the agent so.
public sealed record AgentKeptEdits(IReadOnlyList<string> Changes, Guid? ToldInTurnId = null);

public sealed record AgentThreadSearchHit(AgentThreadMetadata Thread, string MatchSnippet);

public sealed record AgentContextUsage(
    long? UsedTokens = null, long? ContextWindowTokens = null,
    long? InputTokens = null, long? OutputTokens = null, long? CachedInputTokens = null);

public enum AgentTurnStatus { Running, Completed, Failed, Cancelled }
public enum AgentTurnPhase { Thinking, Responding, RunningTool, Compacting, Retrying }
public enum AgentSessionState { Open, Closed }
public enum AgentToolStatus { Pending, Running, Completed, Failed, Cancelled }
public enum AgentPlanStepStatus { Pending, InProgress, Completed }

public sealed record AgentTurnSummary(Guid TurnId, AgentTurnStatus Status, string? Error = null);
public sealed record AgentPlanStep(string Text, AgentPlanStepStatus Status);

public sealed record AgentToolOutput(
    string Type, string? Text = null, string? MimeType = null, string? Data = null, string? Uri = null);

public sealed record AgentSubagent(string? Role = null, string? Description = null);

public sealed record AgentUserAttachment(string Path, string Label, string? MediaType, string? Detail, bool IsImage)
{
    public AgentAttachedFile ToFile() => new(Path, MediaType, Label, Detail);
}

// How thread events are written in transcripts, and to other readers such as the remote control's phones.
public static class AgentTimelineJson
{
    public static JsonSerializerOptions Options => AgentJson.StoredOptions;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AgentUserMessage), "userMessage")]
[JsonDerivedType(typeof(AgentAssistantTextDelta), "assistantTextDelta")]
[JsonDerivedType(typeof(AgentAssistantMessageCompleted), "assistantMessageCompleted")]
[JsonDerivedType(typeof(AgentReasoningDelta), "reasoningDelta")]
[JsonDerivedType(typeof(AgentToolCallStarted), "toolCallStarted")]
[JsonDerivedType(typeof(AgentToolCallUpdated), "toolCallUpdated")]
[JsonDerivedType(typeof(AgentToolCallCompleted), "toolCallCompleted")]
[JsonDerivedType(typeof(AgentPlanUpdated), "planUpdated")]
[JsonDerivedType(typeof(AgentPlanRemoved), "planRemoved")]
[JsonDerivedType(typeof(AgentPermissionRequested), "permissionRequested")]
[JsonDerivedType(typeof(AgentPermissionResolved), "permissionResolved")]
[JsonDerivedType(typeof(AgentUserQuestionRequested), "userQuestionRequested")]
[JsonDerivedType(typeof(AgentUserQuestionResolved), "userQuestionResolved")]
[JsonDerivedType(typeof(AgentComposerSuggestionsChanged), "composerSuggestionsChanged")]
[JsonDerivedType(typeof(AgentBackgroundWorkChanged), "backgroundWorkChanged")]
[JsonDerivedType(typeof(AgentAuthStatusChanged), "authStatusChanged")]
[JsonDerivedType(typeof(AgentUsageLimitsChanged), "usageLimitsChanged")]
[JsonDerivedType(typeof(AgentTurnStarted), "turnStarted")]
[JsonDerivedType(typeof(AgentTurnPhaseChanged), "turnPhaseChanged")]
[JsonDerivedType(typeof(AgentTurnUsageUpdated), "turnUsageUpdated")]
[JsonDerivedType(typeof(AgentContextUsageUpdated), "contextUsageUpdated")]
[JsonDerivedType(typeof(AgentContextCompacted), "contextCompacted")]
[JsonDerivedType(typeof(AgentCompactionStarted), "compactionStarted")]
[JsonDerivedType(typeof(AgentCompactionCompleted), "compactionCompleted")]
[JsonDerivedType(typeof(AgentContextCleared), "contextCleared")]
[JsonDerivedType(typeof(AgentThreadModelChanged), "threadModelChanged")]
[JsonDerivedType(typeof(AgentThreadProviderChanged), "threadProviderChanged")]
[JsonDerivedType(typeof(AgentThreadMoved), "threadMoved")]
[JsonDerivedType(typeof(AgentTurnCompleted), "turnCompleted")]
[JsonDerivedType(typeof(AgentTurnFailed), "turnFailed")]
[JsonDerivedType(typeof(AgentTurnCancelled), "turnCancelled")]
[JsonDerivedType(typeof(AgentTurnHistoryRecorded), "turnHistoryRecorded")]
[JsonDerivedType(typeof(AgentSessionStateChanged), "sessionStateChanged")]
[JsonDerivedType(typeof(AgentSessionTitleChanged), "sessionTitleChanged")]
[JsonDerivedType(typeof(AgentNextMessagePredicted), "nextMessagePredicted")]
[JsonDerivedType(typeof(AgentErrorNotice), "errorNotice")]
[JsonDerivedType(typeof(AgentUiSurfaceStateChanged), "uiSurfaceStateChanged")]
public abstract record AgentTimelineEvent(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp);

public sealed record AgentUserMessage(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string Text, IReadOnlyList<AgentUserAttachment>? Attachments = null,
    bool? IncludeSceneContext = null, IReadOnlyList<AgentContextMention>? Mentions = null,
    IReadOnlyList<AgentReviewNote>? Notes = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentAssistantTextDelta(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string Text, string? MessageId = null, string? ParentToolCallId = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentAssistantMessageCompleted(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string Text, string? MessageId = null, string? ParentToolCallId = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentReasoningDelta(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string Text, string? ParentToolCallId = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentToolCallStarted(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string ToolCallId, string ToolName,
    string? McpServerName = null, JsonElement? Input = null, string? ParentToolCallId = null, AgentSubagent? Subagent = null,
    bool IsBackground = false, string? BackgroundTitle = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentToolCallUpdated(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string ToolCallId, AgentToolStatus Status, string? Message = null,
    string? ParentToolCallId = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentToolCallCompleted(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string ToolCallId, AgentToolStatus Status,
    IReadOnlyList<AgentToolOutput>? Outputs = null, string? ParentToolCallId = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentPlanRemoved(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string PlanId)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentPlanUpdated(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, IReadOnlyList<AgentPlanStep> Steps, string? Explanation = null,
    string? PlanId = null, string? Markdown = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentPermissionRequested(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, AgentPermissionRequest Request)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentPermissionResolved(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string RequestId, AgentPermissionDecision Decision,
    bool? WasPresented = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentUserQuestionRequested(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, AgentUserQuestionRequest Request)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentUserQuestionResolved(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string RequestId, bool Answered)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentComposerSuggestionsChanged(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, IReadOnlyList<AgentComposerSuggestion> Suggestions)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

// A command that goes on in the background after the turn that called it.
public sealed record AgentBackgroundCall(Guid TurnId, string ToolCallId);

// What a thread's provider does between turns: the commands that go on in the background, and whether the agent has gone on
// by itself, as after one of them ended, and waits for a turn to do so in (AgentTurnRequest.IsContinuation), or may do so in
// a moment. Not stored.
public sealed record AgentBackgroundWorkChanged(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, IReadOnlyList<AgentBackgroundCall> Running, bool WaitsForTurn,
    bool MayGoOn = false)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp)
{
    [JsonIgnore]
    public bool HasWork => WaitsForTurn || MayGoOn || Running.Count > 0;
}

public enum AgentAuthState
{
    Unknown,
    Authenticated,
    Unauthenticated,
    NotRequired
}

// Live only. Never stored in the thread or its transcript.
public sealed record AgentAuthStatusChanged(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, AgentAuthState State)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

// The limits of the plan of the thread's provider (AgentRuntimeManager.GetUsageLimits). Not stored.
public sealed record AgentUsageLimitsChanged(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, IReadOnlyList<AgentUsageLimit> Limits)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentTurnStarted(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp)
{
    // The agent went on by itself after a command in the background had ended, so no message began the turn.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsContinuation { get; init; }
}

public sealed record AgentTurnPhaseChanged(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, AgentTurnPhase Phase, string? ToolName = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentTurnUsageUpdated(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp,
    long? InputTokens = null, long? OutputTokens = null, long? CachedInputTokens = null, string? Model = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentContextCompacted(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentContextUsageUpdated(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, AgentContextUsage Usage)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentCompactionStarted(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentCompactionCompleted(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, bool UsedHandoff = false, bool Succeeded = true,
    AgentContextUsage? ContextUsage = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentContextCleared(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentThreadModelChanged(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string ProviderId,
    string? PreviousModel, string? Model, string? PreviousEffort, string? Effort)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentThreadProviderChanged(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string PreviousProviderId, string ProviderId)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

// From here on, the conversation goes on on another of the user's computers, in a new session. Computer is its name.
public sealed record AgentThreadMoved(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string Computer)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentTurnCompleted(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, long? DurationMs = null,
    long? InputTokens = null, long? OutputTokens = null, long? CachedInputTokens = null, string? Model = null,
    AgentContextUsage? ContextUsage = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

// DiagnosticKind is what the provider says went wrong. Without one, AgentDiagnosticClassifier goes by the text.
public sealed record AgentTurnFailed(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string Error,
    AgentDiagnosticKind? DiagnosticKind = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentTurnCancelled(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

// The edits a turn left in one scene's history: a turn can edit any scene, of any open project. Changes are to the scene itself,
// and Elements to what is on its timeline, as they came out in the end; earlier versions recorded neither. They are for people
// to read, in the language that Beutl was in, and are only the first of many, which ElementCount and ChangeCount count.
public sealed record AgentTurnSceneEdits(
    string Scene, int TransactionCount, string? SceneId = null,
    IReadOnlyList<AgentSceneChange>? Changes = null, IReadOnlyList<AgentElementChanges>? Elements = null,
    int? ElementCount = null, int? ChangeCount = null);

public enum AgentElementStatus { Changed, Added, Removed }

// Where the element is on the timeline, or was before it was removed, in seconds.
public sealed record AgentElementChanges(
    string ElementId, string Name, AgentElementStatus Status, double StartSeconds, double DurationSeconds, int Layer,
    IReadOnlyList<AgentSceneChange> Changes);

// Kind is a ProjectChangeKind of Beutl.Editor, whose title, path and values these are. ObjectIds lead from the element to the
// object whose Property changed. Count is more than 1 where many changes alike are told as one.
public sealed record AgentSceneChange(
    string Kind, string Title, string? Path = null, AgentSceneValue? OldValue = null, AgentSceneValue? NewValue = null,
    double? TimeSeconds = null, IReadOnlyList<string>? ObjectIds = null, string? Property = null, string? KeyFrameId = null,
    string? MarkerId = null, int Count = 1);

// Color or Seconds stand beside the text of a value that is one.
public sealed record AgentSceneValue(string Text, string? Color = null, double? Seconds = null);

public sealed record AgentTurnHistoryRecorded(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, int TransactionCount, IReadOnlyList<string>? Changes = null,
    IReadOnlyList<AgentTurnSceneEdits>? Scenes = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

// LastEntryId comes at the end of a turn, of which it is the last entry (AgentSessionPoint).
public sealed record AgentSessionStateChanged(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, AgentSessionState State, string? ExternalSessionId = null,
    string? LastEntryId = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

// What the agent calls its session (AgentRuntimeManager.ThreadNamed). Not stored.
public sealed record AgentSessionTitleChanged(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string Title)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

// What the agent expects the user to write after the turn (AgentRuntimeManager.GetPredictedMessage). Not stored.
public sealed record AgentNextMessagePredicted(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string Text)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

public sealed record AgentErrorNotice(Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, string Message,
    AgentDiagnosticKind? DiagnosticKind = null)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp);

// Written outside any turn (TurnId is null) when the user applies a Generative UI card's option or finishes its form;
// SurfaceTurnId and ToolCallId name the present_ui call. An option sets SelectedOptionId, a form FormValues or FormSkipped.
public sealed record AgentUiSurfaceStateChanged(
    Guid ThreadId, Guid? TurnId, DateTimeOffset Timestamp, Guid? SurfaceTurnId, string ToolCallId, string SurfaceId,
    string? SelectedOptionId)
    : AgentTimelineEvent(ThreadId, TurnId, Timestamp)
{
    // The submitted answers of the card's form, an object keyed by field id, as the agent received them.
    public JsonElement? FormValues { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FormSkipped { get; init; }

    [JsonIgnore]
    public bool IsFormCompletion => FormSkipped || FormValues is not null;

    // JsonElement compares by reference, so the answers compare by their JSON.
    public bool Equals(AgentUiSurfaceStateChanged? other)
        => other is not null
           && base.Equals(other)
           && SurfaceTurnId == other.SurfaceTurnId
           && ToolCallId == other.ToolCallId
           && SurfaceId == other.SurfaceId
           && SelectedOptionId == other.SelectedOptionId
           && FormSkipped == other.FormSkipped
           && (FormValues, other.FormValues) switch
           {
               (null, null) => true,
               ({ } left, { } right) => JsonElement.DeepEquals(left, right),
               _ => false
           };

    public override int GetHashCode()
        => HashCode.Combine(base.GetHashCode(), SurfaceTurnId, ToolCallId, SurfaceId, SelectedOptionId, FormSkipped);
}
