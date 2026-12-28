using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Beutl.RemoteControl;

public sealed class RemoteProtocolException(string message, Exception? innerException = null)
    : Exception(message, innerException);

// The key exchange. Both sides mix three P-256 agreements, like Noise KK:
//   ee = DH(client ephemeral, host ephemeral)  gives forward secrecy,
//   es = DH(client ephemeral, host static)     only the real host can compute it,
//   se = DH(client static, host ephemeral)     only the real client can compute it.
// A peer that holds neither long-term private key derives different keys, so its first sealed frame fails to open.
internal static class RemoteHandshake
{
    private const int NonceLength = 32;
    // Without I, L, O and U, which are easily read as another character.
    private const string CodeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int CodeLength = 16;
    private static readonly byte[] s_info = Encoding.UTF8.GetBytes(RemoteProtocol.KeyLabel + " keys");
    private static readonly byte[] s_codeLabel = Encoding.UTF8.GetBytes(RemoteProtocol.KeyLabel + " code");

    internal sealed class ClientState(RemoteIdentity identity, RemotePublicKey host, ECDiffieHellman ephemeral,
        RemotePublicKey ephemeralKey, byte[] nonce) : IDisposable
    {
        internal RemoteIdentity Identity { get; } = identity;
        internal RemotePublicKey Host { get; } = host;
        internal ECDiffieHellman Ephemeral { get; } = ephemeral;
        internal RemotePublicKey EphemeralKey { get; } = ephemeralKey;
        internal byte[] Nonce { get; } = nonce;

        public void Dispose() => Ephemeral.Dispose();
    }

    internal static (RemoteHelloFrame Hello, ClientState State) CreateHello(RemoteIdentity identity, RemotePublicKey host)
    {
        var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephemeralKey = RemotePublicKey.FromKey(ephemeral);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var hello = new RemoteHelloFrame(RemoteProtocol.WireVersion, identity.PublicKey.Value, host.Value,
            ephemeralKey.Value, Base64Url.EncodeToString(nonce));
        return (hello, new ClientState(identity, host, ephemeral, ephemeralKey, nonce));
    }

    internal static RemoteCipher CompleteClient(ClientState state, RemoteWelcomeFrame welcome)
    {
        if (!RemotePublicKey.TryParse(welcome.Ephemeral, out var hostEphemeral) || !TryReadNonce(welcome.Nonce, out byte[]? hostNonce))
            throw new RemoteProtocolException("The welcome is malformed.");

        byte[] ee = Agree(state.Ephemeral, hostEphemeral);
        byte[] es = Agree(state.Ephemeral, state.Host);
        byte[] se = state.Identity.Agree(hostEphemeral);
        byte[] transcript = Transcript(state.Identity.PublicKey, state.Host, state.EphemeralKey, hostEphemeral, state.Nonce, hostNonce);
        return Derive(transcript, ee, es, se, isHost: false);
    }

    // Validates the hello's keys; the caller has already checked the version, the host key and trust.
    internal static (RemoteWelcomeFrame Welcome, RemoteCipher Cipher) AcceptHello(RemoteIdentity host, RemotePublicKey client,
        RemoteHelloFrame hello)
    {
        if (!RemotePublicKey.TryParse(hello.Ephemeral, out var clientEphemeral) || !TryReadNonce(hello.Nonce, out byte[]? clientNonce))
            throw new RemoteProtocolException("The hello is malformed.");

        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephemeralKey = RemotePublicKey.FromKey(ephemeral);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);

        byte[] ee = Agree(ephemeral, clientEphemeral);
        byte[] es = host.Agree(clientEphemeral);
        byte[] se = Agree(ephemeral, client);
        byte[] transcript = Transcript(client, host.PublicKey, clientEphemeral, ephemeralKey, clientNonce, nonce);
        var welcome = new RemoteWelcomeFrame(ephemeralKey.Value, Base64Url.EncodeToString(nonce));
        return (welcome, Derive(transcript, ee, es, se, isHost: true));
    }

    internal static bool IsValidNonce(string? value) => TryReadNonce(value, out _);

    private static bool TryReadNonce(string? value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? nonce)
    {
        nonce = null;
        if (value is null || value.Length != Base64Url.GetEncodedLength(NonceLength)) return false;
        byte[] buffer = new byte[NonceLength];
        if (Base64Url.DecodeFromChars(value, buffer, out _, out int written) != System.Buffers.OperationStatus.Done
            || written != NonceLength)
            return false;
        nonce = buffer;
        return true;
    }

    internal static byte[] Agree(ECDiffieHellman own, RemotePublicKey other)
    {
        using ECDiffieHellman key = other.CreateKey();
        return own.DeriveRawSecretAgreement(key.PublicKey);
    }

    // SHA-256 over the label, a zero byte, then every public value in a fixed order.
    private static byte[] Transcript(RemotePublicKey clientStatic, RemotePublicKey hostStatic, RemotePublicKey clientEphemeral,
        RemotePublicKey hostEphemeral, byte[] clientNonce, byte[] hostNonce)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(RemoteProtocol.KeyLabel));
        hash.AppendData([0]);
        hash.AppendData(clientStatic.Point);
        hash.AppendData(hostStatic.Point);
        hash.AppendData(clientEphemeral.Point);
        hash.AppendData(hostEphemeral.Point);
        hash.AppendData(clientNonce);
        hash.AppendData(hostNonce);
        return hash.GetHashAndReset();
    }

    // What the users of both devices compare: 80 bits of a hash of the transcript, as "7KQF 2MXA 9RTB C4WE". Someone
    // between the two has a handshake of its own with each, so the two codes differ; making them equal would take 2^80
    // attempts while the handshake runs.
    internal static string VerificationCode(ReadOnlySpan<byte> transcript)
    {
        byte[] hash = SHA256.HashData([.. s_codeLabel, 0, .. transcript]);
        var code = new StringBuilder(CodeLength + CodeLength / 4);
        for (int i = 0; i < CodeLength; i++)
        {
            if (i > 0 && i % 4 == 0) code.Append(' ');
            int bit = i * 5;
            int pair = (hash[bit / 8] << 8) | hash[bit / 8 + 1];
            code.Append(CodeAlphabet[(pair >> (11 - bit % 8)) & 0x1F]);
        }
        return code.ToString();
    }

    // HKDF-SHA256 over ee || es || se, salted with the transcript. The first 32 bytes key client-to-host frames and
    // the next 32 host-to-client frames.
    private static RemoteCipher Derive(byte[] transcript, byte[] ee, byte[] es, byte[] se, bool isHost)
    {
        byte[] ikm = [.. ee, .. es, .. se];
        byte[] okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 64, transcript, s_info);
        try
        {
            byte[] clientToHost = okm[..32];
            byte[] hostToClient = okm[32..];
            return isHost
                ? new RemoteCipher(send: hostToClient, receive: clientToHost, transcript)
                : new RemoteCipher(send: clientToHost, receive: hostToClient, transcript);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
            CryptographicOperations.ZeroMemory(okm);
            CryptographicOperations.ZeroMemory(ee);
            CryptographicOperations.ZeroMemory(es);
            CryptographicOperations.ZeroMemory(se);
        }
    }
}

// AES-256-GCM with a 16-byte tag. The 12-byte nonce is four zero bytes then the frame counter as a big-endian
// 64-bit integer; the associated data is the handshake transcript, which ties every frame to this connection.
internal sealed class RemoteCipher : IDisposable
{
    private const int TagLength = 16;
    private const int NonceLength = 12;
    private readonly AesGcm _send;
    private readonly AesGcm _receive;
    private readonly byte[] _transcript;
    private long _sendCounter;
    private long _receiveCounter;

    internal RemoteCipher(byte[] send, byte[] receive, byte[] transcript)
    {
        _send = new AesGcm(send, TagLength);
        _receive = new AesGcm(receive, TagLength);
        _transcript = transcript;
        CryptographicOperations.ZeroMemory(send);
        CryptographicOperations.ZeroMemory(receive);
    }

    // See RemoteHandshake.VerificationCode.
    internal string VerificationCode => RemoteHandshake.VerificationCode(_transcript);

    // Not thread-safe: one writer seals and one reader opens.
    internal RemoteSealedFrame Seal(RemoteSessionMessage message)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(message, RemoteJson.Options);
        byte[] output = new byte[plaintext.Length + TagLength];
        long counter = _sendCounter++;
        Span<byte> nonce = stackalloc byte[NonceLength];
        WriteNonce(nonce, counter);
        _send.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), _transcript);
        return new RemoteSealedFrame(counter, Base64Url.EncodeToString(output));
    }

    internal RemoteSessionMessage Open(RemoteSealedFrame frame)
    {
        if (frame.Counter != _receiveCounter)
            throw new RemoteProtocolException($"Expected sealed frame {_receiveCounter}, got {frame.Counter}.");
        byte[] input;
        try { input = Base64Url.DecodeFromChars(frame.Data); }
        catch (FormatException ex) { throw new RemoteProtocolException("A sealed frame is not base64url.", ex); }
        if (input.Length < TagLength) throw new RemoteProtocolException("A sealed frame is too short.");

        byte[] plaintext = new byte[input.Length - TagLength];
        Span<byte> nonce = stackalloc byte[NonceLength];
        WriteNonce(nonce, frame.Counter);
        try
        {
            _receive.Decrypt(nonce, input.AsSpan(0, plaintext.Length), input.AsSpan(plaintext.Length), plaintext, _transcript);
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new RemoteProtocolException("A sealed frame failed authentication.", ex);
        }
        _receiveCounter++;
        try
        {
            return JsonSerializer.Deserialize<RemoteSessionMessage>(plaintext, RemoteJson.Options)
                ?? throw new RemoteProtocolException("A sealed frame is empty.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new RemoteProtocolException("A sealed frame holds an unknown message.", ex);
        }
    }

    private static void WriteNonce(Span<byte> nonce, long counter)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], counter);
    }

    public void Dispose()
    {
        _send.Dispose();
        _receive.Dispose();
    }
}
