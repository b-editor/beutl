using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;

namespace Beutl.Extensions.FFmpeg;

public sealed class PreviewEncoder : IDisposable
{
    private readonly FFmpegWorkerProcess _worker = FFmpegWorkerProcess.CreateForEncoding();
    private readonly SharedMemoryBuffer _buffer;
    private readonly PreviewEncoderStart _settings;
    private bool _started;

    public PreviewEncoder(int width, int height, bool hdr, bool audio = false, bool relayed = true, bool background = false)
    {
        int capacity = PreviewEncodingFormat.BufferBytes(width, height, hdr, audio);
        _buffer = SharedMemoryBuffer.Create($"beutl-preview-{Guid.NewGuid():N}", capacity);
        _settings = new(_buffer.Name, capacity, width, height, hdr, audio, relayed, background);
    }

    // The name the worker opens the buffer by; the host removes it once the worker has.
    internal string BufferName => _buffer.Name;

    public bool Relayed => _settings.Relayed;

    public bool Background => _settings.Background;

    // Serialized by the caller; the worker consumes the buffer before acknowledging each request.
    public async Task<Task<byte[]>> BeginEncodeAsync(ReadOnlyMemory<byte> pixels, bool keyFrame, CancellationToken ct)
    {
        var connection = await _worker.EnsureStartedAsync(ct).ConfigureAwait(false);
        if (!_started)
        {
            var response = await connection.SendAndReceiveAsync(
                IpcMessage.Create(connection.NextId(), MessageType.StartPreviewEncoder, _settings), ct).ConfigureAwait(false);
            if (response.Type == MessageType.Error) throw new InvalidOperationException(response.Error);
            _started = true;
            // The worker opened the buffer before it answered, so both ends hold it: remove its name, and a crash of
            // either leaves nothing behind.
            _buffer.UnlinkBacking();
        }
        if (pixels.Length != _buffer.Capacity) throw new ArgumentException("Unexpected preview frame size.", nameof(pixels));
        _buffer.Write(pixels.Span);
        return RequestPacketAsync(connection, keyFrame, ct);
    }

    public async Task<byte[]> EncodeAsync(ReadOnlyMemory<byte> pixels, bool keyFrame, CancellationToken ct)
        => await (await BeginEncodeAsync(pixels, keyFrame, ct).ConfigureAwait(false)).ConfigureAwait(false);

    private static async Task<byte[]> RequestPacketAsync(IpcConnection connection, bool keyFrame, CancellationToken ct)
    {
        var packet = await connection.RequestAsync<PreviewEncoderFrame, PreviewEncodedPacket>(
            MessageType.EncodePreviewFrame, MessageType.EncodePreviewFrameResult, new(keyFrame), ct).ConfigureAwait(false);
        return packet.Data;
    }

    public void Dispose()
    {
        _worker.Dispose();
        _buffer.Dispose();
    }
}
