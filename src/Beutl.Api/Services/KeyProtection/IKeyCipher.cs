namespace Beutl.Api.Services.KeyProtection;

// Encrypts so that only this user of this computer can decrypt. Both methods throw when the system cannot do it or the
// user refuses.
internal interface IKeyCipher
{
    // Saved in front of what Encrypt returns, so it must never change.
    string Name { get; }

    byte[] Encrypt(byte[] data);

    byte[] Decrypt(byte[] data);
}
