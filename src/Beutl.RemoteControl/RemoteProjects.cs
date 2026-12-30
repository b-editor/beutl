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
    // Request: RemoteProjectOpenParams; result: RemoteProjectOpened. Loads the project on the host without showing it
    // (#5526).
    public const string Open = "projects/open";
    // Request: RemoteProjectCloseParams; no result. The phone left the project.
    public const string Close = "projects/close";
    // Notification from the host to a linked computer: RemoteProjectEnded.
    public const string Ended = "projects/ended";
}

// Creating a project from a template on the phone (#50). These methods extend "projects" and need their own
// capability so a phone can tell a desktop that cannot create projects apart.
public static class RemoteProjectCreateMethods
{
    public const string Capability = "projects.create";

    // Request: no parameters; result: RemoteProjectTemplates.
    public const string Templates = "projects/templates";
    // Request: RemoteProjectCreateParams; result: RemoteProjectCreated.
    public const string Create = "projects/create";
}

// Hosted repositories of the signed-in desktop account that are not cloned on the host yet (#5563). These methods
// extend "projects" and need their own capability so a phone can tell an older desktop apart.
public static class RemoteHostedRepositoryMethods
{
    public const string Capability = "projects.hosted";

    // Request: no parameters; result: RemoteHostedRepositories.
    public const string List = "projects/hosted";
    // Request: RemoteHostedRepositoryOpenParams; result: RemoteProjectOpened. Clones the repository on the host
    // when needed, then opens its project.
    public const string Open = "projects/hosted/open";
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

[Description("A scene of a project the phone opened.")]
public sealed record RemoteSceneInfo(
    [property: Description("The scene file's full path on the host; identifies the scene.")] string Path,
    [property: Description("The scene's name.")] string Name,
    [property: Description("Width in pixels.")] int Width,
    [property: Description("Height in pixels.")] int Height,
    [property: Description("Frames per second, as a fraction such as \"30000/1001\".")] string FrameRate,
    [property: Description("Length in seconds.")] double Duration);

[Description("An agent thread of a project.")]
public sealed record RemoteThreadSummary(
    [property: Description("The thread's ID.")] string Id,
    [property: Description("The thread's title.")] string Title,
    [property: Description("The agent provider, such as \"codex\" or \"claude-code\".")] string Provider,
    [property: Description("The thread is pinned to the top of the list.")] bool IsPinned,
    [property: Description("The thread is archived.")] bool IsArchived,
    [property: Description("The thread has activity the user has not seen.")] bool IsUnread,
    [property: Description("What the thread's agent is doing.")] RemoteAgentState State,
    [property: Description("When the thread last changed.")] DateTimeOffset UpdatedAt,
    [property: Description("The model, when one was chosen.")] string? Model = null,
    [property: Description("When the agent last finished a turn or asked the user something.")] DateTimeOffset? LastActivityAt = null,
    [property: Description("The reasoning effort, when one was chosen.")] string? ReasoningEffort = null,
    [property: Description("What the agent may do without asking.")] RemotePermissionMode? PermissionMode = null);

[Description("The parameters of projects/open.")]
public sealed record RemoteProjectOpenParams(
    [property: Description("The project's ID from projects/list.")] string Id);

[Description("The result of projects/open: what the agent screen needs.")]
public sealed record RemoteProjectOpened(
    [property: Description("The project, as projects/list lists it now.")] RemoteProject Project,
    [property: Description("The project was loaded already, shown on the host or opened by another phone, and the phone joined it as it is.")] bool Joined,
    [property: Description("The project's scenes, in the project's order.")] IReadOnlyList<RemoteSceneInfo> Scenes,
    [property: Description("The agent threads that are not archived, pinned first, then the most recently changed; at most 100.")] IReadOnlyList<RemoteThreadSummary> Threads,
    [property: Description("The path of the scene to preview: the one the project opens on.")] string? PreviewScene = null,
    [property: Description("More threads than these exist; the phone lists them on request.")] bool MoreThreads = false);

[Description("The parameters of projects/ended: the host's user has ended what the client does with a project. The host has closed it for the client, which does not open it again by itself.")]
public sealed record RemoteProjectEnded(
    [property: Description("The project's ID.")] string Id);

[Description("The parameters of projects/close.")]
public sealed record RemoteProjectCloseParams(
    [property: Description("The project's ID.")] string Id);

[Description("A template a phone can create a new project from.")]
public sealed record RemoteProjectTemplate(
    [property: Description("The template's ID, for projects/create.")] string Id,
    [property: Description("The template's name.")] string Name,
    [property: Description("Width in pixels of the project's first scene.")] int Width,
    [property: Description("Height in pixels of the project's first scene.")] int Height,
    [property: Description("Frames per second, as the template dialog shows it, such as \"30\" or \"29.97\".")] string FrameRate,
    [property: Description("The template copies a user project package; absent or false for a built-in format.")] bool IsUserTemplate = false,
    [property: Description("A built-in template's shape label, such as \"16:9\".")] string? FrameLabel = null);

[Description("The result of projects/templates: the built-in formats and the host's user templates.")]
public sealed record RemoteProjectTemplates(
    [property: Description("The templates, built-in ones first.")] IReadOnlyList<RemoteProjectTemplate> Templates);

[Description("The parameters of projects/create.")]
public sealed record RemoteProjectCreateParams(
    [property: Description("The template's ID from projects/templates.")] string TemplateId,
    [property: Description("The new project's folder and file name; absent to let the host choose the first free default.")] string? Name = null);

[Description("The result of projects/create: the new project, as projects/list lists it.")]
public sealed record RemoteProjectCreated(
    [property: Description("The new project.")] RemoteProject Project);

[Description("A hosted repository of the signed-in account that is not cloned on the host yet.")]
public sealed record RemoteHostedRepository(
    [property: Description("The repository's ID, for projects/hosted/open.")] string Id,
    [property: Description("The repository's name.")] string Name,
    [property: Description("When the repository was last updated on the host's account.")] DateTimeOffset UpdatedAt);

[Description("The result of projects/hosted: the account's hosted repositories that are not cloned on the host, most recently updated first.")]
public sealed record RemoteHostedRepositories(
    [property: Description("The repositories.")] IReadOnlyList<RemoteHostedRepository> Repositories);

[Description("The parameters of projects/hosted/open.")]
public sealed record RemoteHostedRepositoryOpenParams(
    [property: Description("The repository's ID from projects/hosted.")] string RepositoryId);
