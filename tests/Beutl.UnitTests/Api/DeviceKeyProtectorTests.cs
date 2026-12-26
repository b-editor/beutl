using System.Security.Cryptography;
using System.Text;
using Beutl.Api;
using Beutl.Api.Services.KeyProtection;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Api;

[TestFixture]
public class DeviceKeyProtectorTests
{
    private static readonly CryptographicException s_refused = new("The user refused.");

    private readonly string _key = NativeProofKey.Create();

    [Test]
    public void The_text_hides_the_key_and_the_next_start_reads_it_back()
    {
        var store = new InMemorySecretStore();

        string text = store.StartBeutl().Protect(_key);

        Assert.That(text, Does.StartWith("test:"));
        byte[] encrypted = Convert.FromBase64String(text["test:".Length..]);
        Assert.Multiple(() =>
        {
            Assert.That(Encoding.Latin1.GetString(encrypted), Does.Not.Contain(_key[..16]));
            Assert.That(store.StartBeutl().Unprotect(text), Is.EqualTo(_key));
            Assert.That(store.StartBeutl().Protect(_key), Is.Not.EqualTo(text), "the nonce is new each time");
        });
    }

    // Made with Node's crypto module, not with the code under test. Saved files hold this format, so it must stay readable.
    [Test]
    public void A_text_in_the_saved_format_is_read()
    {
        var store = new InMemorySecretStore { Secret = [.. Enumerable.Range(0, 32).Select(i => (byte)i)] };

        string key = store
            .StartBeutl()
            .Unprotect(
                "test:ICEiIyQlJicoKSor3oMDPZ/GZjMee+LpT/6BcZ9z4Tgt/19PVz4PiYNhhb6DBNilxucmqS+1HVUax2owNPmgTMxiBa11"
                    + "iifQGVhOr9oa38avWB9K/zM9bGeAP+6xTJVn7tmN8MVSsUGMdlUjg/Z3R9KZvi2AH6NCSF3Qn0MVej/4J6eeu/7XN4iyhCtE2uJ3"
                    + "3K/VOgmbRGSk3eoZaog2yFnaOvhczPUQTH5+xearX3mms6zsaGbIS8aZ5/2wlk5kl5ZGuYrD5sXvXUGb+umJyX6Og3s="
            );

        Assert.That(
            key,
            Is.EqualTo(
                "MIGHAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBG0wawIBAQQg803H5d2+1QBq+253ijXlxNhfN8Xf7+lBVaDCeb83OPahRANCAATi"
                    + "0c9mrbs0+DI84Km5Mqz7YiCkQZh1VlKVb49I9CWzBAbc1atLu+vfXnudLJ60icrKKe15kt/yIwZ0QZ5M7MLF"
            )
        );
    }

    [Test]
    public void Saving_a_key_again_does_not_ask_the_system_again()
    {
        var store = new InMemorySecretStore();
        string text = store.StartBeutl().Protect(_key);
        DeviceKeyProtector signedIn = store.StartBeutl();
        DeviceKeyProtector restored = store.StartBeutl();
        signedIn.Protect(_key);
        restored.Unprotect(text);
        int reads = store.Reads;

        signedIn.Protect(_key);
        string savedAgain = restored.Protect(_key);

        Assert.Multiple(() =>
        {
            Assert.That(savedAgain, Is.EqualTo(text));
            Assert.That(store.Reads, Is.EqualTo(reads));
        });
    }

    [Test]
    public void A_key_that_an_earlier_version_saved_is_encrypted_once_it_is_read()
    {
        var store = new InMemorySecretStore();
        DeviceKeyProtector protector = store.StartBeutl();

        string key = protector.Unprotect(_key);
        store.Failure = s_refused;

        Assert.Multiple(() =>
        {
            Assert.That(key, Is.EqualTo(_key));
            Assert.That(
                protector.Protect(_key),
                Does.StartWith("test:"),
                "saving, which comes later, asks the system for nothing"
            );
        });
    }

    [Test]
    public void A_key_the_system_cannot_encrypt_is_saved_as_it_is_and_the_system_is_asked_once()
    {
        var store = new InMemorySecretStore { Failure = s_refused };
        DeviceKeyProtector protector = store.StartBeutl();

        Assert.Multiple(() =>
        {
            Assert.That(protector.Protect(_key), Is.EqualTo(_key));
            Assert.That(protector.Protect(_key), Is.EqualTo(_key));
            Assert.That(protector.Unprotect(_key), Is.EqualTo(_key));
            Assert.That(store.Reads, Is.EqualTo(1));
            Assert.That(new DeviceKeyProtector(cipher: null).Protect(_key), Is.EqualTo(_key));
        });
    }

    [Test]
    public void A_key_the_system_does_not_give_back_is_unavailable()
    {
        var store = new InMemorySecretStore();
        string text = store.StartBeutl().Protect(_key);
        var emptyStore = new InMemorySecretStore();

        Assert.Multiple(() =>
        {
            AssertUnavailable(
                new InMemorySecretStore { Secret = store.Secret, Failure = s_refused }.StartBeutl(),
                text
            );
            AssertUnavailable(emptyStore.StartBeutl(), text);
            Assert.That(emptyStore.Secret, Is.Null, "a new secret would not decrypt the text");
            AssertUnavailable(
                new InMemorySecretStore { Secret = RandomNumberGenerator.GetBytes(32) }.StartBeutl(),
                text
            );
            AssertUnavailable(new DeviceKeyProtector(new StoredKeyCipher("another-system", store)), text);
            AssertUnavailable(new DeviceKeyProtector(cipher: null), text);
            AssertUnavailable(store.StartBeutl(), "test:AAAA");
            AssertUnavailable(store.StartBeutl(), "test:not Base64");
        });

        static void AssertUnavailable(DeviceKeyProtector protector, string text) =>
            Assert.Throws<DeviceKeyUnavailableException>(() => protector.Unprotect(text));
    }

    [Test]
    public void Two_processes_that_make_the_secret_at_once_use_the_one_that_was_stored()
    {
        byte[] stored = RandomNumberGenerator.GetBytes(32);

        string text = new InMemorySecretStore { StoredByAnotherProcess = stored }
            .StartBeutl()
            .Protect(_key);

        Assert.That(
            new InMemorySecretStore { Secret = stored }
                .StartBeutl()
                .Unprotect(text),
            Is.EqualTo(_key)
        );
    }
}
