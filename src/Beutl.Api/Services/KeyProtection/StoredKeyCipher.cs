using System.Security.Cryptography;

namespace Beutl.Api.Services.KeyProtection;

// A place of the system's that keeps one secret for Beutl. Both methods throw when it cannot be reached or the user refuses.
internal interface ISecretStore
{
    // Null when nothing is stored yet.
    byte[]? Read();

    // Leaves a secret alone that another process stored first.
    void Add(byte[] secret);
}

// Encrypts with AES-256-GCM under a random key that only the system's store holds. That one key serves every sign-in, so
// the store fills up with nothing, a sign-out has nothing to clean up in it, and the user is asked about one entry.
internal sealed class StoredKeyCipher(string name, ISecretStore store) : IKeyCipher
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly Lock _gate = new();
    private byte[]? _key;

    public string Name => name;

    // The nonce, the tag, then the encrypted data.
    public byte[] Encrypt(byte[] data)
    {
        byte[] result = new byte[NonceSize + TagSize + data.Length];
        Span<byte> nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(GetKey(create: true), TagSize);
        aes.Encrypt(nonce, data, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize));
        return result;
    }

    public byte[] Decrypt(byte[] data)
    {
        ReadOnlySpan<byte> encrypted = data.AsSpan(NonceSize + TagSize);
        byte[] result = new byte[encrypted.Length];
        using var aes = new AesGcm(GetKey(create: false), TagSize);
        aes.Decrypt(data.AsSpan(0, NonceSize), encrypted, data.AsSpan(NonceSize, TagSize), result);
        return result;
    }

    // Kept once read, so that the user is not asked again while Beutl runs.
    private byte[] GetKey(bool create)
    {
        lock (_gate)
        {
            if (_key is not null)
                return _key;

            byte[]? key = store.Read();
            if (key is null && create)
            {
                store.Add(RandomNumberGenerator.GetBytes(KeySize));
                // Not the one just made: another process may have stored its own first, and both must use the same.
                key = store.Read();
            }

            return _key = key ?? throw new CryptographicException("The system's store holds no key of Beutl's.");
        }
    }
}
