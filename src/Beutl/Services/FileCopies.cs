namespace Beutl.Services;

// Files that are to be in another place as well.
internal static class FileCopies
{
    // What is edited in place is small. A larger one would take a while and a lot of room.
    private const long MaxCopied = 100_000_000;

    // For a user who goes on with both of them.
    public static void Copy(string source, string file)
    {
        // macOS copies the contents only once one of the two changes.
        if (!OperatingSystem.IsMacOS() && new FileInfo(source).Length > MaxCopied) Link(source, file);
        else File.Copy(source, file);
    }

    // A link takes no room and no time, and either of the two stays when the other one is deleted. It is no way for a file that is
    // changed in place.
    public static void Link(string source, string file)
    {
        try
        {
            File.CreateHardLink(file, source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Not over another file, which can be a link to something else.
            File.Copy(source, file);
        }
    }
}
