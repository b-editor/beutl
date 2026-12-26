using System.Security.Cryptography;
using Beutl.Api.Services.KeyProtection;

namespace Beutl.UnitTests.TestInfrastructure;

// Stands in for the chip of a computer. Each one belongs to another computer.
internal sealed class InMemoryKeyChip : IKeyChip
{
    private readonly Dictionary<string, ECDsa> _keys = [];
    private int _signing;

    public string Name => "test-chip";

    // What the system answers on a computer without a chip.
    public Exception? Failure { get; set; }

    // The next signatures: first so many fail, then so many are wrong.
    public int FailedSignatures { get; set; }

    public int WrongSignatures { get; set; }

    public int Opened { get; private set; }

    public int Closed { get; private set; }

    public int MostSignaturesAtOnce { get; private set; }

    public int LastSigningThread { get; private set; }

    public Action? WhileSigning { get; set; }

    public byte[] Create()
    {
        if (Failure is not null)
            throw Failure;

        byte[] key = RandomNumberGenerator.GetBytes(16);
        _keys.Add(Convert.ToHexString(key), ECDsa.Create(ECCurve.NamedCurves.nistP256));
        return key;
    }

    // As with a Secure Enclave, the key of another chip opens and then does not sign.
    public ECDsa Open(byte[] key)
    {
        Opened++;
        return new Key(this, _keys.GetValueOrDefault(Convert.ToHexString(key)));
    }

    private byte[] Sign(ECDsa? key, byte[] hash)
    {
        LastSigningThread = Environment.CurrentManagedThreadId;
        MostSignaturesAtOnce = Math.Max(MostSignaturesAtOnce, Interlocked.Increment(ref _signing));
        try
        {
            // Lets a thread that does not wait for this one get here too.
            Thread.Sleep(1);
            WhileSigning?.Invoke();
            if (key is null || FailedSignatures > 0)
            {
                FailedSignatures--;
                throw new CryptographicException("The chip failed.");
            }

            byte[] signature = key.SignHash(hash);
            if (WrongSignatures > 0)
            {
                WrongSignatures--;
                signature[0] ^= 1;
            }

            return signature;
        }
        finally
        {
            Interlocked.Decrement(ref _signing);
        }
    }

    private sealed class Key : ECDsa
    {
        private readonly InMemoryKeyChip _chip;
        private readonly ECDsa? _key;

        public Key(InMemoryKeyChip chip, ECDsa? key)
        {
            KeySizeValue = 256;
            _chip = chip;
            _key = key;
        }

        public override byte[] SignHash(byte[] hash) => _chip.Sign(_key, hash);

        public override bool VerifyHash(byte[] hash, byte[] signature) => _key!.VerifyHash(hash, signature);

        public override ECParameters ExportParameters(bool includePrivateParameters) =>
            includePrivateParameters
                ? throw new CryptographicException("Not from a chip.")
                : _key!.ExportParameters(false);

        protected override void Dispose(bool disposing)
        {
            _chip.Closed++;
            base.Dispose(disposing);
        }
    }
}
