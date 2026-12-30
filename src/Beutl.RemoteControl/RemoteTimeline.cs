using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// A read-only overview of a scene's timeline for the phone's preview screen (#5550): its tracks and their elements. A phone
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

[JsonConverter(typeof(JsonStringEnumConverter<RemoteTimelineElementKind>))]
public enum RemoteTimelineElementKind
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
    // Anything else, such as a 3D scene, particles or an effect-only element, and an element with nothing in it.
    [JsonStringEnumMemberName("other")] Other,
}

[Description("The parameters of timeline/subscribe and timeline/unsubscribe.")]
public sealed record RemoteTimelineParams(
    [property: Description("The project's ID from projects/list. The project must be open (projects/open).")] string ProjectId,
    [property: Description("A scene's path from projects/open. When absent: the scene the phone plays (playback/*), or else the one the project opens with. Ignored by timeline/unsubscribe.")] string? Scene = null);

[Description("An element on a track.")]
public sealed record RemoteTimelineElement(
    [property: Description("The element's ID, a GUID.")] string Id,
    [property: Description("The element's name; empty when the user gave it none. At most 200 characters.")] string Name,
    [property: Description("Where the element starts, in seconds from the scene's start; negative when it starts before it.")] double Start,
    [property: Description("The element's length in seconds.")] double Length,
    [property: Description("What the element shows or plays.")] RemoteTimelineElementKind Kind,
    [property: Description("The element's color on the desktop's timeline, as \"#RRGGBB\".")] string Color,
    [property: Description("False when the element is turned off: it neither draws nor plays.")] bool IsEnabled);

[Description("A track (a layer) of the timeline and its elements.")]
public sealed record RemoteTimelineTrack(
    [property: Description("The layer's number; 0 is the top row of the desktop's timeline.")] int Index,
    [property: Description("The layer's name; empty when the user gave it none.")] string Name,
    [property: Description("The layer's elements, by start time.")] IReadOnlyList<RemoteTimelineElement> Elements);

[Description("What the picture and the sound of a scene are like.")]
public sealed record RemoteSceneFormat(
    [property: Description("Width in pixels.")] int Width,
    [property: Description("Height in pixels.")] int Height,
    [property: Description("Samples per second.")] int SampleRate,
    [property: Description("The speakers that the sound is for: \"Mono\", \"Stereo\", \"Surround51\" or \"Surround71\".")] string Speakers);

[Description("A scene's timeline: the result of timeline/subscribe, and the timeline/changed notification.")]
public sealed record RemoteTimelineOverview(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The scene's path.")] string Scene,
    [property: Description("The scene's length in seconds.")] double Duration,
    [property: Description("Frames per second, as a fraction such as \"30000/1001\".")] string FrameRate,
    [property: Description("The tracks that have elements, by index.")] IReadOnlyList<RemoteTimelineTrack> Tracks,
    [property: Description("How many elements the scene has, including any left out.")] int ElementCount,
    [property: Description("Elements were left out to fit one message: tracks carry the elements that start first.")] bool IsTruncated,
    [property: Description("The scene's picture and sound; absent from a host of an earlier version.")] RemoteSceneFormat? Format = null);
