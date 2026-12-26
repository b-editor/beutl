using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// File transfer between a phone and the desktop (#5562). Large files move in bounded chunks: directly over the
// session when it runs on a DataChannel, or through encrypted temporary storage on Beutl Web when it runs on the
// relay. Both ends need the "files" capability.
public static class RemoteFileMethods
{
    public const string Capability = "files";

    // Request: RemoteFileUploadParams; result: RemoteFileTransfer.
    public const string UploadBegin = "files/uploadBegin";

    // Request: RemoteFileChunkParams; no result. Direct transfers only.
    public const string UploadChunk = "files/uploadChunk";

    // Request: RemoteFileFinishParams; result: RemoteFileReceived.
    public const string UploadFinish = "files/uploadFinish";

    // Request: RemoteFileDownloadParams; result: RemoteFileTransfer.
    public const string DownloadBegin = "files/downloadBegin";

    // Request: RemoteFileDownloadChunkParams; result: RemoteFileDownloadChunk. Direct transfers only.
    public const string DownloadChunk = "files/downloadChunk";

    // Request: RemoteFileFinishParams; no result.
    public const string DownloadFinish = "files/downloadFinish";
}

[JsonConverter(typeof(JsonStringEnumConverter<RemoteFileTransferMode>))]
public enum RemoteFileTransferMode
{
    // Chunks travel over the phone's current session transport (a WebRTC DataChannel).
    [JsonStringEnumMemberName("direct")]
    Direct,

    // Encrypted temporary storage on Beutl Web, deleted when received.
    [JsonStringEnumMemberName("relay")]
    Relay,
}

[Description("The parameters of files/uploadBegin.")]
public sealed record RemoteFileUploadParams(
    [property: Description("The file's name, without a directory.")] string Name,
    [property: Description("The media type, such as \"image/jpeg\".")] string MediaType,
    [property: Description("The file's size in bytes.")] long Size
);

[Description("The parameters of files/downloadBegin: the file offered by the desktop.")]
public sealed record RemoteFileDownloadParams(
    [property: Description("The offer's ID from the desktop's export or share flow.")] string OfferId
);

[Description("Where and how to transfer one file: the result of files/uploadBegin and files/downloadBegin.")]
public sealed record RemoteFileTransfer(
    [property: Description("Identifies this transfer in its chunk and finish requests.")] string TransferId,
    [property: Description("direct: chunks over the session; relay: encrypted bytes on Beutl Web at Url.")]
        RemoteFileTransferMode Mode,
    [property: Description("Base64 of the 32-byte AES-256-GCM key for a relay transfer; absent for direct.")]
        string? Key = null,
    [property: Description(
        "The Beutl Web URL for a relay transfer; the receiver deletes the encrypted object with DELETE after receipt."
    )]
        string? Url = null,
    [property: Description("The largest plaintext chunk, in bytes, in a direct chunk request or response.")]
        int ChunkSize = 0,
    [property: Description("The file's name for a download transfer.")] string? Name = null,
    [property: Description("The file's media type for a download transfer.")] string? MediaType = null,
    [property: Description("The file's size in bytes for a download transfer.")] long Size = 0
);

[Description("The parameters of files/uploadChunk: one base64 plaintext chunk at Offset.")]
public sealed record RemoteFileChunkParams(
    [property: Description("The transfer's ID.")] string TransferId,
    [property: Description("The byte offset in the file; chunks are sent in order.")] long Offset,
    [property: Description("The chunk bytes in standard base64.")] string Data
);

[Description("The parameters of files/uploadFinish and files/downloadFinish.")]
public sealed record RemoteFileFinishParams(
    [property: Description("The transfer's ID.")] string TransferId,
    [property: Description("The whole file's SHA-256 in lowercase hex; required for uploadFinish.")]
        string? Sha256 = null
);

[Description("The result of files/uploadFinish: the received file, stored on the host.")]
public sealed record RemoteFileReceived(
    [property: Description("The transfer's ID.")] string TransferId,
    [property: Description("The stored file's ID; used by desktop methods that import or attach it.")] string Id,
    [property: Description("The file's name.")] string Name,
    [property: Description("The file's media type.")] string MediaType,
    [property: Description("The file's size in bytes.")] long Size,
    [property: Description("The file's SHA-256 in lowercase hex.")] string Sha256,
    [property: Description("The file's full path on the host.")] string Path
);

[Description("The parameters of files/downloadChunk.")]
public sealed record RemoteFileDownloadChunkParams(
    [property: Description("The transfer's ID.")] string TransferId,
    [property: Description("The byte offset to read from.")] long Offset,
    [property: Description("The number of bytes to read, at most the transfer's ChunkSize.")] int Length
);

[Description("The result of files/downloadChunk: one base64 plaintext chunk.")]
public sealed record RemoteFileDownloadChunk(
    [property: Description("The chunk bytes in standard base64.")] string Data,
    [property: Description("True when no bytes follow after this chunk.")] bool Done
);
