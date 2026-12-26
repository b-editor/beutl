using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Beutl.Agents;

namespace Beutl.RemoteControl;

// Agent threads streamed to the phone as the desktop's Agent tab sees them (#5527). A phone that negotiated the
// "threads" capability may call these.
public static class RemoteThreadMethods
{
    public const string Capability = "threads";
    public const string PagingCapability = "threads.paging";
    public const string RewindCapability = "threads.rewind";

    // Request: RemoteThreadListParams; result: RemoteThreadList.
    public const string List = "threads/list";

    // Request: RemoteThreadHistoryParams; result: RemoteThreadHistory.
    public const string History = "threads/history";

    // Request: RemoteThreadParams; result: RemoteThreadSubscribed. Live events follow as threads/event.
    public const string Subscribe = "threads/subscribe";

    // Request: RemoteThreadParams; no result.
    public const string Unsubscribe = "threads/unsubscribe";

    // Notification from the host: RemoteThreadEvents.
    public const string Event = "threads/event";

    // Notification from the host: RemoteThreadRewound (when threads.rewind was negotiated).
    public const string Rewound = "threads/rewound";

    // Request: RemoteToolOutputParams; result: RemoteToolOutput.
    public const string ToolOutput = "threads/toolOutput";
}

// Gives a JsonElement property the schema of a named type, for content written with other options than the
// protocol's own, such as agent events in their stored form.
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
internal sealed class RemoteSchemaTypeAttribute(Type type) : Attribute
{
    public Type Type { get; } = type;
}

[Description("An agent thread event as the desktop stores it, and whether parts of it were cut to fit a message.")]
public sealed record RemoteTimelineEntry(
    [property: Description("The event; see AgentTimelineEvent."), RemoteSchemaType(typeof(AgentTimelineEvent))]
        JsonElement Event,
    [property: Description(
        "Large parts, such as a tool's input or outputs or a long text, were cut. threads/toolOutput fetches a tool call's whole input and outputs."
    )]
        bool IsCut = false
);

[Description("The parameters of threads/list. Without threads.paging, send only projectId for the complete list.")]
public sealed record RemoteThreadListParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description(
        "The most threads to return, 1 to 500. Defaults to 500. A page may hold fewer to fit a message."
    )]
        int? Limit = null,
    [property: Description("The preceding page's next cursor. Omit for the first page.")] string? After = null
);

[Description("The result of threads/list.")]
public sealed record RemoteThreadList(
    [property: Description("The threads, pinned first, then the most recently changed.")]
        IReadOnlyList<RemoteThreadSummary> Threads,
    [property: Description("Pass as after to continue. Absent on the last page.")] string? Next = null
);

[Description("Names a thread.")]
public sealed record RemoteThreadParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The thread's ID.")] string ThreadId
);

[Description("The parameters of threads/history. Anchors require threads.paging.")]
public sealed record RemoteThreadHistoryParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description(
        "Returns the events before this position: the start of the page the phone has. Absent for the newest page."
    )]
        int? Before = null,
    [property: Description(
        "The most turns to return, 1 to 50; 10 when absent. A page can hold fewer to fit a message."
    )]
        int? MaxTurns = null,
    [property: Description("Pass the anchor returned with start alongside before to detect a rewritten transcript.")]
        string? Anchor = null
);

[Description("The result of threads/history: a page of stored events, oldest first.")]
public sealed record RemoteThreadHistory(
    [property: Description("The events, oldest first.")] IReadOnlyList<RemoteTimelineEntry> Events,
    [property: Description("The position of the first event; pass it as before for the page before this one.")]
        int Start,
    [property: Description("Older events exist.")] bool HasMore,
    [property: Description("Identifies the event at start. Pass back with before when fetching older events.")]
        string? Anchor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [property: Description(
        "The transcript changed at the cursor. Discard the previous pages and start again with this newest page."
    )]
        bool Restart = false
);

[Description(
    "The result of threads/subscribe. The subscription's first threads/event carries the latest turn so far, with replace set, and can arrive before this result; live events follow. Handle the thread's events from the moment the request is sent."
)]
public sealed record RemoteThreadSubscribed(
    [property: Description("A turn runs in the thread now.")] bool IsRunning,
    [property: Description("The latest turn's ID, absent when the thread has no turn yet.")] string? TurnId = null
);

[Description(
    "The parameters of threads/event: events of a subscribed thread, oldest first. Text deltas arriving close together are joined into one."
)]
public sealed record RemoteThreadEvents(
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description("The events.")] IReadOnlyList<RemoteTimelineEntry> Events,
    [property: Description(
        "The events start the latest turn so far, as stored when the subscription began: the phone replaces its copy of that turn with them. Only the first threads/event of a subscription sets it; the rest of a turn too large for one message follows without it."
    )]
        bool Replace = false,
    [property: Description("With replace, the turn the events belong to; absent when the thread has no turn yet.")]
        string? TurnId = null
);

[Description(
    "The parameters of threads/rewound: the desktop rewound a subscribed thread, removing rewoundTurnId and every later turn. Drop rewoundTurnId and every later turn before applying later events."
)]
public sealed record RemoteThreadRewound(
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description("The turn ID that was rewound; drop this turn and every turn after it.")]
        string RewoundTurnId,
    [property: Description("The last turn ID that remains in the transcript, or absent when no turn remains.")]
        string? ThroughTurnId = null
);

[Description("The parameters of threads/toolOutput.")]
public sealed record RemoteToolOutputParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The thread's ID.")] string ThreadId,
    [property: Description("The tool call's ID.")] string ToolCallId
);

[Description(
    "The result of threads/toolOutput: a tool call's input and outputs, cut only where one message cannot hold them."
)]
public sealed record RemoteToolOutput(
    [property: Description("The tool's outputs.")] IReadOnlyList<RemoteToolOutputPart> Outputs,
    [property: Description("Everything fit; when false, long texts were cut and binary data left out.")]
        bool IsComplete,
    [property: Description("The tool's input as JSON, absent when it had none.")] JsonElement? Input = null
);

[Description("One output of a tool call.")]
public sealed record RemoteToolOutputPart(
    [property: Description("The kind of output, such as text, image or resource.")] string Type,
    [property: Description("Its text.")] string? Text = null,
    [property: Description("Its media type.")] string? MimeType = null,
    [property: Description("Binary data in base64.")] string? Data = null,
    [property: Description("A URI it refers to.")] string? Uri = null
);
