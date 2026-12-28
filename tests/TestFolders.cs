namespace Beutl;

/// <summary>Removes what a test made on disk.</summary>
/// <remarks>
/// Windows refuses two things that other systems allow: deleting a read-only file, as Git's objects are, and deleting a
/// file that is still open, as a worker process keeps it for a moment after its reader is disposed. On every system a
/// file that is written while the folder is deleted leaves the folder behind, "not empty".
/// </remarks>
internal static class TestFolders
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10); // short wait: a file that stays open is left

    public static void Delete(string directory)
    {
        if (OperatingSystem.IsWindows())
            ClearReadOnly(directory);

        Retry(() => Directory.Delete(directory, recursive: true));
    }

    public static void DeleteFile(string file) => Retry(() => File.Delete(file));

    // Links are not followed: only files inside the test's own folder are its own.
    private static void ClearReadOnly(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (string file in Directory.EnumerateFiles(directory, "*", options))
        {
            FileAttributes attributes = File.GetAttributes(file);
            if (attributes.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        }
    }

    private static void Retry(Action delete)
    {
        long start = Environment.TickCount64;
        while (true)
        {
            try
            {
                delete();
                return;
            }
            catch (IOException ex) when (ex is not DirectoryNotFoundException
                && Environment.TickCount64 - start < s_timeout.TotalMilliseconds)
            {
                Thread.Sleep(50);
            }
        }
    }
}
