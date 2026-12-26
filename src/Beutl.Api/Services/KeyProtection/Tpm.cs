using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Beutl.Api.Services.KeyProtection;

// The TPM of a Windows computer. .NET's CngKey cannot do this itself: it marks every key it makes without a name or
// imports, and the TPM's provider refuses the mark.
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "Needs a TPM on Windows; CI collects coverage on Linux.")]
internal sealed partial class Tpm : IKeyChip
{
    private const string Provider = "Microsoft Platform Crypto Provider";

    // The key encrypted by the TPM. Microsoft does not document it for this provider, but Chromium saves its keys so too.
    private const string BlobType = "OpaqueKeyBlob";

    // Never show a window.
    private const int SilentFlag = 0x40;

    public string Name => "tpm";

    public byte[] Create()
    {
        using SafeNCryptProviderHandle provider = OpenProvider();
        // Without a name Windows does not store the key.
        ThrowIfFailed(NCryptCreatePersistedKey(provider, out SafeNCryptKeyHandle key, "ECDSA_P256", null, 0, 0));
        using (key)
        {
            ThrowIfFailed(NCryptFinalizeKey(key, SilentFlag));
            ThrowIfFailed(NCryptExportKey(key, 0, BlobType, 0, null, 0, out int size, 0));
            byte[] result = new byte[size];
            ThrowIfFailed(NCryptExportKey(key, 0, BlobType, 0, result, size, out _, 0));
            return result;
        }
    }

    public ECDsa Open(byte[] key)
    {
        using SafeNCryptProviderHandle provider = OpenProvider();
        ThrowIfFailed(
            NCryptImportKey(provider, 0, BlobType, 0, out SafeNCryptKeyHandle handle, key, key.Length, SilentFlag)
        );
        using (handle)
        using (CngKey cngKey = CngKey.Open(handle, CngKeyHandleOpenOptions.None))
        {
            return new ECDsaCng(cngKey);
        }
    }

    private static SafeNCryptProviderHandle OpenProvider()
    {
        ThrowIfFailed(NCryptOpenStorageProvider(out SafeNCryptProviderHandle provider, Provider, 0));
        return provider;
    }

    private static void ThrowIfFailed(int status)
    {
        if (status != 0)
            throw new CryptographicException(status);
    }

    [LibraryImport("ncrypt.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptOpenStorageProvider(out SafeNCryptProviderHandle provider, string name, int flags);

    [LibraryImport("ncrypt.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptCreatePersistedKey(
        SafeNCryptProviderHandle provider,
        out SafeNCryptKeyHandle key,
        string algorithm,
        string? name,
        int legacyKeySpec,
        int flags
    );

    [LibraryImport("ncrypt.dll")]
    private static partial int NCryptFinalizeKey(SafeNCryptKeyHandle key, int flags);

    [LibraryImport("ncrypt.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptExportKey(
        SafeNCryptKeyHandle key,
        nint exportKey,
        string blobType,
        nint parameters,
        byte[]? output,
        int length,
        out int size,
        int flags
    );

    [LibraryImport("ncrypt.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptImportKey(
        SafeNCryptProviderHandle provider,
        nint importKey,
        string blobType,
        nint parameters,
        out SafeNCryptKeyHandle key,
        byte[] data,
        int length,
        int flags
    );
}
