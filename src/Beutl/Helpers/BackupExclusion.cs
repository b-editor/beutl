using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Beutl.Helpers;

// Keeps a folder whose content can be made again out of the backups of the system. Only macOS has such a mark; there, what is
// in ~/Library/Caches is left out anyway, but not what is in the Beutl home.
internal static partial class BackupExclusion
{
    public static void Exclude(string directory, ILogger logger)
    {
        if (!OperatingSystem.IsMacOS()) return;

        int status = ExcludeFromTimeMachine(directory);
        if (status != 0)
            logger.LogDebug("Could not leave a folder out of Time Machine. ({Status})", status);
    }

    [SupportedOSPlatform("macos")]
    private static int ExcludeFromTimeMachine(string directory)
    {
        byte[] path = Encoding.UTF8.GetBytes(directory);
        nint url = CFURLCreateFromFileSystemRepresentation(0, path, path.Length, true);
        if (url == 0) return -1;

        try
        {
            // By a mark on the folder itself, which needs no administrator and moves with it.
            return CSBackupSetItemExcluded(url, true, false);
        }
        finally
        {
            CFRelease(url);
        }
    }

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial nint CFURLCreateFromFileSystemRepresentation(
        nint allocator, byte[] buffer, nint length, [MarshalAs(UnmanagedType.U1)] bool isDirectory);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial void CFRelease(nint value);

    [LibraryImport("/System/Library/Frameworks/CoreServices.framework/CoreServices")]
    private static partial int CSBackupSetItemExcluded(
        nint item, [MarshalAs(UnmanagedType.U1)] bool exclude, [MarshalAs(UnmanagedType.U1)] bool excludeByPath);
}
