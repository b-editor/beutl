using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Beutl.Api.Services.KeyProtection;

// Windows encrypts with a key it derives from the user's sign-in to Windows, and never asks the user.
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "DPAPI runs only on Windows; CI collects coverage on Linux.")]
internal sealed class DpapiKeyCipher : IKeyCipher
{
    public string Name => "dpapi";

    public byte[] Encrypt(byte[] data) => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);

    public byte[] Decrypt(byte[] data) => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
}
