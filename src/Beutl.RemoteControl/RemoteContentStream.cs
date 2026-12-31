using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Beutl.RemoteControl;

internal enum RemoteContentRecord : byte
{
    // The first record of each side. It shows that the side knows the secret.
    Ready = 1,
    // Asks for contents: the hash (32 bytes), how many bytes are there already (8), and the size of all (8).
    Get = 2,
    // The next bytes of the oldest contents that were asked for and have not ended.
    Data = 3,
    // The oldest contents that were asked for end here: the other side does not have them, or not in full.
    Missing = 4,
}

// Names a direct connection and lets each side show that it is the right one. The host makes both parts anew for every
// attempt and the client gets them over the session, which has authenticated both computers.
internal sealed record RemoteContentSecret(byte[] Id, byte[] Key)
{
    internal const int IdLength = 16;
    internal const int KeyLength = 32;

    internal static RemoteContentSecret Create()
        => new(RandomNumberGenerator.GetBytes(IdLength), RandomNumberGenerator.GetBytes(KeyLength));
}

// A direct connection between two computers: typed records, each sealed with AES-256-GCM.
//
//   dialer   -> "beutl-contents/1" (16 bytes), the ID (16), a nonce (16)
//   listener -> a nonce (16)
//   keys      = HKDF-SHA256(ikm = secret, salt = ID || dialer's nonce || listener's nonce, info = "beutl-remote/1 contents", 64)
//               the first 32 bytes seal what the client sends, the next 32 what the host sends
//   record    = length of the rest (4 bytes, big-endian), ciphertext, tag (16)
//               its plaintext is the type (1 byte) and then the payload; its nonce is four zero bytes and the number of the
//               record in that direction as a big-endian 64-bit integer
//
// The nonces give every connection keys of its own, also when a computer is dialed at several addresses at once.
internal sealed class RemoteContentStream : IAsyncDisposable
{
    internal const int MaxPayload = 256 * 1024;
    internal const int PreambleLength = 48;
    private const int NonceLength = 16;
    private const int TagLength = 16;
    private const int HeaderLength = 4;
    private const int MaxRecord = 1 + MaxPayload + TagLength;
    private static readonly byte[] s_magic = Encoding.ASCII.GetBytes("beutl-contents/1");
    private static readonly byte[] s_info = Encoding.UTF8.GetBytes(RemoteProtocol.KeyLabel + " contents");

    private readonly Stream _stream;
    private readonly AesGcm _send;
    private readonly AesGcm _receive;
    private readonly SemaphoreSlim _sendGate = new(1);
    private readonly byte[] _sendPlaintext = new byte[1 + MaxPayload];
    private readonly byte[] _sendRecord = new byte[HeaderLength + MaxRecord];
    private readonly byte[] _receivePlaintext = new byte[1 + MaxPayload];
    private readonly byte[] _receiveRecord = new byte[MaxRecord];
    private ulong _sent;
    private ulong _received;
    private int _disposed;

    private RemoteContentStream(Stream stream, byte[] send, byte[] receive)
    {
        _stream = stream;
        _send = new AesGcm(send, TagLength);
        _receive = new AesGcm(receive, TagLength);
    }

    // How many bits a second the network can carry that the connection goes through here, or null when that is not known.
    internal long? LinkSpeed { get; set; }

    // The side that connected to the other one. Takes ownership of the stream, also when it fails.
    internal static async Task<RemoteContentStream> DialAsync(Stream stream, RemoteContentSecret secret, bool isHost,
        CancellationToken cancellationToken)
    {
        try
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
            await stream.WriteAsync((byte[])[.. s_magic, .. secret.Id, .. nonce], cancellationToken).ConfigureAwait(false);
            byte[] other = new byte[NonceLength];
            await stream.ReadExactlyAsync(other, cancellationToken).ConfigureAwait(false);
            return Create(stream, secret, nonce, other, isHost);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // The side that the other one connected to, which can be anyone who found the port.
    internal static async Task<RemoteContentStream> AcceptAsync(Stream stream, RemoteContentSecret secret, bool isHost,
        CancellationToken cancellationToken)
    {
        try
        {
            byte[] preamble = new byte[PreambleLength];
            await stream.ReadExactlyAsync(preamble, cancellationToken).ConfigureAwait(false);
            if (!preamble.AsSpan(0, s_magic.Length).SequenceEqual(s_magic)
                || !preamble.AsSpan(s_magic.Length, RemoteContentSecret.IdLength).SequenceEqual(secret.Id))
                throw new RemoteProtocolException("The connection is not from the other computer.");
            byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
            await stream.WriteAsync(nonce, cancellationToken).ConfigureAwait(false);
            return Create(stream, secret, preamble[^NonceLength..], nonce, isHost);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static RemoteContentStream Create(Stream stream, RemoteContentSecret secret, byte[] dialer, byte[] listener, bool isHost)
    {
        byte[] keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret.Key, 64, [.. secret.Id, .. dialer, .. listener], s_info);
        byte[] client = keys[..32];
        byte[] host = keys[32..];
        try { return isHost ? new RemoteContentStream(stream, host, client) : new RemoteContentStream(stream, client, host); }
        finally
        {
            CryptographicOperations.ZeroMemory(keys);
            CryptographicOperations.ZeroMemory(client);
            CryptographicOperations.ZeroMemory(host);
        }
    }

    // A record that was sent in part cannot be followed by another one, so cancelling ends the connection.
    internal async ValueTask SendAsync(RemoteContentRecord type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int length = Seal(type, payload.Span);
            await _stream.WriteAsync(_sendRecord.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally { _sendGate.Release(); }
    }

    private int Seal(RemoteContentRecord type, ReadOnlySpan<byte> payload)
    {
        Span<byte> plaintext = _sendPlaintext.AsSpan(0, 1 + payload.Length);
        plaintext[0] = (byte)type;
        payload.CopyTo(plaintext[1..]);
        BinaryPrimitives.WriteInt32BigEndian(_sendRecord, plaintext.Length + TagLength);
        Span<byte> nonce = stackalloc byte[AesGcm.NonceByteSizes.MaxSize];
        WriteNonce(nonce, _sent++);
        _send.Encrypt(nonce, plaintext, _sendRecord.AsSpan(HeaderLength, plaintext.Length),
            _sendRecord.AsSpan(HeaderLength + plaintext.Length, TagLength));
        return HeaderLength + plaintext.Length + TagLength;
    }

    // One reader at a time. The payload stays as it is until the next call. Null once the other side has ended the
    // connection between two records.
    internal async ValueTask<(RemoteContentRecord Type, ReadOnlyMemory<byte> Payload)?> ReceiveAsync(CancellationToken cancellationToken)
    {
        int read = await _stream.ReadAtLeastAsync(_receiveRecord.AsMemory(0, HeaderLength), HeaderLength, throwOnEndOfStream: false,
            cancellationToken).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < HeaderLength) throw new EndOfStreamException("The connection ended within a record.");
        int length = BinaryPrimitives.ReadInt32BigEndian(_receiveRecord);
        if (length is < 1 + TagLength or > MaxRecord) throw new RemoteProtocolException("A record has an impossible length.");
        await _stream.ReadExactlyAsync(_receiveRecord.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        Open(length);
        return ((RemoteContentRecord)_receivePlaintext[0], _receivePlaintext.AsMemory(1, length - TagLength - 1));
    }

    private void Open(int length)
    {
        int size = length - TagLength;
        Span<byte> nonce = stackalloc byte[AesGcm.NonceByteSizes.MaxSize];
        WriteNonce(nonce, _received);
        try
        {
            _receive.Decrypt(nonce, _receiveRecord.AsSpan(0, size), _receiveRecord.AsSpan(size, TagLength), _receivePlaintext.AsSpan(0, size));
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new RemoteProtocolException("A record failed authentication.", ex);
        }
        _received++;
    }

    private static void WriteNonce(Span<byte> nonce, ulong number)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], number);
    }

    // Ends what is still being sent. Nothing may be receiving any more.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _stream.DisposeAsync().ConfigureAwait(false);
        await _sendGate.WaitAsync().ConfigureAwait(false);
        _send.Dispose();
        _receive.Dispose();
    }
}
