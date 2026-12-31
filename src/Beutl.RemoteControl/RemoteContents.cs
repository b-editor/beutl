using System.Buffers;
using System.ComponentModel;

namespace Beutl.RemoteControl;

// How linked computers send each other the contents of files, such as the media of a project. Contents are known by their
// SHA-256 and not by a name: what the other computer has already is not sent, and what has arrived in part goes on where
// it stopped. These methods only agree on what is needed and on how the two computers reach each other. The contents
// travel directly between them and never through Beutl Web (RemoteContentChannel).
public static class RemoteContentMethods
{
    public const string Capability = "contents";

    // Request: RemoteContentList; result: RemoteContentNeeds.
    public const string Check = "contents/check";
    // Request: RemoteContentConnectParams; result: RemoteContentConnectResult.
    public const string Connect = "contents/connect";
    // Request: RemoteContentReceiveParams; no result. The host gets the contents from the client on the direct connection,
    // and answers once it has all of them.
    public const string Receive = "contents/receive";
}

[Description("The contents of a file, whatever its name is.")]
public sealed record RemoteContent(
    [property: Description("The SHA-256 of the contents in lowercase hex.")] string Sha256,
    [property: Description("Their size in bytes.")] long Size)
{
    internal const int HashLength = 32;
    // No drive has room for more, and the sizes of all the files of a project can still be added up.
    private const long MaxSize = 1L << 44;
    private static readonly SearchValues<char> s_hex = SearchValues.Create("0123456789abcdef");

    // Checked for whatever comes from another computer: the hash becomes a file name.
    public bool IsValid => Size is >= 0 and <= MaxSize && Sha256.Length == HashLength * 2 && !Sha256.AsSpan().ContainsAnyExcept(s_hex);
}

[Description("The parameters of contents/check: what the client is about to send.")]
public sealed record RemoteContentList(
    [property: Description("The contents, at most 1000 at a time.")] IReadOnlyList<RemoteContent> Contents)
{
    // Keeps a message below RemoteProtocol.MaxMessageBytes.
    public const int MaxCount = 1000;
}

[Description("The result of contents/check.")]
public sealed record RemoteContentNeeds(
    [property: Description("For each of the contents, in order: null when the host has them, or else how many of their bytes it does not have yet.")] IReadOnlyList<long?> Missing,
    [property: Description("How many bytes the host has room for.")] long FreeSpace);

[Description("The parameters of contents/connect. One computer listens and the other one connects to it, or both try at the same time.")]
public sealed record RemoteContentConnectParams(
    [property: Description("The IP addresses at which the client listens; absent when the host is to listen, or with an offer.")] IReadOnlyList<string>? Addresses = null,
    [property: Description("The TCP port at which the client listens.")] int Port = 0,
    [property: Description("For a WebRTC data channel in place of a TCP connection: the client's offer as SDP, with all of its candidates.")] string? Offer = null)
{
    // One with a dozen candidates has about 2000 characters.
    internal const int MaxOfferLength = 16 * 1024;
}

[Description("The result of contents/connect. A new connection takes the place of an earlier one of the same session.")]
public sealed record RemoteContentConnectResult(
    [property: Description("Names the connection: 16 random bytes in base64url.")] string Id,
    [property: Description("What both computers derive the keys of the connection from: 32 random bytes in base64url.")] string Secret,
    [property: Description("The IP addresses at which the host listens; absent when the client does, or with an answer.")] IReadOnlyList<string>? Addresses = null,
    [property: Description("The TCP port at which the host listens.")] int Port = 0,
    [property: Description("The host's answer to an offer as SDP, with all of its candidates.")] string? Answer = null);

[Description("The parameters of contents/receive.")]
public sealed record RemoteContentReceiveParams(
    [property: Description("The Id of the connection.")] string Connection,
    [property: Description("The contents that the host is to get, at most 1000 at a time.")] IReadOnlyList<RemoteContent> Contents);

[Description("The data of the error -32021: these contents are not, or no longer, what the client said.")]
public sealed record RemoteContentsChanged(
    [property: Description("The SHA-256 of each in lowercase hex.")] IReadOnlyList<string> Contents);

[Description("The data of the error -32022: the host has no room for the contents.")]
public sealed record RemoteStorageShortage(
    [property: Description("How many bytes are missing on the host.")] long Needed,
    [property: Description("How many bytes the host has room for.")] long FreeSpace);
