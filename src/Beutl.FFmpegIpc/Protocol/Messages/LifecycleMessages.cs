namespace Beutl.FFmpegIpc.Protocol.Messages;

public sealed class HandshakeMessage
{
    /// <summary>
    /// IPCプロトコルバージョン。ホストとWorkerで一致しない場合はエラーとする。
    /// </summary>
    public int ProtocolVersion { get; set; } = ProtocolConstants.CurrentVersion;

    /// <summary>
    /// The version of the FFmpeg that the worker has loaded, as FFmpeg writes it: <c>8.1.3</c> or <c>n8.1.4-45-gf8dfad3613</c>.
    /// Null from a worker that loads none.
    /// </summary>
    public string? LibraryVersion { get; set; }

    /// <summary>The folder that the worker has loaded FFmpeg from.</summary>
    public string? LibraryDirectory { get; set; }
}

public static class ProtocolConstants
{
    public const int CurrentVersion = 1;
}
