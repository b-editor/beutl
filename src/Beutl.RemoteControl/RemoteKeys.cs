using System.Buffers.Text;
using System.Numerics;
using System.Security.Cryptography;

namespace Beutl.RemoteControl;

// A device's public key: a P-256 point in uncompressed SEC1 form (0x04 || X || Y), written as unpadded base64url.
// The same key both identifies a device and takes part in every key agreement with it.
public sealed class RemotePublicKey : IEquatable<RemotePublicKey>
{
    internal const int PointLength = 65;

    // y^2 = x^3 - 3x + b over GF(p) (SEC 2, secp256r1).
    private static readonly BigInteger s_p = BigInteger.Parse(
        "0ffffffff00000001000000000000000000000000ffffffffffffffffffffffff",
        System.Globalization.NumberStyles.HexNumber
    );
    private static readonly BigInteger s_b = BigInteger.Parse(
        "05ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b",
        System.Globalization.NumberStyles.HexNumber
    );

    private readonly byte[] _point;

    private RemotePublicKey(byte[] point)
    {
        _point = point;
        Value = Base64Url.EncodeToString(point);
        Fingerprint = Base64Url.EncodeToString(SHA256.HashData(point));
    }

    // The base64url text sent on the wire and stored in the trust list.
    public string Value { get; }

    // SHA-256 of the point, in base64url. Shorter than the key, and what a person compares when approving a device.
    public string Fingerprint { get; }

    internal ReadOnlySpan<byte> Point => _point;

    public static RemotePublicKey Parse(string value) =>
        TryParse(value, out var key) ? key : throw new FormatException("The value is not a P-256 public key.");

    public static bool TryParse(
        string? value,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RemotePublicKey? key
    )
    {
        key = null;
        if (value is null || value.Length != Base64Url.GetEncodedLength(PointLength))
            return false;
        byte[] point = new byte[Base64Url.GetMaxDecodedLength(value.Length)];
        if (
            Base64Url.DecodeFromChars(value, point, out int consumed, out int written)
                != System.Buffers.OperationStatus.Done
            || consumed != value.Length
            || written != PointLength
        )
            return false;
        return TryCreate(point.AsSpan(0, PointLength), out key);
    }

    internal static bool TryCreate(
        ReadOnlySpan<byte> point,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RemotePublicKey? key
    )
    {
        key = null;
        // A point that is not on the curve could leak the private key through the shared secret (an invalid-curve
        // attack), so check it here rather than relying on each platform's import.
        if (point.Length != PointLength || point[0] != 0x04)
            return false;
        var x = new BigInteger(point.Slice(1, 32), isUnsigned: true, isBigEndian: true);
        var y = new BigInteger(point.Slice(33, 32), isUnsigned: true, isBigEndian: true);
        if (x >= s_p || y >= s_p)
            return false;
        BigInteger left = BigInteger.ModPow(y, 2, s_p);
        BigInteger right = ((BigInteger.ModPow(x, 3, s_p) - 3 * x + s_b) % s_p + s_p) % s_p;
        if (left != right)
            return false;
        key = new RemotePublicKey(point.ToArray());
        return true;
    }

    internal static RemotePublicKey FromKey(ECDiffieHellman key)
    {
        ECParameters parameters = key.ExportParameters(false);
        byte[] point = new byte[PointLength];
        point[0] = 0x04;
        parameters.Q.X!.CopyTo(point, 1);
        parameters.Q.Y!.CopyTo(point, 33);
        return new RemotePublicKey(point);
    }

    internal ECDiffieHellman CreateKey()
    {
        return ECDiffieHellman.Create(
            new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = _point[1..33], Y = _point[33..] },
            }
        );
    }

    public bool Equals(RemotePublicKey? other) => other is not null && _point.AsSpan().SequenceEqual(other._point);

    public override bool Equals(object? obj) => obj is RemotePublicKey other && Equals(other);

    public override int GetHashCode() => Fingerprint.GetHashCode(StringComparison.Ordinal);

    public override string ToString() => Value;
}

// A device's own key pair. The private key never leaves the device; the caller stores it with ExportPkcs8 and
// restores it with ImportPkcs8.
public sealed class RemoteIdentity : IDisposable
{
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private readonly ECDiffieHellman _key;

    private RemoteIdentity(ECDiffieHellman key)
    {
        _key = key;
        PublicKey = RemotePublicKey.FromKey(key);
    }

    public RemotePublicKey PublicKey { get; }

    public static RemoteIdentity Create() => new(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256));

    public static RemoteIdentity ImportPkcs8(ReadOnlySpan<byte> pkcs8)
    {
        var key = ECDiffieHellman.Create();
        try
        {
            key.ImportPkcs8PrivateKey(pkcs8, out _);
            if (key.ExportParameters(false).Curve.Oid?.Value != P256Oid)
                throw new CryptographicException("The key is not a P-256 key.");
            return new RemoteIdentity(key);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    public byte[] ExportPkcs8() => _key.ExportPkcs8PrivateKey();

    // The raw X coordinate of the shared point, as every platform's ECDH returns it.
    internal byte[] Agree(RemotePublicKey other) => RemoteHandshake.Agree(_key, other);

    public void Dispose() => _key.Dispose();
}
