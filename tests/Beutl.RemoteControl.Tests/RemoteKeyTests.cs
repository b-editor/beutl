using System.Buffers.Text;
using System.Security.Cryptography;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

public sealed class RemoteKeyTests
{
    [Test]
    public void APublicKeyRoundTripsThroughItsText()
    {
        using var identity = RemoteIdentity.Create();
        var parsed = RemotePublicKey.Parse(identity.PublicKey.Value);

        Assert.That(parsed, Is.EqualTo(identity.PublicKey));
        Assert.That(parsed.Value, Has.Length.EqualTo(87), "65 bytes in unpadded base64url");
        Assert.That(
            parsed.Fingerprint,
            Is.EqualTo(Base64Url.EncodeToString(SHA256.HashData(Base64Url.DecodeFromChars(parsed.Value))))
        );
    }

    [Test]
    public void APointOffTheCurveIsRefused()
    {
        using var identity = RemoteIdentity.Create();
        byte[] point = Base64Url.DecodeFromChars(identity.PublicKey.Value);
        point[^1] ^= 1;

        Assert.That(RemotePublicKey.TryParse(Base64Url.EncodeToString(point), out _), Is.False);
    }

    [TestCase("")]
    [TestCase("AAAA")]
    [TestCase("not base64url!")]
    public void MalformedKeysAreRefused(string value)
    {
        Assert.That(RemotePublicKey.TryParse(value, out _), Is.False);
    }

    [Test]
    public void ACompressedPointIsRefused()
    {
        using var identity = RemoteIdentity.Create();
        byte[] point = Base64Url.DecodeFromChars(identity.PublicKey.Value);
        point[0] = 0x02;

        Assert.That(RemotePublicKey.TryParse(Base64Url.EncodeToString(point), out _), Is.False);
    }

    [Test]
    public void AnIdentityRoundTripsThroughPkcs8()
    {
        using var identity = RemoteIdentity.Create();
        using var restored = RemoteIdentity.ImportPkcs8(identity.ExportPkcs8());

        Assert.That(restored.PublicKey, Is.EqualTo(identity.PublicKey));
    }

    [Test]
    public void AnotherCurveIsRefused()
    {
        using var p384 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);

        Assert.Throws<CryptographicException>(() => RemoteIdentity.ImportPkcs8(p384.ExportPkcs8PrivateKey()));
    }
}
