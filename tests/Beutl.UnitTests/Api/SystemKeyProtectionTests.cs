using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Beutl.Api.Services.KeyProtection;

namespace Beutl.UnitTests.Api;

// What the operating systems and the computers do themselves. DeviceKeyProtectorTests and ChipKeysTests cover the rest on any
// system.
[TestFixture]
public class SystemKeyProtectionTests
{
    private const string StoreName = "Beutl test";

    private static readonly byte[] s_data = Encoding.UTF8.GetBytes("the private key");

    [Test]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void Dpapi_gives_back_what_it_encrypted()
    {
        byte[] encrypted = new DpapiKeyCipher().Encrypt(s_data);

        Assert.Multiple(() =>
        {
            Assert.That(Encoding.Latin1.GetString(encrypted), Does.Not.Contain("private"));
            Assert.That(new DpapiKeyCipher().Decrypt(encrypted), Is.EqualTo(s_data));
        });
    }

    [Test]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void The_TPM_signs_and_keeps_the_private_key() => AssertSignsAndKeepsThePrivateKey(new Tpm());

    [Test]
    [Platform("MacOSX")]
    [SupportedOSPlatform("macos")]
    public void The_Secure_Enclave_signs_and_keeps_the_private_key() =>
        AssertSignsAndKeepsThePrivateKey(new SecureEnclave());

    [Test]
    [Explicit("Adds an item to your login keychain and removes it.")]
    [Platform("MacOSX")]
    [SupportedOSPlatform("macos")]
    public void The_keychain_keeps_the_first_secret_stored()
    {
        RemoveKeychainItem();
        try
        {
            AssertKeepsTheFirstSecret(() => new MacOSKeychain(StoreName));
        }
        finally
        {
            RemoveKeychainItem();
        }

        static void RemoveKeychainItem()
        {
            using Process security = Process.Start(
                new ProcessStartInfo("/usr/bin/security", ["delete-generic-password", "-s", StoreName])
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            )!;
            security.WaitForExit();
        }
    }

    [Test]
    [Explicit("Needs a desktop session, and leaves an entry named \"Beutl test\" in its keyring.")]
    [Platform("Linux")]
    [SupportedOSPlatform("linux")]
    public void The_keyring_keeps_the_first_secret_stored() =>
        AssertKeepsTheFirstSecret(() => new LinuxSecretService(StoreName));

    private static void AssertSignsAndKeepsThePrivateKey(IKeyChip chip)
    {
        byte[] saved = [];
        try
        {
            saved = chip.Create();
        }
        catch (CryptographicException ex)
        {
            Assert.Ignore($"This computer has no such chip, or not for this process: {ex.Message}");
        }

        using ECDsa key = chip.Open(saved);
        using ECDsa sameKey = chip.Open(saved);
        using var publicKey = ECDsa.Create(sameKey.ExportParameters(false));

        Assert.Multiple(() =>
        {
            Assert.That(
                publicKey.VerifyData(s_data, key.SignData(s_data, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256),
                Is.True
            );
            Assert.That(() => key.ExportParameters(true), Throws.InstanceOf<CryptographicException>());
            Assert.That(() => key.ExportPkcs8PrivateKey(), Throws.InstanceOf<CryptographicException>());
            Assert.That(() => chip.Open([1, 2, 3]), Throws.InstanceOf<CryptographicException>());
        });
    }

    private static void AssertKeepsTheFirstSecret(Func<ISecretStore> start)
    {
        byte[] encrypted = new StoredKeyCipher("test", start()).Encrypt(s_data);
        start().Add([1, 2, 3]);

        Assert.Multiple(() =>
        {
            Assert.That(start().Read(), Has.Length.EqualTo(32));
            Assert.That(new StoredKeyCipher("test", start()).Decrypt(encrypted), Is.EqualTo(s_data));
        });
    }
}
