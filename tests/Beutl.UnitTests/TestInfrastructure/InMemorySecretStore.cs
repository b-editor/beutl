using Beutl.Api.Services.KeyProtection;

namespace Beutl.UnitTests.TestInfrastructure;

// Stands in for the keychain. Protectors that share one are starts of Beutl on the same computer.
internal sealed class InMemorySecretStore : ISecretStore
{
    public byte[]? Secret { get; set; }

    // What the system answers when the user refuses, or when there is no keyring.
    public Exception? Failure { get; set; }

    // The secret that another process stores after Read found none.
    public byte[]? StoredByAnotherProcess { get; set; }

    public int Reads { get; private set; }

    public byte[]? Read()
    {
        Reads++;
        return Failure is null ? Secret : throw Failure;
    }

    public void Add(byte[] secret)
    {
        if (Failure is not null)
            throw Failure;

        Secret = StoredByAnotherProcess ?? secret;
    }

    // A new start of Beutl, which knows nothing of the one before.
    public DeviceKeyProtector StartBeutl() => new(new StoredKeyCipher("test", this));
}
