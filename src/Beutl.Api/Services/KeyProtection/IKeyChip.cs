using System.Security.Cryptography;

namespace Beutl.Api.Services.KeyProtection;

// A chip of this computer that signs with private keys and gives them to nobody, Beutl included. Its methods throw when the
// computer has no such chip or the chip does not work. ChipKeys is what the rest of Beutl uses.
internal interface IKeyChip
{
    // Saved in front of what Create returns, so it must never change.
    string Name { get; }

    // Makes a P-256 key and returns what Open takes. The system stores nothing, and no other chip can use the result.
    byte[] Create();

    // A key that the chip cannot use may open and only then fail to sign.
    ECDsa Open(byte[] key);
}
