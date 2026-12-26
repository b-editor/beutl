using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Beutl.Api.Services.KeyProtection;

// A generic password in the user's login keychain, which macOS encrypts with the login password.
[SupportedOSPlatform("macos")]
[ExcludeFromCodeCoverage(Justification = "Keychain interop runs only on macOS; CI collects coverage on Linux.")]
internal sealed partial class MacOSKeychain(string name) : ISecretStore
{
    private const string Account = "Beutl";

    private const int ErrSecDuplicateItem = -25299;
    private const int ErrSecItemNotFound = -25300;

    public byte[]? Read()
    {
        using var objects = new CFObjects();
        int status = SecItemCopyMatching(CreateItem(objects, ("kSecReturnData", CFObjects.True)), out nint data);
        if (status == ErrSecItemNotFound)
            return null;

        ThrowIfFailed(status);
        return CFObjects.ToArray(objects.Add(data));
    }

    public void Add(byte[] secret)
    {
        using var objects = new CFObjects();
        nint item = CreateItem(
            objects,
            ("kSecAttrLabel", objects.CreateString(name)),
            ("kSecValueData", objects.CreateData(secret)),
            ("kSecAttrAccess", CreateAccess(objects))
        );

        int status = SecItemAdd(item, 0);
        // Another process was first. The caller reads what it stored.
        if (status != ErrSecDuplicateItem)
            ThrowIfFailed(status);
    }

    private nint CreateItem(CFObjects objects, params ReadOnlySpan<(string Key, nint Value)> more) =>
        objects.CreateDictionary([
            ("kSecClass", CFObjects.Constant("kSecClassGenericPassword")),
            ("kSecAttrService", objects.CreateString(name)),
            ("kSecAttrAccount", objects.CreateString(Account)),
            .. more,
        ]);

    // By default only the program that makes the item reads it without a dialog, but the package tools, a program of their
    // own, restore the sign-in too. So the item names no program. The keychain still limits it to the team that signed the
    // one that made it (the item's partition list), and asks the user about any other program. A development build is such
    // another program, so macOS asks when it and a released Beutl share a home folder.
    private nint CreateAccess(CFObjects objects)
    {
        nint description = objects.CreateString(name);
        ThrowIfFailed(SecAccessCreate(description, 0, out nint access));
        objects.Add(access);

        nint lists = objects.Add(
            SecAccessCopyMatchingACLList(access, CFObjects.Constant("kSecACLAuthorizationDecrypt"))
        );
        foreach (nint list in CFObjects.GetItems(lists))
        {
            ThrowIfFailed(SecACLSetContents(list, 0, description, 0));
        }

        return access;
    }

    private static void ThrowIfFailed(int status)
    {
        if (status != 0)
            throw new CryptographicException($"The keychain answered with the error {status}.");
    }

    [LibraryImport(CFObjects.Security)]
    private static partial int SecItemAdd(nint attributes, nint result);

    [LibraryImport(CFObjects.Security)]
    private static partial int SecItemCopyMatching(nint query, out nint result);

    // A trustedList of null means the calling program.
    [LibraryImport(CFObjects.Security)]
    private static partial int SecAccessCreate(nint descriptor, nint trustedList, out nint access);

    [LibraryImport(CFObjects.Security)]
    private static partial nint SecAccessCopyMatchingACLList(nint access, nint authorizationTag);

    // An applicationList of null means every program.
    [LibraryImport(CFObjects.Security)]
    private static partial int SecACLSetContents(
        nint acl,
        nint applicationList,
        nint description,
        ushort promptSelector
    );
}
