using System.Text;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.KeyProtection;

// Turns the key that a sign-in's tokens are bound to, as NativeProofKey writes it, into the text user.json keeps for it,
// and back. The server refuses the tokens beside it without the key, so with the key encrypted, a copy of the file signs
// nobody in. A key in the computer's chip is encrypted as well: other programs could not read it, but they could sign with it.
// The text is the name of what encrypted the key, a colon, and the encrypted key in Base64. Any other text is the key
// itself: earlier versions saved it so, and so does a system that has nothing to encrypt it with, such as a Linux session
// without a keyring. An earlier version cannot use an encrypted key; it leaves the file alone and starts signed out.
internal sealed class DeviceKeyProtector(IKeyCipher? cipher)
{
    // The user sees it in Keychain Access or the keyring's window, and when the system asks about it.
    private const string StoreName = "Beutl Safe Storage";

    private static readonly ILogger s_logger = Log.CreateLogger<DeviceKeyProtector>();

    // The key in use with its text. Every token refresh saves the key again, in the background and under a lock, where
    // the system must not start asking the user something, so it gets the text it had before.
    private volatile SavedKey? _current;

    // Tests replace it: the system's own reaches into the keychain of whoever runs them.
    public static DeviceKeyProtector Default { get; set; } = new(CreateSystemCipher());

    // The system may ask the user and wait for the answer: call this off the UI thread, and outside locks for a key that
    // was neither protected nor unprotected before.
    public string Protect(string privateKey)
    {
        if (_current is { } current && current.PrivateKey == privateKey)
            return current.Text;

        string text = privateKey;
        if (cipher is not null)
        {
            try
            {
                text = $"{cipher.Name}:{Convert.ToBase64String(cipher.Encrypt(Encoding.UTF8.GetBytes(privateKey)))}";
            }
            catch (Exception ex)
            {
                // Saved as before rather than not at all, which would sign the user out at every start.
                s_logger.LogWarning(ex, "The system could not encrypt the key of the sign-in. It is saved as it is.");
            }
        }

        _current = new SavedKey(privateKey, text);
        return text;
    }

    // Like Protect, this may wait for the user. Throws DeviceKeyUnavailableException when the system does not give the key
    // back, or when the key does not work here, as in a file from another computer.
    public string Unprotect(string text)
    {
        if (_current is { } current && current.Text == text)
            return current.PrivateKey;

        try
        {
            string? encrypted =
                cipher is not null && text.StartsWith($"{cipher.Name}:", StringComparison.Ordinal)
                    ? text[(cipher.Name.Length + 1)..]
                    : null;
            string privateKey = encrypted is null
                ? text
                : Encoding.UTF8.GetString(cipher!.Decrypt(Convert.FromBase64String(encrypted)));
            NativeProofKey.Check(privateKey);

            if (encrypted is null)
            {
                // Encrypts it now, so that the next save, which may be under a lock, finds it done.
                Protect(privateKey);
            }
            else
            {
                _current = new SavedKey(privateKey, text);
            }

            return privateKey;
        }
        catch (Exception ex)
        {
            throw new DeviceKeyUnavailableException("The saved key of the sign-in cannot be used.", ex);
        }
    }

    private static IKeyCipher? CreateSystemCipher()
    {
        if (OperatingSystem.IsWindows())
            return new DpapiKeyCipher();
        if (OperatingSystem.IsMacOS())
            return new StoredKeyCipher("keychain", new MacOSKeychain(StoreName));
        if (OperatingSystem.IsLinux())
            return new StoredKeyCipher("secret-service", new LinuxSecretService(StoreName));
        return null;
    }

    private sealed record SavedKey(string PrivateKey, string Text);
}
