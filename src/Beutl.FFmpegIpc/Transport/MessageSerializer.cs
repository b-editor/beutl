using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using Beutl.FFmpegIpc.Protocol;

namespace Beutl.FFmpegIpc.Transport;

/// <summary>
/// 長さプレフィックス付きJSON over Stream のメッセージシリアライザ。
/// Format: [4 bytes: length (int32 LE)] [N bytes: UTF-8 JSON]
/// </summary>
public static class MessageSerializer
{
    private const int LengthPrefixSize = 4;
    private const int DefaultBufferSize = 512;
    private const int MaxMessageSize = 64 * 1024 * 1024; // 64MB

    [ThreadStatic]
    private static WriterCache? t_writerCache;

    public static ValueTask WriteMessageAsync(Stream stream, IpcMessage message, CancellationToken ct = default)
    {
        (byte[] sendBuf, int totalLength) = SerializeWithLengthPrefix(message);
        try
        {
            ValueTask writeTask = stream.WriteAsync(sendBuf.AsMemory(0, totalLength), ct);
            if (writeTask.IsCompletedSuccessfully)
            {
                writeTask.GetAwaiter().GetResult();
                ArrayPool<byte>.Shared.Return(sendBuf);
                return ValueTask.CompletedTask;
            }

            return FinishWriteAsync(writeTask, sendBuf);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(sendBuf);
            throw;
        }
    }

    private static async ValueTask FinishWriteAsync(ValueTask writeTask, byte[] sendBuf)
    {
        try
        {
            await writeTask.ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sendBuf);
        }
    }

    private static (byte[] Buffer, int TotalLength) SerializeWithLengthPrefix(IpcMessage message)
    {
        WriterCache? cache = t_writerCache;
        t_writerCache = null;
        cache ??= new WriterCache();

        cache.BufferWriter.Initialize();
        try
        {
            cache.JsonWriter.Reset(cache.BufferWriter);
            message.WriteTo(cache.JsonWriter);
            cache.JsonWriter.Flush();
            (byte[] sendBuf, int totalLength) = cache.BufferWriter.DetachBuffer();

            // Return the reusable writer pair to TLS only after clean serialization with no buffer attached.
            t_writerCache = cache;

            int jsonLength = totalLength - LengthPrefixSize;
            if (jsonLength > MaxMessageSize)
            {
                ArrayPool<byte>.Shared.Return(sendBuf);
                throw new InvalidOperationException(
                    $"Message too large to send: {jsonLength} bytes (max {MaxMessageSize})");
            }

            BinaryPrimitives.WriteInt32LittleEndian(sendBuf, jsonLength);
            return (sendBuf, totalLength);
        }
        catch
        {
            cache.BufferWriter.Abort();
            throw;
        }
    }

    public static async ValueTask<IpcMessage?> ReadMessageAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
        try
        {
            int bytesRead = await stream.ReadAtLeastAsync(
                buf.AsMemory(0, LengthPrefixSize), LengthPrefixSize, throwOnEndOfStream: false, ct)
                .ConfigureAwait(false);
            if (bytesRead < LengthPrefixSize)
                return null;

            int length = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, LengthPrefixSize));
            if (length <= 0 || length > MaxMessageSize)
                throw new InvalidOperationException($"Invalid message length: {length}");

            if (length <= buf.Length)
            {
                bytesRead = await stream.ReadAtLeastAsync(
                    buf.AsMemory(0, length), length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                if (bytesRead < length)
                    return null;

                return JsonSerializer.Deserialize(
                    buf.AsSpan(0, length), IpcJsonContext.Default.IpcMessage);
            }

            byte[] largeBuf = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                bytesRead = await stream.ReadAtLeastAsync(
                    largeBuf.AsMemory(0, length), length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                if (bytesRead < length)
                    return null;

                return JsonSerializer.Deserialize(
                    largeBuf.AsSpan(0, length), IpcJsonContext.Default.IpcMessage);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(largeBuf);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private sealed class WriterCache
    {
        public readonly PooledPrefixBufferWriter BufferWriter = new();
        public readonly Utf8JsonWriter JsonWriter;

        public WriterCache()
        {
            JsonWriter = new Utf8JsonWriter(BufferWriter);
        }
    }

    private sealed class PooledPrefixBufferWriter : IBufferWriter<byte>
    {
        private byte[]? _buffer;
        private int _written;

        public void Initialize()
        {
            _buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
            _written = LengthPrefixSize;
        }

        public void Advance(int count)
        {
            if (count < 0 || _buffer is null || _written + count > _buffer.Length)
                throw new InvalidOperationException("Invalid buffer advance.");
            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_written);
        }

        public (byte[] Buffer, int TotalLength) DetachBuffer()
        {
            byte[] buffer = _buffer ?? throw new InvalidOperationException("Buffer writer is not initialized.");
            int totalLength = _written;
            _buffer = null;
            _written = 0;
            return (buffer, totalLength);
        }

        public void Abort()
        {
            if (_buffer is { } buffer)
            {
                _buffer = null;
                _written = 0;
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private void EnsureCapacity(int sizeHint)
        {
            byte[] buffer = _buffer ?? throw new InvalidOperationException("Buffer writer is not initialized.");
            int required = Math.Max(sizeHint, 1);
            if (buffer.Length - _written >= required)
                return;

            int minNewSize = checked(_written + required);
            long doubled = (long)buffer.Length * 2;
            int newSize = (int)Math.Min(Math.Max(minNewSize, doubled), Array.MaxLength);
            byte[] newBuffer = ArrayPool<byte>.Shared.Rent(newSize);
            Buffer.BlockCopy(buffer, 0, newBuffer, 0, _written);
            _buffer = newBuffer;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
