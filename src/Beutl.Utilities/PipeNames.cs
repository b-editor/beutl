using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Beutl.Utilities;

/// <summary>
/// The names that Beutl opens its named pipes with, so that a long temporary folder does not stop them: the pipes of the HTML and
/// FFmpeg workers and of the link broker.
/// </summary>
/// <remarks>
/// <para>
/// On Unix a named pipe is a domain socket, which .NET puts at <c>&lt;temporary folder&gt;/CoreFxPipe_&lt;name&gt;</c>. The path of
/// a socket is limited (103 characters on macOS, 107 on Linux), so a <c>TMPDIR</c> of about 50 characters keeps a pipe from being
/// made on macOS (#5822). .NET takes an absolute path as a pipe's name and uses it as the socket's path, which is how this works
/// around the limit: a name whose socket would not fit becomes a path in a short folder of its own. The process at the other
/// end is given the same string and uses it as it is.
/// </para>
/// <para>
/// That folder is <c>/tmp/beutl-&lt;user id&gt;</c>, and only that user can open it. <c>PipeOptions.CurrentUserOnly</c> does not do
/// this: it makes .NET set the socket file to mode 0600 and refuse a connection from another user, but it leaves the folder
/// alone, and in a shared one such as <c>/tmp</c> another user could take a predictable name (the link broker's is a hash) before
/// the application does.
/// </para>
/// <para>
/// A program that Beutl starts can make sockets of its own in its temporary folder, and be stopped by the same limit: Chromium
/// makes one for the lock on its profile and ends the browser process where the path of it is too long.
/// <see cref="ShortTemporaryFolderFor(string)"/> gives such a program the same short folder as its temporary folder.
/// </para>
/// </remarks>
internal static partial class PipeNames
{
    // What .NET puts in front of a pipe's name to make its socket's path (PipeStream.Unix.cs, s_pipePrefix).
    private const string RuntimePrefix = "CoreFxPipe_";

    // The short folder that holds the user's folder. It is on every Unix, and world-writable with the sticky bit, so that only
    // the owner of an entry can remove or rename it.
    private const string ShortParent = "/tmp";

    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PermissionBits = (UnixFileMode)0x1FF;
    private const int NoSuchEntry = 2;

    // A worker connects just once. Give both ends the absolute socket path even when it fits: Chromium may be
    // started with a different TMPDIR, and the host can unlink the exact path as soon as it accepts the worker.
    internal static string ForWorker(string prefix)
    {
        string name = $"{prefix}{Environment.ProcessId}-{Guid.NewGuid():N}";
        return OperatingSystem.IsWindows() ? name : ForWorkerOnUnix(name, prefix);
    }

    [UnsupportedOSPlatform("windows")]
    private static string ForWorkerOnUnix(string name, string prefix)
    {
        string resolved = Resolve(name);
        bool moved = Path.IsPathRooted(resolved);
        string path = moved ? resolved : Path.Combine(Path.GetTempPath(), RuntimePrefix + name);
        ReapWorkerSockets(Path.GetDirectoryName(path)!, moved ? prefix : RuntimePrefix + prefix);
        return path;
    }

    // If the host was killed before accept, only remove its own user's socket and only after its pid is gone.
    // Connecting to test liveness would take the real worker's one connection.
    [UnsupportedOSPlatform("windows")]
    internal static void ReapWorkerSockets(string directory, string prefix)
    {
        try
        {
            uint user = GetEffectiveUserId();
            foreach (string path in Directory.EnumerateFiles(directory, prefix + "*"))
            {
                ReadOnlySpan<char> suffix = Path.GetFileName(path).AsSpan(prefix.Length);
                int dash = suffix.IndexOf('-');
                if (
                    dash > 0
                    && int.TryParse(suffix[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                    && pid > 0
                    && Guid.TryParseExact(suffix[(dash + 1)..], "N", out _)
                    && Signal(pid, 0) != 0
                    && Marshal.GetLastPInvokeError() == 3
                ) // ESRCH
                {
                    UnlinkWorkerSocket(path, user);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Failure to look for old sockets must not prevent a worker from starting.
        }
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Signal(int pid, int signal);

    internal static void UnlinkWorkerSocket(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            UnlinkWorkerSocket(path, GetEffectiveUserId());
        }
    }

    private static void UnlinkWorkerSocket(string path, uint user)
    {
        try
        {
            if (Inspect(path) is { IsSocket: true } socket && socket.Owner == user)
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // The server still disposes the socket, and the next host can try again.
        }
    }

    /// <summary>
    /// The name to open the pipe called <paramref name="name"/> with, here and in the process that connects to it: the name itself
    /// where its socket fits in the temporary folder, and otherwise the path of the pipe in a private short folder.
    /// </summary>
    /// <exception cref="IOException">The socket would not fit in the temporary folder, and the short folder cannot be used.</exception>
    internal static string Resolve(string name) => Resolve(name, Path.GetTempPath(), ShortParent);

    /// <summary>
    /// <see cref="Resolve(string)"/> for a temporary folder that is not this process's, and a folder other than <c>/tmp</c> to hold the
    /// short one in. For tests: a process's temporary folder is what it was when .NET first made a pipe.
    /// </summary>
    internal static string Resolve(string name, string temporaryFolder, string shortParent)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(temporaryFolder);
        ArgumentException.ThrowIfNullOrEmpty(shortParent);

        // Windows pipes are objects of the system with no path.
        if (OperatingSystem.IsWindows())
        {
            return name;
        }

        // A name that is a path was chosen by whoever gave it.
        if (Path.IsPathRooted(name))
        {
            return name;
        }

        string defaultPath = Path.Combine(temporaryFolder, RuntimePrefix) + name;
        if (FitsInSocketAddress(defaultPath))
        {
            return name;
        }

        string problem =
            $"The pipe '{name}' would be the socket '{defaultPath}', which is longer than a socket's path can be";
        return Path.Combine(EnsureShortFolder(shortParent, problem), name);
    }

    /// <summary>
    /// The temporary folder to start a program with, so that the socket it makes at <paramref name="socketPath"/>, a path inside
    /// that folder, can be made: null where the temporary folder of this process is not too long for it, and otherwise the private
    /// short folder that a pipe is moved to.
    /// </summary>
    /// <exception cref="IOException">The socket would not fit in the temporary folder, and the short folder cannot be used.</exception>
    internal static string? ShortTemporaryFolderFor(string socketPath) =>
        ShortTemporaryFolderFor(socketPath, Path.GetTempPath(), ShortParent);

    /// <summary>
    /// <see cref="ShortTemporaryFolderFor(string)"/> for a temporary folder that is not this process's, and a folder other than
    /// <c>/tmp</c> to hold the short one in. For tests.
    /// </summary>
    internal static string? ShortTemporaryFolderFor(string socketPath, string temporaryFolder, string shortParent)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        ArgumentNullException.ThrowIfNull(temporaryFolder);
        ArgumentException.ThrowIfNullOrEmpty(shortParent);

        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        string defaultPath = Path.Combine(temporaryFolder, socketPath);
        if (FitsInSocketAddress(defaultPath))
        {
            return null;
        }

        return EnsureShortFolder(
            shortParent,
            $"The socket '{defaultPath}' would be longer than a socket's path can be"
        );
    }

    /// <summary>The private short folder of the user, in <paramref name="shortParent"/>.</summary>
    /// <param name="shortParent">Where the folder is kept.</param>
    /// <param name="problem">What made the folder necessary, for the message of the exception if it cannot be used.</param>
    /// <exception cref="IOException">The folder cannot be used.</exception>
    [UnsupportedOSPlatform("windows")]
    private static string EnsureShortFolder(string shortParent, string problem)
    {
        string folder = "beutl-?";
        try
        {
            uint userId = GetEffectiveUserId();
            folder = "beutl-" + userId.ToString(CultureInfo.InvariantCulture);
            return EnsurePrivateFolder(shortParent, folder, userId);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or EntryPointNotFoundException
                        or DllNotFoundException
            )
        {
            throw new IOException(
                $"{problem}, and the folder '{Path.Combine(shortParent, folder)}' that Beutl keeps such sockets in cannot be used: "
                    + $"{ex.Message} Shorten the TMPDIR of the process, or remove what is in the way.",
                ex
            );
        }
    }

    /// <summary>Whether .NET can make a domain socket at <paramref name="path"/>, which is a question of its length in UTF-8.</summary>
    private static bool FitsInSocketAddress(string path)
    {
        try
        {
            // The check .NET makes before it binds or connects, so the answer is the one the operating system's limit gives.
            _ = new UnixDomainSocketEndPoint(path);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>
    /// Makes <paramref name="parent"/>/<paramref name="name"/> a folder that only the user <paramref name="userId"/> can open, or
    /// finds it as one, and gives its path.
    /// </summary>
    /// <remarks>
    /// What is found is checked, not trusted: only an entry of that user is used, so that no one else can have made it, and a link
    /// is never followed. A folder of the user that others can open is closed; a file or a link of the user in its place is removed;
    /// anything of another user is refused, because it is theirs to change.
    /// </remarks>
    /// <exception cref="IOException">The entry belongs to another user, or cannot be examined or made.</exception>
    [UnsupportedOSPlatform("windows")]
    internal static string EnsurePrivateFolder(string parent, string name, uint userId)
    {
        string path = Path.Combine(parent, name);

        // What is found can be gone, or something else, at the next look, so the entry is examined again after each change.
        for (int round = 0; round < 4; round++)
        {
            if (Inspect(path) is not { } entry)
            {
                // The mode is part of the mkdir, so the folder is not open to others even for a moment.
                Directory.CreateDirectory(path, PrivateMode);
                continue;
            }

            if (entry.Owner != userId)
            {
                throw new IOException($"'{path}' belongs to another user.");
            }

            if (entry.IsDirectory)
            {
                if (entry.Permissions != PrivateMode)
                {
                    File.SetUnixFileMode(path, PrivateMode);
                }

                return path;
            }

            // A file or a link of the user's in the way. Deleting a link removes it, not what it points to.
            File.Delete(path);
        }

        throw new IOException($"'{path}' kept changing while it was being made private.");
    }

    /// <summary>What a path is, without following a link at its end.</summary>
    internal readonly record struct UnixEntry(
        bool IsDirectory,
        uint Owner,
        UnixFileMode Permissions,
        bool IsSocket = false
    );

    /// <summary>Looks at <paramref name="path"/> as <c>lstat</c> does, or gives null where there is nothing.</summary>
    /// <exception cref="IOException">The path cannot be examined.</exception>
    /// <exception cref="PlatformNotSupportedException">This system is neither macOS nor Linux.</exception>
    internal static UnixEntry? Inspect(string path)
    {
        if (OperatingSystem.IsMacOS())
        {
            return InspectOnMac(path);
        }

        if (OperatingSystem.IsLinux())
        {
            return InspectOnLinux(path);
        }

        throw new PlatformNotSupportedException("Only macOS and Linux can examine a folder's owner.");
    }

    [ExcludeFromCodeCoverage(Justification = "macOS-only file attribute lookup; CI coverage runs on Linux.")]
    private static UnixEntry? InspectOnMac(string path)
    {
        const uint ObjectType = 0x00000008; // ATTR_CMN_OBJTYPE
        const uint OwnerId = 0x00008000; // ATTR_CMN_OWNERID
        const uint AccessMask = 0x00020000; // ATTR_CMN_ACCESSMASK
        const uint NoFollow = 1; // FSOPT_NOFOLLOW
        const uint Directory = 2; // VDIR
        const uint Socket = 6; // VSOCK

        var requested = new MacAttributeList { BitmapCount = 5, CommonAttributes = ObjectType | OwnerId | AccessMask };
        var found = new MacEntryAttributes();
        if (
            GetAttributeList(path, ref requested, ref found, (nuint)Marshal.SizeOf<MacEntryAttributes>(), NoFollow) != 0
        )
        {
            int error = Marshal.GetLastPInvokeError();
            return error == NoSuchEntry ? null : throw Failed(path, error);
        }

        return new UnixEntry(
            found.ObjectType == Directory,
            found.Owner,
            (UnixFileMode)found.Mode & PermissionBits,
            found.ObjectType == Socket
        );
    }

    private static UnixEntry? InspectOnLinux(string path)
    {
        const int CurrentDirectory = -100; // AT_FDCWD
        const int NoFollow = 0x100; // AT_SYMLINK_NOFOLLOW
        const uint Wanted = 0x1 | 0x2 | 0x8; // STATX_TYPE | STATX_MODE | STATX_UID
        const ushort TypeMask = 0xF000;
        const ushort DirectoryType = 0x4000;
        const ushort SocketType = 0xC000;

        try
        {
            if (Statx(CurrentDirectory, path, NoFollow, Wanted, out LinuxStatx found) != 0)
            {
                int error = Marshal.GetLastPInvokeError();
                return error == NoSuchEntry ? null : throw Failed(path, error);
            }

            if ((found.Mask & Wanted) != Wanted)
            {
                throw new IOException($"The file system of '{path}' does not tell who owns it.");
            }

            return new UnixEntry(
                (found.Mode & TypeMask) == DirectoryType,
                found.Owner,
                (UnixFileMode)found.Mode & PermissionBits,
                (found.Mode & TypeMask) == SocketType
            );
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("This C library has no statx.", ex);
        }
    }

    private static IOException Failed(string path, int error) =>
        new($"'{path}' cannot be examined: {Marshal.GetPInvokeErrorMessage(error)}");

    /// <summary>The id of the user this process runs as.</summary>
    [LibraryImport("libc", EntryPoint = "geteuid")]
    internal static partial uint GetEffectiveUserId();

    // getattrlist(2). Its answer is the attributes asked for in the order of their bits, after its own length.
    [StructLayout(LayoutKind.Sequential)]
    private struct MacAttributeList
    {
        public ushort BitmapCount;
        public ushort Reserved;
        public uint CommonAttributes;
        public uint VolumeAttributes;
        public uint DirectoryAttributes;
        public uint FileAttributes;
        public uint ForkAttributes;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MacEntryAttributes
    {
        public uint Length;
        public uint ObjectType;
        public uint Owner;
        public uint Mode;
    }

    // The statx structure has the same layout on every Linux architecture.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)]
        public uint Mask;

        [FieldOffset(20)]
        public uint Owner;

        [FieldOffset(28)]
        public ushort Mode;
    }

    [LibraryImport("libc", EntryPoint = "getattrlist", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int GetAttributeList(
        string path,
        ref MacAttributeList requested,
        ref MacEntryAttributes found,
        nuint size,
        uint options
    );

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int directory, string path, int flags, uint mask, out LinuxStatx found);
}
