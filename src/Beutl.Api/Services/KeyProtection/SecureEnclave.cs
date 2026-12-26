using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Beutl.Api.Services.KeyProtection;

// The Secure Enclave of a Mac with Apple silicon or a T2 chip.
[SupportedOSPlatform("macos")]
[ExcludeFromCodeCoverage(Justification = "Needs a Mac's Secure Enclave; CI collects coverage on Linux.")]
internal sealed partial class SecureEnclave : IKeyChip
{
    // kSecAccessControlPrivateKeyUsage
    private const nuint PrivateKeyUsage = 1 << 30;

    public string Name => "secure-enclave";

    // Returns the key encrypted by the Secure Enclave. Having the keychain keep it instead would need an entitlement that a
    // development build cannot have. macOS exports kSecAttrTokenOID without documenting it, but its value is, byte for byte,
    // the dataRepresentation of CryptoKit's SecureEnclave.P256.Signing.PrivateKey, so CryptoKit could open these keys too.
    public byte[] Create()
    {
        using var objects = new CFObjects();
        nint error = 0;
        // Beutl also calls the server while the screen is locked, when a phone controls it for example.
        nint access = SecAccessControlCreateWithFlags(
            0,
            CFObjects.Constant("kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly"),
            PrivateKeyUsage,
            ref error
        );
        ThrowIfFailed(error);
        objects.Add(access);

        nint key = SecKeyCreateRandomKey(
            objects.CreateDictionary(
                ("kSecAttrKeyType", CFObjects.Constant("kSecAttrKeyTypeECSECPrimeRandom")),
                ("kSecAttrKeySizeInBits", objects.CreateNumber(256)),
                ("kSecAttrTokenID", CFObjects.Constant("kSecAttrTokenIDSecureEnclave")),
                (
                    "kSecPrivateKeyAttrs",
                    objects.CreateDictionary(
                        ("kSecAttrIsPermanent", CFObjects.False),
                        ("kSecAttrAccessControl", access)
                    )
                )
            ),
            ref error
        );
        ThrowIfFailed(error);
        objects.Add(key);

        return CFObjects.ToArray(CFObjects.GetValue(objects.Add(SecKeyCopyAttributes(key)), "kSecAttrTokenOID"));
    }

    // Finds only some of the unusable keys. One that this Secure Enclave cannot decrypt opens, and fails when it signs.
    public ECDsa Open(byte[] key)
    {
        using var objects = new CFObjects();
        nint error = 0;
        nint handle = SecKeyCreateWithData(
            objects.CreateData([]),
            objects.CreateDictionary(
                ("kSecAttrKeyType", CFObjects.Constant("kSecAttrKeyTypeECSECPrimeRandom")),
                ("kSecAttrKeyClass", CFObjects.Constant("kSecAttrKeyClassPrivate")),
                ("kSecAttrTokenID", CFObjects.Constant("kSecAttrTokenIDSecureEnclave")),
                ("kSecAttrTokenOID", objects.CreateData(key))
            ),
            ref error
        );
        ThrowIfFailed(error);
        return new Key(handle);
    }

    private static void ThrowIfFailed(nint error)
    {
        if (error == 0)
            return;

        using var objects = new CFObjects();
        objects.Add(error);
        throw new CryptographicException(
            $"The Secure Enclave answered with the error {CFObjects.GetErrorCode(error)}."
        );
    }

    private sealed class Key : ECDsa
    {
        private readonly CFObjects _owned = new();
        private readonly nint _key;

        // Takes the key over.
        public Key(nint key)
        {
            KeySizeValue = 256;
            _key = _owned.Add(key);
        }

        // The result is r and s, 32 bytes each.
        public override byte[] SignHash(byte[] hash)
        {
            using var objects = new CFObjects();
            nint error = 0;
            nint signature = SecKeyCreateSignature(
                _key,
                CFObjects.Constant("kSecKeyAlgorithmECDSASignatureDigestRFC4754SHA256"),
                objects.CreateData(hash),
                ref error
            );
            ThrowIfFailed(error);
            return CFObjects.ToArray(objects.Add(signature));
        }

        public override bool VerifyHash(byte[] hash, byte[] signature)
        {
            using ECDsa publicKey = Create(ExportParameters(false));
            return publicKey.VerifyHash(hash, signature);
        }

        public override ECParameters ExportParameters(bool includePrivateParameters)
        {
            if (includePrivateParameters)
                throw new CryptographicException("The Secure Enclave does not give the private key out.");

            using var objects = new CFObjects();
            nint error = 0;
            nint point = SecKeyCopyExternalRepresentation(objects.Add(SecKeyCopyPublicKey(_key)), ref error);
            ThrowIfFailed(error);
            // 4, then X and Y, 32 bytes each.
            byte[] bytes = CFObjects.ToArray(objects.Add(point));
            return new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = bytes[1..33], Y = bytes[33..] },
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _owned.Dispose();

            base.Dispose(disposing);
        }
    }

    [LibraryImport(CFObjects.Security)]
    private static partial nint SecAccessControlCreateWithFlags(
        nint allocator,
        nint protection,
        nuint flags,
        ref nint error
    );

    [LibraryImport(CFObjects.Security)]
    private static partial nint SecKeyCreateRandomKey(nint parameters, ref nint error);

    [LibraryImport(CFObjects.Security)]
    private static partial nint SecKeyCreateWithData(nint data, nint attributes, ref nint error);

    [LibraryImport(CFObjects.Security)]
    private static partial nint SecKeyCopyAttributes(nint key);

    [LibraryImport(CFObjects.Security)]
    private static partial nint SecKeyCopyPublicKey(nint key);

    [LibraryImport(CFObjects.Security)]
    private static partial nint SecKeyCopyExternalRepresentation(nint key, ref nint error);

    [LibraryImport(CFObjects.Security)]
    private static partial nint SecKeyCreateSignature(nint key, nint algorithm, nint data, ref nint error);
}
