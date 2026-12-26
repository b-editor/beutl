using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// What a transport carries: one JSON object per transport message. Only hello, welcome and reject travel in the
// clear; everything after them is a sealed frame.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(RemoteHelloFrame), "hello")]
[JsonDerivedType(typeof(RemoteWelcomeFrame), "welcome")]
[JsonDerivedType(typeof(RemoteRejectFrame), "reject")]
[JsonDerivedType(typeof(RemoteSealedFrame), "sealed")]
[Description("A frame on a transport.")]
public abstract record RemoteFrame;

[Description(
    "The client's first frame. Keys are P-256 points in uncompressed SEC1 form, written as unpadded base64url."
)]
public sealed record RemoteHelloFrame(
    [property: Description("The wire version; see RemoteProtocol.WireVersion.")] int Version,
    [property: Description("The client's long-term public key.")] string From,
    [property: Description("The host's long-term public key, so a host can tell a hello meant for another host.")]
        string To,
    [property: Description("A key pair the client creates for this connection only.")] string Ephemeral,
    [property: Description("32 random bytes in base64url.")] string Nonce
) : RemoteFrame;

[Description("The host's answer to a hello it accepts.")]
public sealed record RemoteWelcomeFrame(
    [property: Description("A key pair the host creates for this connection only.")] string Ephemeral,
    [property: Description("32 random bytes in base64url.")] string Nonce
) : RemoteFrame;

[Description("The host's answer to a hello it refuses. The host closes the transport after sending it.")]
public sealed record RemoteRejectFrame([property: Description("Why the hello was refused.")] RemoteRejectReason Reason)
    : RemoteFrame;

[JsonConverter(typeof(JsonStringEnumConverter<RemoteRejectReason>))]
public enum RemoteRejectReason
{
    // The client's key is not trusted, and the host will not ask about it.
    [JsonStringEnumMemberName("untrusted")]
    Untrusted,

    // The host is asking its user to approve the client's key. The client may try again later.
    [JsonStringEnumMemberName("approval-required")]
    ApprovalRequired,

    // The desktop is running, but control from a phone is turned off.
    [JsonStringEnumMemberName("control-off")]
    ControlOff,

    // The hello names another host's key.
    [JsonStringEnumMemberName("wrong-host")]
    WrongHost,

    // The hello uses a wire version the host does not speak.
    [JsonStringEnumMemberName("unsupported-version")]
    UnsupportedVersion,

    // The hello is malformed.
    [JsonStringEnumMemberName("invalid")]
    Invalid,
}

[Description("A session message encrypted with AES-256-GCM.")]
public sealed record RemoteSealedFrame(
    [property: Description(
        "Counts the sealed frames sent in this direction on this connection, from 0. It forms the nonce, so it never repeats, and a receiver accepts only the next value."
    )]
        long Counter,
    [property: Description("The ciphertext followed by the 16-byte tag, in base64url.")] string Data
) : RemoteFrame;

// What a sealed frame contains.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(RemoteOpenMessage), "open")]
[JsonDerivedType(typeof(RemoteOpenedMessage), "opened")]
[JsonDerivedType(typeof(RemoteDataMessage), "message")]
[JsonDerivedType(typeof(RemoteAckMessage), "ack")]
[JsonDerivedType(typeof(RemoteCloseMessage), "close")]
[Description("A message inside a sealed frame.")]
public abstract record RemoteSessionMessage;

[Description("The client's first sealed message on a connection: start a session, or resume one.")]
public sealed record RemoteOpenMessage(
    [property: Description("The session to resume. Absent to start a new session.")] RemoteResume? Resume = null
) : RemoteSessionMessage;

[Description("A session the client wants to continue on this connection.")]
public sealed record RemoteResume(
    [property: Description("The session ID the host gave in opened.")] string Session,
    [property: Description("The highest message sequence number the client has received in order.")] long Received
);

[Description("The host's answer to open.")]
public sealed record RemoteOpenedMessage(
    [property: Description("The session ID to give when resuming.")] string Session,
    [property: Description(
        "True when the requested session continues. False when the host started a new one, and the client must initialize it and fetch its state again."
    )]
        bool Resumed,
    [property: Description("The highest message sequence number the host has received in order on this session.")]
        long Received
) : RemoteSessionMessage;

[Description("One JSON-RPC 2.0 message, numbered so it can be sent again after a reconnect.")]
public sealed record RemoteDataMessage(
    [property: Description("Numbers this side's messages on the session, from 1.")] long Seq,
    [property: Description("The highest sequence number this side has received in order.")] long Ack,
    [property: Description("A JSON-RPC 2.0 request, notification or response object.")] JsonElement Body
) : RemoteSessionMessage;

[Description("Acknowledges received messages when there is nothing else to send.")]
public sealed record RemoteAckMessage(
    [property: Description("The highest sequence number this side has received in order.")] long Ack
) : RemoteSessionMessage;

[Description("Ends the session. Neither side resumes it afterwards.")]
public sealed record RemoteCloseMessage(
    [property: Description("Why the session ended, for logs.")] string? Reason = null
) : RemoteSessionMessage;

[Description("Who is on the other end, for display and logs.")]
public sealed record RemotePeerInfo(
    [property: Description("The application, such as \"Beutl\" or \"Beutl for iOS\".")] string Name,
    [property: Description("The application's version.")] string Version
);

[Description("The params of initialize, the first request a client sends on a new session.")]
public sealed record RemoteInitializeParams(
    [property: Description("The highest protocol version the client speaks.")] int ProtocolVersion,
    [property: Description("The lowest protocol version the client speaks.")] int MinProtocolVersion,
    [property: Description("The features the client supports.")] IReadOnlyList<string> Capabilities,
    [property: Description("The client application.")] RemotePeerInfo Client
);

[Description("The result of initialize. Both sides use only the version and features listed here.")]
public sealed record RemoteInitializeResult(
    [property: Description("The highest protocol version both sides speak.")] int ProtocolVersion,
    [property: Description("The features both sides support.")] IReadOnlyList<string> Capabilities,
    [property: Description("The host application.")] RemotePeerInfo Host
);

[Description("The data of an UnsupportedProtocolVersion error.")]
public sealed record RemoteVersionRange(
    [property: Description("The lowest protocol version the host speaks.")] int MinProtocolVersion,
    [property: Description("The highest protocol version the host speaks.")] int ProtocolVersion
);

[Description("The params of $/cancelRequest.")]
public sealed record RemoteCancelParams([property: Description("The id of the request to cancel.")] JsonElement Id);

[Description("The error member of a JSON-RPC 2.0 response.")]
public sealed record RemoteRpcError(
    [property: Description("See RemoteErrorCodes.")] int Code,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Data = null
);
