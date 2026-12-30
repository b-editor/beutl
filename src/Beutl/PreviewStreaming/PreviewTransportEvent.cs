namespace Beutl.PreviewStreaming;

internal enum PreviewTransportEventKind
{
    Error,
    // These values match the callback kinds in native/libdatachannel/preview.cpp.
    // The description of this end: the answer, or the offer of a PreviewConnection.
    Answer = 1,
    Candidate = 2,
    State = 3,
    KeyFrame = 4,
    PlaybackReady = 5,
    // A text frame on the beutl-control DataChannel, and that channel closing.
    ControlMessage = 6,
    ControlClosed = 7
}

internal readonly record struct PreviewTransportEvent(
    PreviewTransportEventKind Kind, string Id, string ConnectionId, bool Hdr, string Value, string Mid = "");
