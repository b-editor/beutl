using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// Playback from the phone (#5544): the phone's own playhead over a project it opened, and the WebRTC preview stream
// that shows it, signaled over this channel. A phone that negotiated the "playback" capability may call these. The
// phone's playhead is its own: the desktop's playhead and audio are left as they are.
public static class RemotePlaybackMethods
{
    public const string Capability = "playback";

    // The reduced quality extends preview/setQuality and needs its own capability so a phone can tell an older desktop
    // apart.
    public const string ReducedCapability = "playback.reduced";

    // Request: RemotePlaybackParams; result: RemotePlaybackState.
    public const string State = "playback/state";

    // Request: RemotePlaybackParams; result: RemotePlaybackState.
    public const string Play = "playback/play";

    // Request: RemotePlaybackParams; result: RemotePlaybackState.
    public const string Pause = "playback/pause";

    // Request: RemotePlaybackSeekParams; result: RemotePlaybackState.
    public const string Seek = "playback/seek";

    // Request: RemotePlaybackStepParams; result: RemotePlaybackState.
    public const string Step = "playback/step";

    // Request: RemotePlaybackResolutionParams; result: RemotePlaybackState.
    public const string SetResolution = "playback/setResolution";

    // Notification from the host: RemotePlaybackState.
    public const string Changed = "playback/changed";

    // Request: RemotePreviewOfferParams; no result. The answer and the host's candidates follow as preview/signal.
    public const string Offer = "preview/offer";

    // Request: RemotePreviewCandidateParams; no result.
    public const string Candidate = "preview/candidate";

    // Request: RemotePreviewQualityParams; no result.
    public const string SetQuality = "preview/setQuality";

    // Request: RemotePlaybackParams; no result. Ends the project's stream.
    public const string Close = "preview/close";

    // Notification from the host: RemotePreviewSignal.
    public const string Signal = "preview/signal";
}

[JsonConverter(typeof(JsonStringEnumConverter<RemotePlaybackResolution>))]
public enum RemotePlaybackResolution
{
    // The scene's size; the stream is still scaled down to fit its quality.
    [JsonStringEnumMemberName("full")]
    Full,

    // Half the scene's width and height.
    [JsonStringEnumMemberName("half")]
    Half,

    // A quarter of the scene's width and height.
    [JsonStringEnumMemberName("quarter")]
    Quarter,
}

// From the best to the lowest: viewers that share a stream get the best one that any of them asks for.
[JsonConverter(typeof(JsonStringEnumConverter<RemotePreviewQuality>))]
public enum RemotePreviewQuality
{
    // The preview is shown: 30 frames a second on a direct path, 15 through a TURN relay.
    [JsonStringEnumMemberName("full")]
    Full,

    // The preview is shown to a phone that pays for its data: what a TURN relay carries, on any path.
    [JsonStringEnumMemberName("reduced")]
    Reduced,

    // The picture is only a blurred backdrop: a few frames a second at a low bitrate and size, without sound.
    [JsonStringEnumMemberName("background")]
    Background,
}

[JsonConverter(typeof(JsonStringEnumConverter<RemotePreviewSignalType>))]
public enum RemotePreviewSignalType
{
    // The host's SDP answer to the phone's offer.
    [JsonStringEnumMemberName("answer")]
    Answer,

    // One of the host's ICE candidates.
    [JsonStringEnumMemberName("candidate")]
    Candidate,

    // The host's peer connection changed state.
    [JsonStringEnumMemberName("state")]
    State,

    // The host could not use the offer, or the stream stopped.
    [JsonStringEnumMemberName("error")]
    Error,
}

[Description("The parameters of playback/state, playback/play, playback/pause and preview/close.")]
public sealed record RemotePlaybackParams(
    [property: Description("The project's ID from projects/list. The project must be open (projects/open).")]
        string ProjectId,
    [property: Description(
        "A scene's path from projects/open to play from now on, from its start; the scene played so far when absent, at first the one the project opens with."
    )]
        string? Scene = null
);

[Description("The parameters of playback/seek.")]
public sealed record RemotePlaybackSeekParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description(
        "Seconds from the scene's start; kept within the scene and moved to the frame at or before it."
    )]
        double Time
);

[Description("The parameters of playback/step.")]
public sealed record RemotePlaybackStepParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("Frames to move: forward when positive, back when negative. Playback pauses first.")]
        int Frames
);

[Description("The parameters of playback/setResolution.")]
public sealed record RemotePlaybackResolutionParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The size to render the scene at.")] RemotePlaybackResolution Resolution
);

[Description("A size the phone may render the scene at.")]
public sealed record RemotePlaybackResolutionChoice(
    [property: Description("The choice, for playback/setResolution.")] RemotePlaybackResolution Resolution,
    [property: Description("Width in pixels.")] int Width,
    [property: Description("Height in pixels.")] int Height
);

[Description(
    "The phone's playback of a project: the result of the playback methods, and the playback/changed notification."
)]
public sealed record RemotePlaybackState(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The path of the scene played.")] string Scene,
    [property: Description("The phone's playhead moves.")] bool IsPlaying,
    [property: Description(
        "The playhead, in seconds from the scene's start, when the host sent this; while playing it moves on in real time."
    )]
        double Position,
    [property: Description("The scene's length in seconds.")] double Duration,
    [property: Description("Frames per second, as a fraction such as \"30000/1001\".")] string FrameRate,
    [property: Description("The size the scene is rendered at.")] RemotePlaybackResolution Resolution,
    [property: Description("The sizes it may be rendered at.")]
        IReadOnlyList<RemotePlaybackResolutionChoice> Resolutions,
    [property: Description("The stream's quality.")] RemotePreviewQuality Quality,
    [property: Description("A stream is open (preview/offer).")] bool IsStreaming
);

[Description("An ICE server for the host's peer connection, as WebRTC's RTCIceServer.")]
public sealed record RemoteIceServer(
    [property: Description("The server's URLs, such as \"stun:stun.cloudflare.com:3478\" or \"turn:...\".")]
        IReadOnlyList<string> Urls,
    [property: Description("The user name of a TURN server.")] string? Username = null,
    [property: Description("The credential of a TURN server.")] string? Credential = null
);

[Description(
    "The parameters of preview/offer: the phone's offer for a project's stream. A new offer replaces the project's peer connection."
)]
public sealed record RemotePreviewOfferParams(
    [property: Description("The project's ID from projects/list. The project must be open (projects/open).")]
        string ProjectId,
    [property: Description(
        "Names this attempt; 1 to 64 characters. Signals for it carry it, and signals for an older attempt are dropped."
    )]
        string ConnectionId,
    [property: Description(
        "The SDP offer, with a recvonly video and audio, a negotiated DataChannel \"beutl-playback\" (ID 0) and \"beutl-control\" (ID 1)."
    )]
        string Sdp,
    [property: Description(
        "The ICE servers the host uses; none when absent, which reaches only hosts on the same network."
    )]
        IReadOnlyList<RemoteIceServer>? IceServers = null,
    [property: Description("Only a TURN relay may carry the stream: the host keeps to the relayed settings.")]
        bool RelayOnly = false,
    [property: Description("Asks for 10-bit VP9 HDR video instead of VP8.")] bool Hdr = false
);

[Description("The parameters of preview/candidate: one of the phone's ICE candidates.")]
public sealed record RemotePreviewCandidateParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The attempt's ID from preview/offer.")] string ConnectionId,
    [property: Description("The candidate line, as RTCIceCandidate.candidate.")] string Candidate,
    [property: Description("The media stream ID it belongs to; \"0\" when absent.")] string? SdpMid = null
);

[Description("The parameters of preview/setQuality.")]
public sealed record RemotePreviewQualityParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description(
        "full while the preview is shown, reduced to show it with less data (needs the \"playback.reduced\" capability), background while the picture is only a blurred backdrop."
    )]
        RemotePreviewQuality Mode
);

[Description("A signal from the host for a project's stream: the preview/signal notification.")]
public sealed record RemotePreviewSignal(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("What the signal carries.")] RemotePreviewSignalType Type,
    [property: Description("The attempt it belongs to; absent for an error about the whole stream.")]
        string? ConnectionId = null,
    [property: Description("The SDP answer, for answer.")] string? Sdp = null,
    [property: Description("The answer uses VP9 HDR video, for answer.")] bool? Hdr = null,
    [property: Description("The candidate line, for candidate.")] string? Candidate = null,
    [property: Description("The candidate's media stream ID, for candidate.")] string? SdpMid = null,
    [property: Description("The peer connection's new state, such as \"connected\" or \"failed\", for state.")]
        string? State = null,
    [property: Description("Why, for error: \"negotiation-failed\", \"hdr-unavailable\" or \"encoding-failed\".")]
        string? Message = null
);
