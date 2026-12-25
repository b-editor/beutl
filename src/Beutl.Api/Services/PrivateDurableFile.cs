using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Beutl.Api.Services;

internal static class PrivateDurableFile
{
    public static bool IsFileLocked(string path)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static void WritePrivateBytes(string path, ReadOnlySpan<byte> bytes)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.WriteThrough | FileOptions.SequentialScan,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using FileStream stream = new(path, options);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    public static void AtomicReplace(string temporary, string destination, bool overwrite, string failureMessage)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(temporary, destination, overwrite);
            return;
        }
        const uint replace = 0x1;
        const uint writeThrough = 0x8;
        if (!MoveFileEx(temporary, destination, writeThrough | (overwrite ? replace : 0)))
            throw new IOException(failureMessage, new Win32Exception(Marshal.GetLastWin32Error()));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, uint flags);

    // On Windows, File.Move cannot replace a file that is open, even by a reader that shares deletion, and every Beutl
    // process of a home reads the saved sign-in. A rename with POSIX semantics can replace such a file, but it comes
    // second: after many of them in a row the destination can refuse every later replacement until it is deleted.
    public static void MoveOverOpenFile(string temporary, string destination)
    {
        try
        {
            File.Move(temporary, destination, overwrite: true);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            if (!TryRenameWithPosixSemantics(temporary, Path.GetFullPath(destination)))
                throw;
        }
    }

    private static unsafe bool TryRenameWithPosixSemantics(string source, string destination)
    {
        const uint deleteAccess = 0x10000;
        const uint shareAll = 0x7;
        const uint openExisting = 3;
        const int fileRenameInfoEx = 22;
        const uint replaceIfExists = 0x1;
        const uint posixSemantics = 0x2;

        using SafeFileHandle handle = CreateFileW(source, deleteAccess, shareAll, 0, openExisting, 0, 0);
        if (handle.IsInvalid)
            return false;

        // The struct ends with the first character of the name, so the zeroed buffer also ends the name with a null.
        int nameBytes = checked(destination.Length * sizeof(char));
        byte[] buffer = new byte[sizeof(FileRenameInfo) + nameBytes];
        fixed (byte* data = buffer)
        {
            var info = (FileRenameInfo*)data;
            info->Flags = replaceIfExists | posixSemantics;
            info->FileNameLength = (uint)nameBytes;
            destination.CopyTo(new Span<char>(&info->FileName, destination.Length));
            return SetFileInformationByHandle(handle, fileRenameInfoEx, data, (uint)buffer.Length);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileRenameInfo
    {
        public uint Flags;
        public nint RootDirectory;
        public uint FileNameLength;
        public char FileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        void* information, uint length);

    /// <summary>
    /// Unix directory fsync closes the rename durability window. Windows has
    /// no portable directory fsync; file bytes are flushed and rename is
    /// atomic, while directory-entry persistence remains filesystem-defined.
    /// </summary>
    public static void EnsureDirectorySynced(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        int fd = UnixOpen(path, 0);
        if (fd < 0)
            throw new IOException($"Unable to open directory for durability sync (errno {Marshal.GetLastWin32Error()}).");
        try
        {
            if (UnixFsync(fd) != 0)
                throw new IOException($"Unable to fsync directory (errno {Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            if (UnixClose(fd) != 0)
                throw new IOException($"Unable to close synced directory (errno {Marshal.GetLastWin32Error()}).");
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int UnixOpen(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int UnixFsync(int fd);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int UnixClose(int fd);

    public static void RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static void RestrictFile(string path)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(path))
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
