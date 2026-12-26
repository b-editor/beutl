using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Beutl.Api.Services;

internal static partial class PrivateDurableFile
{
    // On Windows, File.Move cannot replace a file that is open, even by a reader that shares deletion, and every Beutl
    // process of a home reads the saved sign-in. A rename with POSIX semantics can replace such a file, but it comes
    // second: after many of them in a row the destination can refuse every later replacement until it is deleted.
    private static void MoveOverOpenFileOnWindows(string temporary, string destination)
    {
        try
        {
            File.Move(temporary, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint access,
        uint share,
        nint security,
        uint disposition,
        uint flags,
        nint template
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool SetFileInformationByHandle(
        SafeFileHandle handle,
        int informationClass,
        void* information,
        uint length
    );
}
