using System.Runtime.InteropServices;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Media;

namespace Beutl.Extensions.FFmpeg;

// Decodes one track of a preview stream, as PreviewEncoder makes it on another computer: VP8, or Opus. Serialized by the caller.
public sealed class PreviewDecoder : IDisposable
{
    private readonly FFmpegWorkerProcess _worker = FFmpegWorkerProcess.CreateForEncoding();
    private readonly SharedMemoryBuffer _buffer;
    private readonly PreviewDecoderStart _settings;
    private bool _started;

    public PreviewDecoder(bool audio)
    {
        int capacity = PreviewEncodingFormat.DecodedBytes(audio);
        _buffer = SharedMemoryBuffer.Create($"beutl-preview-{Guid.NewGuid():N}", capacity);
        _settings = new(_buffer.Name, capacity, audio);
    }

    // Starts the worker, which would hold up the first packet. Throws an FFmpegLibrariesNotFoundException without FFmpeg.
    public async Task PrepareAsync(CancellationToken cancellationToken) => _ = await StartAsync(cancellationToken).ConfigureAwait(false);

    // Null when nothing has come out of the packet.
    public async Task<Bitmap?> DecodePictureAsync(byte[] packet, CancellationToken cancellationToken)
    {
        PreviewDecodedPacket decoded = await DecodeAsync(packet, cancellationToken).ConfigureAwait(false);
        if (decoded.Width == 0) return null;

        var bitmap = new Bitmap(decoded.Width, decoded.Height, BitmapColorType.Bgra8888, BitmapAlphaType.Opaque, BitmapColorSpace.Srgb);
        Copy(bitmap.GetPixelSpan());
        return bitmap;
    }

    // Interleaved, for both channels.
    public async Task<float[]> DecodeSoundAsync(byte[] packet, CancellationToken cancellationToken)
    {
        PreviewDecodedPacket decoded = await DecodeAsync(packet, cancellationToken).ConfigureAwait(false);
        var samples = new float[decoded.Samples * PreviewEncodingFormat.AudioChannels];
        Copy(MemoryMarshal.AsBytes(samples.AsSpan()));
        return samples;
    }

    private unsafe void Copy(Span<byte> target)
    {
        byte* source = _buffer.AcquirePointer();
        try
        {
            new ReadOnlySpan<byte>(source, target.Length).CopyTo(target);
        }
        finally
        {
            _buffer.ReleasePointer();
        }
    }

    private async Task<IpcConnection> StartAsync(CancellationToken cancellationToken)
    {
        IpcConnection connection = await _worker.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        if (_started) return connection;

        var response = await connection.SendAndReceiveAsync(
            IpcMessage.Create(connection.NextId(), MessageType.StartPreviewDecoder, _settings), cancellationToken).ConfigureAwait(false);
        if (response.Type == MessageType.Error) throw new InvalidOperationException(response.Error);

        _started = true;
        // Both ends hold it by now, so a crash of either leaves nothing behind.
        _buffer.UnlinkBacking();
        return connection;
    }

    private async Task<PreviewDecodedPacket> DecodeAsync(byte[] packet, CancellationToken cancellationToken)
    {
        IpcConnection connection = await StartAsync(cancellationToken).ConfigureAwait(false);
        return await connection.RequestAsync<PreviewDecoderPacket, PreviewDecodedPacket>(
            MessageType.DecodePreviewPacket, MessageType.DecodePreviewPacketResult, new(packet), cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _worker.Dispose();
        _buffer.Dispose();
    }
}
