using System.Text;

namespace Beutl.CefWorker.Interop;

/// <summary>The folders that macOS itself keeps for a user, which no environment variable moves.</summary>
internal static unsafe partial class DarwinPaths
{
    // _CS_DARWIN_USER_TEMP_DIR in <unistd.h>.
    private const int UserTemporaryDirectory = 65537;

    [LibraryImport("libc", EntryPoint = "confstr")]
    private static partial nuint ConfStr(int name, byte* buffer, nuint length);

    /// <summary>
    /// The folder macOS keeps for the temporary files of the user, something like <c>/var/folders/xx/yyyy/T/</c>, which is where
    /// <c>TMPDIR</c> is set to by default. It is on the system volume, and only that user can open it. Null where it cannot be found.
    /// </summary>
    public static string? GetUserTemporaryDirectory()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        byte* buffer = stackalloc byte[1024];
        nuint size = ConfStr(UserTemporaryDirectory, buffer, 1024);

        // The size is of the whole answer with its terminator, and is more than the buffer where the answer was cut. Zero is an error.
        if (size is 0 or > 1024)
        {
            return null;
        }

        string path = Encoding.UTF8.GetString(buffer, (int)size - 1);
        return Path.IsPathFullyQualified(path) ? path : null;
    }
}
