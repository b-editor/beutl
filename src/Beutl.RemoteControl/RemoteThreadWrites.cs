using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// Acting on agent threads from the phone (#5540): starting threads and turns, answering an agent's permission requests
// and questions, and stopping turns. A phone that negotiated the "threads.write" capability may call these.
public static class RemoteThreadWriteMethods
{
    public const string Capability = "threads.write";
    // Card responses extend threads.write and need their own capability so a phone can tell an older desktop apart.
    public const string SurfaceCapability = "threads.surface";
    // Frame attachments extend threads.send and need their own capability so a phone can tell an older desktop apart.
    public const string FrameCapability = "threads.frame";
    // Material file attachments extend threads.send and need their own capability so a phone can tell an older desktop
    // apart.
    public const string FilesCapability = "threads.files";
    // Only a linked computer gets it: the background commands of a thread and the next message its agent predicts.
    public const string BackgroundCapability = "threads.background";
    // Only a linked computer gets it.
    public const string EditCapability = "threads.edit";
    // The largest decoded JPEG a frame attachment may carry, leaving room for base64 and the message text in one 128 KiB message.
    public const int MaxFrameJpegBytes = 64 * 1024;

    // Request: none; result: RemoteAgentProviders.
    public const string Providers = "agents/providers";
    // Request: RemoteThreadCreateParams; result: RemoteThreadCreated.
    public const string Create = "threads/create";
    // Request: RemoteThreadSendParams; result: RemoteThreadSent.
    public const string Send = "threads/send";
    // Request: RemotePermissionResponseParams; no result.
    public const string RespondPermission = "threads/respondPermission";
    // Request: RemoteQuestionAnswerParams; no result.
    public const string AnswerQuestion = "threads/answerQuestion";
    // Request: RemoteThreadParams; no result.
    public const string CancelTurn = "threads/cancelTurn";
    // Request: RemoteSurfaceResponseParams; no result.
    public const string RespondSurface = "threads/respondSurface";
    // Request: RemoteThreadEditParams; result: RemoteThreadSummary.
    public const string Edit = "threads/edit";
    // Request: RemoteThreadParams; no result. ThreadBusy while a turn runs.
    public const string Delete = "threads/delete";
    // Request: RemoteThreadBackgroundStopParams; result: RemoteBackgroundStopResult. Needs "threads.background".
    public const string StopBackgroundTask = "threads/stopBackgroundTask";
}

[JsonConverter(typeof(JsonStringEnumConverter<RemotePermissionDecision>))]
public enum RemotePermissionDecision
{
    [JsonStringEnumMemberName("allowOnce")] AllowOnce,
    [JsonStringEnumMemberName("allowAlways")] AllowAlways,
    [JsonStringEnumMemberName("rejectOnce")] RejectOnce,
    [JsonStringEnumMemberName("rejectAlways")] RejectAlways,
}

[JsonConverter(typeof(JsonStringEnumConverter<RemotePermissionMode>))]
public enum RemotePermissionMode
{
    // Asks before each tool that changes something.
    [JsonStringEnumMemberName("supervised")] Supervised,
    // Edits without asking; asks before anything else that changes something.
    [JsonStringEnumMemberName("autoAcceptEdits")] AutoAcceptEdits,
    // The provider decides what to ask about.
    [JsonStringEnumMemberName("auto")] Auto,
    // Asks about nothing.
    [JsonStringEnumMemberName("fullAccess")] FullAccess,
}

[Description("The result of agents/providers: the agent providers set up on the host, as its Agent tab offers them.")]
public sealed record RemoteAgentProviders(
    [property: Description("The providers, in the order the Agent tab lists them.")] IReadOnlyList<RemoteAgentProvider> Providers,
    [property: Description("The provider a new thread uses unless another is chosen; absent when none is set.")] string? DefaultProviderId = null,
    [property: Description("The permission mode a new thread uses unless another is chosen.")] RemotePermissionMode DefaultPermissionMode = RemotePermissionMode.Auto);

[Description("An agent provider, such as Claude Code or Codex.")]
public sealed record RemoteAgentProvider(
    [property: Description("The provider's ID, for threads/create.")] string Id,
    [property: Description("The provider's name.")] string Name,
    [property: Description("The provider's CLI was found on the host. A turn of a provider that is not fails and says why.")] bool IsAvailable,
    [property: Description("Its models as it last reported them, or the built-in ones before that.")] IReadOnlyList<RemoteAgentModel> Models,
    [property: Description("Whose mark stands for it, such as \"ClaudeCode\" or \"Codex\"; absent when nobody's does.")] string? Brand = null,
    [property: Description("The version of its CLI, when that is known.")] string? Version = null);

[Description("A model of an agent provider.")]
public sealed record RemoteAgentModel(
    [property: Description("The model's ID, for threads/create.")] string Id,
    [property: Description("The model's name.")] string Name,
    [property: Description("The reasoning efforts it takes, for threads/create; empty when it takes none.")] IReadOnlyList<string> ReasoningEfforts,
    [property: Description("Its default reasoning effort.")] string? DefaultReasoningEffort = null,
    [property: Description("The provider uses this model when none is chosen.")] bool IsDefault = false,
    [property: Description("A shorter name, such as \"Opus\" for \"Claude Opus\"; absent when there is none.")] string? ShortName = null);

[Description("The parameters of threads/create.")]
public sealed record RemoteThreadCreateParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The provider's ID from agents/providers.")] string ProviderId,
    [property: Description("The model's ID; the provider's default when absent.")] string? Model = null,
    [property: Description("The reasoning effort; the model's default when absent.")] string? ReasoningEffort = null,
    [property: Description("The permission mode; the host's default when absent.")] RemotePermissionMode? PermissionMode = null);

[Description("The result of threads/create.")]
public sealed record RemoteThreadCreated(
    [property: Description("The new thread's ID. Its title is a placeholder until the first message names it.")] string ThreadId);

[Description("The parameters of threads/send.")]
public sealed record RemoteThreadSendParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description("The user's message.")] string Text,
    [property: Description("A preview frame and optional marked rectangle attached to the message.")] RemoteFrameAttachment? Frame = null,
    [property: Description("Project material files attached to the message; at most four.")] IReadOnlyList<RemoteThreadFileAttachment>? Files = null,
    [property: Description("The ID that the turn of the message gets, a GUID that the thread does not have yet. The host chooses one when it is absent.")] string? TurnId = null);

[Description("A project material file attached to a phone's message.")]
public sealed record RemoteThreadFileAttachment(
    [property: Description("The material file's full path on the host, from materials/import.")] string Path,
    [property: Description("The file's display name.")] string Name,
    [property: Description("The file's media type, such as \"image/jpeg\".")] string MediaType);

[Description("A rectangle marked on a preview frame, in scene pixels from the frame's top-left corner.")]
public sealed record RemoteFrameRectangle(
    [property: Description("The left edge in scene pixels.")] double X,
    [property: Description("The top edge in scene pixels.")] double Y,
    [property: Description("The width in scene pixels.")] double Width,
    [property: Description("The height in scene pixels.")] double Height);

[Description("A preview frame attached to a phone's message.")]
public sealed record RemoteFrameAttachment(
    [property: Description("The frame's time from the scene start, in seconds.")] double Time,
    [property: Description("The frame image as a base64-encoded JPEG, decoded at most 64 KiB.")] string Jpeg,
    [property: Description("The marked rectangle in scene pixels; absent when the whole frame is attached.")] RemoteFrameRectangle? Rectangle = null);

[Description("The result of threads/send.")]
public sealed record RemoteThreadSent(
    [property: Description("The turn the message started; absent when it was queued behind the running turn, as the desktop queues it.")] string? TurnId = null,
    [property: Description("The message waits in the thread's queue and starts once the running turn ends.")] bool IsQueued = false);

[Description("The parameters of threads/respondPermission.")]
public sealed record RemotePermissionResponseParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description("The request's ID, from its permissionRequested event.")] string RequestId,
    [property: Description("The decision; one of the request's options when it lists them.")] RemotePermissionDecision Decision);

[Description("The parameters of threads/answerQuestion.")]
public sealed record RemoteQuestionAnswerParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description("The request's ID, from its userQuestionRequested event.")] string RequestId,
    [property: Description("The answers by question ID: the chosen options' labels, or the text typed. A question left out is skipped; an empty object skips them all.")] IReadOnlyDictionary<string, string[]> Answers);

[Description("The parameters of threads/respondSurface: an option applied in an optionGallery card or a form completed in a form card, and optionally the message or link the card's action runs.")]
public sealed record RemoteSurfaceResponseParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description("The present_ui call's ID, from its toolCallCompleted event.")] string ToolCallId,
    [property: Description("The card's surfaceId.")] string SurfaceId,
    [property: Description("The turn that holds the present_ui call, from the surface's state event or the tool call's event; absent when the call has no turn.")] string? SurfaceTurnId = null,
    [property: Description("The option applied in an optionGallery card. Absent when completing the card's form.")] string? OptionId = null,
    [property: Description("The form's answers keyed by field ID, as the agent receives them. Absent when skipping the form or applying an option.")] JsonElement? FormValues = null,
    [property: Description("The form was skipped without answers.")] bool FormSkipped = false,
    [property: Description("The message the answer sends to the agent, such as a form's summary or an option's sendPrompt action; absent when the answer only records a choice or opens a link.")] string? Prompt = null,
    [property: Description("The beutl:// link an option's navigate action opens on the desktop; absent unless the card's action opens one.")] string? NavigateUri = null);

[Description("The agent and the model that a thread goes on with.")]
public sealed record RemoteThreadModel(
    [property: Description("The provider's ID from agents/providers.")] string ProviderId,
    [property: Description("The model's ID; the provider's default when absent.")] string? Model = null,
    [property: Description("The reasoning effort; the model's default when absent.")] string? ReasoningEffort = null);

[Description("The parameters of threads/stopBackgroundTask.")]
public sealed record RemoteThreadBackgroundStopParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description("The turn that started the command.")] string TurnId,
    [property: Description("The tool call's ID, from its toolCallStarted event.")] string ToolCallId);

[Description("What came of threads/stopBackgroundTask.")]
[JsonConverter(typeof(JsonStringEnumConverter<RemoteBackgroundStopResult>))]
public enum RemoteBackgroundStopResult
{
    // No such command runs in the thread.
    [JsonStringEnumMemberName("unavailable")] Unavailable,
    // The host asked its agent to stop it; its end follows as a toolCallCompleted event.
    [JsonStringEnumMemberName("requested")] Requested,
    // The agent provider cannot stop it.
    [JsonStringEnumMemberName("unsupported")] Unsupported,
}

[Description("The parameters of threads/edit. What is absent stays as it is.")]
public sealed record RemoteThreadEditParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description("The thread's title.")] string? Title = null,
    [property: Description("Whether the thread is pinned to the top of the list.")] bool? IsPinned = null,
    [property: Description("Whether the thread is archived.")] bool? IsArchived = null,
    [property: Description("The agent and the model. ThreadBusy while a turn runs.")] RemoteThreadModel? Model = null,
    [property: Description("What the agent may do without asking. ThreadBusy while a turn runs.")] RemotePermissionMode? PermissionMode = null);
