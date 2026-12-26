using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beutl.Api;
using Beutl.Api.Services.KeyProtection;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Api;

// The keys of a sign-in on a computer with a chip. SystemKeyProtectionTests runs the real chips.
[TestFixture]
[NonParallelizable]
public class ChipKeysTests
{
    private InMemoryKeyChip _chip = null!;

    [SetUp]
    public void SetUp()
    {
        _chip = new InMemoryKeyChip();
        ChipKeys.Default = new ChipKeys(_chip);
    }

    [TearDown]
    public void TearDown() => ChipKeys.Default = null;

    [Test]
    public void A_new_key_is_made_in_the_chip_and_signs()
    {
        string key = NativeProofKey.Create();

        string[] proof = NativeProofKey
            .Sign(key, HttpMethod.Get, new Uri("https://example.test/api/v3/user"))
            .Split('.');
        JsonElement jwk = JsonDocument.Parse(Decode(proof[0])).RootElement.GetProperty("jwk");
        using var publicKey = ECDsa.Create(
            new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = Decode(jwk.GetProperty("x").GetString()!),
                    Y = Decode(jwk.GetProperty("y").GetString()!),
                },
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(key, Does.StartWith("test-chip:"));
            Assert.That(NativeProofKey.Thumbprint(key), Is.EqualTo(NativeProofKey.Hash(jwk.GetRawText())));
            Assert.That(
                publicKey.VerifyData(
                    Encoding.ASCII.GetBytes($"{proof[0]}.{proof[1]}"),
                    Decode(proof[2]),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                ),
                Is.True
            );
        });
    }

    [TestCase("no chip")]
    [TestCase("signing fails")]
    [TestCase("signatures are wrong")]
    public void Beutl_makes_the_key_itself_when_the_chip_does_not_work(string problem)
    {
        _chip.Failure = problem == "no chip" ? new CryptographicException("There is no chip.") : null;
        _chip.FailedSignatures = problem == "signing fails" ? int.MaxValue : 0;
        _chip.WrongSignatures = problem == "signatures are wrong" ? int.MaxValue : 0;

        string key = NativeProofKey.Create();

        Assert.Multiple(() =>
        {
            Assert.That(key, Does.Not.Contain(":"));
            Assert.DoesNotThrow(() => NativeProofKey.Check(key));
        });
    }

    [Test]
    public void A_signature_that_failed_or_is_wrong_is_made_again_with_the_key_opened_anew()
    {
        string key = NativeProofKey.Create();
        int opened = _chip.Opened;
        _chip.FailedSignatures = 1;
        _chip.WrongSignatures = 1;

        Assert.Multiple(() =>
        {
            Assert.DoesNotThrow(() => NativeProofKey.Check(key));
            Assert.That(_chip.Opened, Is.EqualTo(opened + 2));
        });
    }

    [Test]
    public void A_chip_that_goes_on_failing_is_not_asked_forever_and_is_asked_again_later()
    {
        string key = NativeProofKey.Create();
        _chip.FailedSignatures = 3;

        Assert.Multiple(() =>
        {
            Assert.Throws<CryptographicException>(() => NativeProofKey.Check(key));
            Assert.DoesNotThrow(() => NativeProofKey.Check(key));
        });
    }

    [Test]
    public void Only_the_key_used_last_stays_open()
    {
        string first = NativeProofKey.Create();
        string second = NativeProofKey.Create();
        int opened = _chip.Opened;

        NativeProofKey.Check(second);
        NativeProofKey.Check(second);
        int openedAgain = _chip.Opened - opened;
        NativeProofKey.Check(first);

        Assert.Multiple(() =>
        {
            Assert.That(openedAgain, Is.Zero);
            Assert.That(_chip.Opened, Is.EqualTo(opened + 1));
            Assert.That(_chip.Opened - _chip.Closed, Is.EqualTo(1));
        });
    }

    [Test]
    public void The_chip_makes_one_signature_at_a_time()
    {
        string key = NativeProofKey.Create();
        using var start = new Barrier(8);

        Thread[] threads =
        [
            .. Enumerable
                .Range(0, start.ParticipantCount)
                .Select(_ => new Thread(() =>
                {
                    start.SignalAndWait();
                    NativeProofKey.Check(key);
                })),
        ];
        Array.ForEach(threads, thread => thread.Start());
        Array.ForEach(threads, thread => thread.Join());

        Assert.That(_chip.MostSignaturesAtOnce, Is.EqualTo(1));
    }

    [Test]
    public async Task A_caller_that_gives_up_does_not_wait_for_the_chip()
    {
        string key = NativeProofKey.Create();
        var started = new ManualResetEventSlim();
        var finish = new ManualResetEventSlim();
        _chip.WhileSigning = () =>
        {
            started.Set();
            finish.Wait();
        };
        using var cancellation = new CancellationTokenSource();
        try
        {
            Task<string> proof = NativeProofKey.SignAsync(
                key,
                HttpMethod.Get,
                new Uri("https://example.test/api/v3/user"),
                accessToken: null,
                cancellation.Token
            );
            started.Wait();

            await cancellation.CancelAsync();

            await Assert.CatchAsync<OperationCanceledException>(() => proof.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            finish.Set();
        }
    }

    [Test]
    public void The_saved_text_is_encrypted_and_works_on_this_computer_only()
    {
        string key = NativeProofKey.Create();
        var store = new InMemorySecretStore();

        string text = store.StartBeutl().Protect(key);
        string readBack = store.StartBeutl().Unprotect(text);
        // The file and the keychain came along to another computer, as with a backup.
        ChipKeys.Default = new ChipKeys(new InMemoryKeyChip());

        Assert.Multiple(() =>
        {
            Assert.That(text, Does.StartWith("test:"));
            Assert.That(readBack, Is.EqualTo(key));
            Assert.Throws<DeviceKeyUnavailableException>(() => store.StartBeutl().Unprotect(text));
            ChipKeys.Default = null;
            var withoutChip = Assert.Throws<DeviceKeyUnavailableException>(() => store.StartBeutl().Unprotect(text));
            Assert.That(
                withoutChip?.InnerException?.Message,
                Does.Contain("test-chip"),
                "the log says what is missing"
            );
        });
    }

    [Test]
    public void A_key_that_was_saved_as_it_is_is_encrypted_once_it_is_read()
    {
        string key = NativeProofKey.Create();
        DeviceKeyProtector protector = new InMemorySecretStore().StartBeutl();

        Assert.Multiple(() =>
        {
            Assert.That(new DeviceKeyProtector(cipher: null).Protect(key), Is.EqualTo(key));
            Assert.That(protector.Unprotect(key), Is.EqualTo(key));
            Assert.That(protector.Protect(key), Does.StartWith("test:"));
        });
    }

    private static byte[] Decode(string value) =>
        Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));
}
