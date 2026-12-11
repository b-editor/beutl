using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// A read-only overview of a scene's timeline for the phone's preview screen (#5550): its tracks and their clips. A phone
// that negotiated the "timeline" capability may call these. The playhead is not part of it: playback/changed carries
// the phone's own.
public static class RemoteTimelineMethods
{
    public const string Capability = "timeline";

    // Request: RemoteTimelineParams; result: RemoteTimelineOverview. Changes follow as timeline/changed.
    public const string Subscribe = "timeline/subscribe";
    // Request: RemoteTimelineParams; no result. Stops timeline/changed for the project.
    public const string Unsubscribe = "timeline/unsubscribe";
    // Notification from the host: RemoteTimelineOverview.
    public const string Changed = "timeline/changed";
}

[JsonConverter(typeof(JsonStringEnumConverter<RemoteTimelineClipKind>))]
public enum RemoteTimelineClipKind
{
    // A video file.
    [JsonStringEnumMemberName("video")] Video,
    // Sound only.
    [JsonStringEnumMemberName("audio")] Audio,
    // A still picture.
    [JsonStringEnumMemberName("image")] Image,
    [JsonStringEnumMemberName("text")] Text,
    // A rectangle, an ellipse, a path or another shape.
    [JsonStringEnumMemberName("shape")] Shape,
    // A group of drawables.
    [JsonStringEnumMemberName("group")] Group,
    // Another scene of the project, shown inside this one.
    [JsonStringEnumMemberName("scene")] Scene,
    // Anything else, such as a 3D scene, particles or an effect-only clip, and a clip with nothing in it.
    [JsonStringEnumMemberName("other")] Other,
}

[Description("The parameters of timeline/subscribe and timeline/unsubscribe.")]
public sealed record RemoteTimelineParams(
    [property: Description("The project's ID from projects/list. The project must be open (projects/open).")] string ProjectId,
    [property: Description("A scene's path from projects/open. When absent: the scene the phone plays (playback/*), or else the one the project opens with. Ignored by timeline/unsubscribe.")] string? Scene = null);

[Description("A clip on a track.")]
public sealed record RemoteTimelineClip(
    [property: Description("The clip's ID, a GUID.")] string Id,
    [property: Description("The clip's name; empty when the user gave it none. At most 200 characters.")] string Name,
    [property: Description("Where the clip starts, in seconds from the scene's start; negative when it starts before it.")] double Start,
    [property: Description("The clip's length in seconds.")] double Length,
    [property: Description("What the clip shows or plays.")] RemoteTimelineClipKind Kind,
    [property: Description("The clip's color on the desktop's timeline, as \"#RRGGBB\".")] string Color,
    [property: Description("False when the clip is turned off: it neither draws nor plays.")] bool IsEnabled);

[Description("A track (a layer) of the timeline and its clips.")]
public sealed record RemoteTimelineTrack(
    [property: Description("The layer's number; 0 is the top row of the desktop's timeline.")] int Index,
    [property: Description("The layer's name; empty when the user gave it none.")] string Name,
    [property: Description("The layer's clips, by start time.")] IReadOnlyList<RemoteTimelineClip> Clips);

[Description("A scene's timeline: the result of timeline/subscribe, and the timeline/changed notification.")]
public sealed record RemoteTimelineOverview(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The scene's path.")] string Scene,
    [property: Description("The scene's length in seconds.")] double Duration,
    [property: Description("Frames per second, as a fraction such as \"30000/1001\".")] string FrameRate,
    [property: Description("The tracks that have clips, by index.")] IReadOnlyList<RemoteTimelineTrack> Tracks,
    [property: Description("How many clips the scene has, including any left out.")] int ClipCount,
    [property: Description("Clips were left out to fit one message: tracks carry the clips that start first.")] bool IsTruncated);
