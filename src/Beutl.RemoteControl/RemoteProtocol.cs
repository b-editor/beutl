namespace Beutl.RemoteControl;

// Versions and limits shared by both ends. docs/remote-control/README.md is the specification; keep the two in step.
public static class RemoteProtocol
{
    // The framing and key exchange. A peer that sees another wire version in a hello rejects it, because the two
    // could not derive the same keys.
    public const int WireVersion = 1;

    // The methods and messages carried over the secure channel. Peers agree on the highest version both support
    // during initialize, so an older app keeps working with a newer desktop and the other way round.
    public const int ProtocolVersion = 1;
    public const int MinimumProtocolVersion = 1;

    // Mixed into the transcript and the key derivation so these keys can never match another protocol's.
    internal const string KeyLabel = "beutl-remote/1";

    // The largest JSON-RPC message, in UTF-8 bytes. Sealed and wrapped for the relay, it stays under the 256 KiB a
    // WebRTC DataChannel message may have. Methods page or split anything larger.
    public const int MaxMessageBytes = 128 * 1024;

    // The method a client calls first on a new session, and the notification that cancels a request.
    public const string InitializeMethod = "initialize";
    public const string CancelRequestMethod = "$/cancelRequest";
}

// JSON-RPC 2.0 error codes. The range -32000 to -32099 is reserved by the specification for implementations.
public static class RemoteErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;

    // A method other than initialize arrived before the session was initialized.
    public const int NotInitialized = -32002;
    // The peers have no protocol version in common.
    public const int UnsupportedProtocolVersion = -32003;
    // The method needs a capability that was not negotiated.
    public const int CapabilityNotNegotiated = -32004;
    // The caller cancelled the request.
    public const int RequestCancelled = -32800;

    // Errors of the methods on top of the channel start at -32010.
    // The project ID is not one the host lists.
    public const int ProjectNotFound = -32010;
    // The project has no thumbnail.
    public const int ThumbnailNotFound = -32011;
    // The project file no longer exists.
    public const int ProjectFileMissing = -32012;
    // Another window on the host has the project, or is opening it.
    public const int ProjectOpenElsewhere = -32013;
    // The host could not read the project; its window shows why.
    public const int ProjectUnreadable = -32014;
    // The host has no window to load the project in.
    public const int ProjectHostUnavailable = -32015;
    // The thread, or the tool call, is not in the project.
    public const int ThreadNotFound = -32016;
    // The project is not loaded on the host; open it with projects/open first.
    public const int ProjectNotOpen = -32017;
    // The request waits for no answer: it was answered already, on the host or by another phone, or its turn ended.
    public const int RequestNotPending = -32018;
    // The thread is busy with something that cannot wait for a message, such as a change of its settings.
    public const int ThreadBusy = -32019;
    // The user of the other computer did not allow the link.
    public const int LinkDenied = -32020;
    // Contents that the other computer was to get are not, or no longer, what they were said to be.
    public const int ContentsChanged = -32021;
    // The drive has no room for the contents.
    public const int StorageFull = -32022;
    // There is no direct connection between the two computers, or it has ended.
    public const int NoDirectConnection = -32023;
    // The host has no export with the ID, as after it was restarted or once a day has passed.
    public const int ExportNotFound = -32024;
}
