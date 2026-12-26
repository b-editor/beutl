using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Beutl.Api.Services.KeyProtection;

// The desktop's keyring (GNOME Keyring, KWallet or KeePassXC) through libsecret, which unlocks it, asking the user if it
// has to, and which in the Flatpak uses the secret portal instead, so that the sandbox needs no access to the keyring.
// Without libsecret or a keyring, both methods throw.
[SupportedOSPlatform("linux")]
[ExcludeFromCodeCoverage(Justification = "Needs a desktop session with a keyring, which CI does not have.")]
internal sealed partial class LinuxSecretService(string name) : ISecretStore
{
    private const string LibSecret = "libsecret-1.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";

    public byte[]? Read()
    {
        using FileStream lease = AcquireLock();
        return Find();
    }

    public void Add(byte[] secret)
    {
        using FileStream lease = AcquireLock();
        if (Find() is not null)
            return;

        using var attributes = new Attributes(name);
        nint error = 0;
        // A password is text to libsecret.
        bool stored = secret_password_storev_sync(
            0,
            attributes.Table,
            0,
            name,
            Convert.ToBase64String(secret),
            0,
            ref error
        );
        ThrowIfFailed(error);
        if (!stored)
            throw new CryptographicException("The keyring did not store the key.");
    }

    // One Beutl at a time. An entry that another one stores between the two calls of Find looks locked, and libsecret
    // replaces an entry that is there already.
    private static FileStream AcquireLock() => PackageFileLock.Acquire(Path.Combine(Helper.AppRoot, ".keyring.lock"));

    private byte[]? Find()
    {
        using var attributes = new Attributes(name);
        nint error = 0;
        nint password = secret_password_lookupv_sync(0, attributes.Table, 0, ref error);
        ThrowIfFailed(error);
        if (password == 0)
        {
            // Also when the keyring is locked and the user did not unlock it. Storing a new secret would then replace the old
            // one, so tell the two apart: this search lists locked entries too.
            nint entries = secret_password_searchv_sync(0, attributes.Table, 0, 0, ref error);
            ThrowIfFailed(error);
            if (entries == 0)
                return null;

            g_list_free_full(entries, NativeLibrary.GetExport(NativeLibrary.Load(GObject), "g_object_unref"));
            throw new CryptographicException("The keyring is locked.");
        }

        try
        {
            return Convert.FromBase64String(Marshal.PtrToStringUTF8(password)!);
        }
        finally
        {
            secret_password_free(password);
        }
    }

    private static void ThrowIfFailed(nint error)
    {
        if (error == 0)
            return;

        // GError is a domain and a code, 32 bits each, then the message.
        string? message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8));
        g_error_free(error);
        throw new CryptographicException($"The keyring could not be used: {message}");
    }

    // The names and values that find the entry again.
    private sealed class Attributes : IDisposable
    {
        private readonly List<nint> _strings = [];

        public Attributes(string name)
        {
            nint glib = NativeLibrary.Load(GLib);
            Table = g_hash_table_new(
                NativeLibrary.GetExport(glib, "g_str_hash"),
                NativeLibrary.GetExport(glib, "g_str_equal")
            );
            g_hash_table_insert(Table, CreateString("application"), CreateString("net.beditor.beutl"));
            g_hash_table_insert(Table, CreateString("name"), CreateString(name));
        }

        public nint Table { get; }

        public void Dispose()
        {
            g_hash_table_unref(Table);
            foreach (nint value in _strings)
            {
                Marshal.FreeCoTaskMem(value);
            }
        }

        // The table keeps the pointer, not a copy.
        private nint CreateString(string value)
        {
            nint result = Marshal.StringToCoTaskMemUTF8(value);
            _strings.Add(result);
            return result;
        }
    }

    // A schema of null leaves the attributes unchecked, and a collection of null is the default keyring. GLib wants the
    // error to be null before the call, which an out parameter does not promise.
    [LibraryImport(LibSecret, StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool secret_password_storev_sync(
        nint schema,
        nint attributes,
        nint collection,
        string label,
        string password,
        nint cancellable,
        ref nint error
    );

    [LibraryImport(LibSecret)]
    private static partial nint secret_password_lookupv_sync(
        nint schema,
        nint attributes,
        nint cancellable,
        ref nint error
    );

    [LibraryImport(LibSecret)]
    private static partial nint secret_password_searchv_sync(
        nint schema,
        nint attributes,
        int flags,
        nint cancellable,
        ref nint error
    );

    [LibraryImport(LibSecret)]
    private static partial void secret_password_free(nint password);

    [LibraryImport(GLib)]
    private static partial nint g_hash_table_new(nint hash, nint equal);

    [LibraryImport(GLib)]
    private static partial int g_hash_table_insert(nint table, nint key, nint value);

    [LibraryImport(GLib)]
    private static partial void g_hash_table_unref(nint table);

    [LibraryImport(GLib)]
    private static partial void g_list_free_full(nint list, nint free);

    [LibraryImport(GLib)]
    private static partial void g_error_free(nint error);
}
