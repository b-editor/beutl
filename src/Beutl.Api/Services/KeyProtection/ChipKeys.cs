using System.Security.Cryptography;

namespace Beutl.Api.Services.KeyProtection;

// The keys in the chip of this computer, as text: the chip's name, a colon, and in Base64 what the chip opens the key with.
// The private key itself never leaves the chip, so the text is of no use on another computer.
internal sealed class ChipKeys(IKeyChip chip)
{
    private const int Attempts = 3;

    // The chip gets one thing to do at a time. A TPM that eight threads used at once took three times as long for each
    // signature as for one thread.
    private readonly Lock _gate = new();

    // The key used last. It stays open, because opening a key takes a TPM longer than signing with it.
    private (string Text, ECDsa Key)? _open;

    // Null on a system where Beutl uses no chip. Tests replace it.
    public static ChipKeys? Default { get; set; } = CreateForSystem();

    public string Name => chip.Name;

    // Throws when the computer has no such chip, or the chip does not work.
    public string Create()
    {
        lock (_gate)
        {
            return $"{chip.Name}:{Convert.ToBase64String(chip.Create())}";
        }
    }

    public bool Holds(string text) => text.StartsWith($"{chip.Name}:", StringComparison.Ordinal);

    // Opens the key anew and calls use again when it throws a CryptographicException. A TPM sometimes fails and works the
    // next time, which is why Chromium also tries again.
    public T Use<T>(string text, Func<ECDsa, T> use)
    {
        lock (_gate)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (_open?.Text != text)
                    {
                        Close();
                        _open = (text, chip.Open(Convert.FromBase64String(text[(chip.Name.Length + 1)..])));
                    }

                    return use(_open.Value.Key);
                }
                catch (CryptographicException)
                {
                    Close();
                    if (attempt == Attempts)
                        throw;
                }
            }
        }
    }

    private void Close()
    {
        _open?.Key.Dispose();
        _open = null;
    }

    private static ChipKeys? CreateForSystem()
    {
        if (OperatingSystem.IsWindows())
            return new ChipKeys(new Tpm());
        if (OperatingSystem.IsMacOS())
            return new ChipKeys(new SecureEnclave());
        return null;
    }
}
