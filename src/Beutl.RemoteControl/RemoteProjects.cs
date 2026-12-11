using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// The project list a phone opens on (#5525). A phone that negotiated the "projects" capability may call these.
public static class RemoteProjectMethods
{
    public const string Capability = "projects";

    // Request: no parameters; result: RemoteProjectList.
    public const string List = "projects/list";
    // Request: RemoteThumbnailParams; result: RemoteThumbnail.
    public const string Thumbnail = "projects/thumbnail";
    // Notification from the host: RemoteProjectsChanged.
    public const string Changed = "projects/changed";
}

[JsonConverter(typeof(JsonStringEnumConverter<RemoteAgentState>))]
public enum RemoteAgentState
{
    // No agent turn runs in the project.
    [JsonStringEnumMemberName("idle")] Idle,
    // An agent turn runs in the project.
    [JsonStringEnumMemberName("working")] Working,
    // An agent turn waits for the user to answer a permission request or a question.
    [JsonStringEnumMemberName("needsApproval")] NeedsApproval,
}

[Description("The scene a project opens with.")]
public sealed record RemoteSceneSummary(
    [property: Description("Width in pixels.")] int Width,
    [property: Description("Height in pixels.")] int Height,
    [property: Description("Frames per second, as a fraction such as \"30000/1001\".")] string FrameRate,
    [property: Description("Length in seconds.")] double Duration);

[Description("A project in the host's recent list.")]
public sealed record RemoteProject(
    [property: Description("Identifies the project across renames and moves: the ID in its project file, or one derived from its path when the file cannot be read or when another listed project (a copy) has that ID. Use the ID the list gives in other requests.")] string Id,
    [property: Description("The project's name.")] string Name,
    [property: Description("The project file's full path on the host.")] string Path,
    [property: Description("The project file no longer exists. The phone lists it as the host does, without details.")] bool IsMissing,
    [property: Description("Agent threads that are not archived.")] int ThreadCount,
    [property: Description("Threads among them with activity the user has not seen.")] int UnreadThreadCount,
    [property: Description("What the project's agents are doing.")] RemoteAgentState AgentState,
    [property: Description("The project is loaded on the host now, shown in a window or in the background.")] bool IsOpen,
    [property: Description("When the project was last edited: the later of the project file's and its thumbnail's modification times. Absent for a missing project.")] DateTimeOffset? LastEditedAt = null,
    [property: Description("The scene the project opens with; absent when it cannot be read.")] RemoteSceneSummary? Scene = null,
    [property: Description("Changes whenever the thumbnail does, so a phone can cache it; absent when there is none.")] string? ThumbnailVersion = null);

[Description("The result of projects/list: the host's recent projects, most recent first.")]
public sealed record RemoteProjectList(
    [property: Description("The projects.")] IReadOnlyList<RemoteProject> Projects);

[Description("The parameters of projects/thumbnail.")]
public sealed record RemoteThumbnailParams(
    [property: Description("The project's ID.")] string Id,
    [property: Description("The longest side of the picture, in pixels. The host sends at most its own thumbnail's size.")] int MaxSize,
    [property: Description("The version the phone already has, if any. When it is still current, the host sends no picture.")] string? Version = null);

[Description("The result of projects/thumbnail.")]
public sealed record RemoteThumbnail(
    [property: Description("The thumbnail's version.")] string Version,
    [property: Description("The picture's width in pixels, or 0 when no picture is sent.")] int Width,
    [property: Description("The picture's height in pixels, or 0 when no picture is sent.")] int Height,
    [property: Description("The picture as a JPEG in base64; absent when the phone already has this version.")] string? Jpeg = null);

[Description("The parameters of projects/changed: what changed in the list since the last list or notification.")]
public sealed record RemoteProjectsChanged(
    [property: Description("Projects that were added or whose details changed.")] IReadOnlyList<RemoteProject> Changed,
    [property: Description("IDs of projects that left the list.")] IReadOnlyList<string> Removed,
    [property: Description("The IDs of the whole list in its new order.")] IReadOnlyList<string> Order);
