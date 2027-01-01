using Avalonia;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;

namespace Beutl.ViewModels.Dialogs;

/// <summary>
/// The checks the new project and new scene dialogs share: a name a folder can have, a frame that has a size,
/// positive rates, the first free default name, and the question to the disk that they ask off the UI thread.
/// </summary>
internal static class NewDocumentValidation
{
    // What is wrong with the name itself. Whether a folder has it already is asked of the disk apart.
    public static string? ValidateName(string? name)
        => string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) > -1
            ? MessageStrings.InvalidString
            : null;

    public static string? ValidateSize(PixelSize size)
        => size.Width <= 0 || size.Height <= 0
            ? MessageStrings.ValueLessThanOrEqualToZero
            : null;

    public static string? ValidatePositive(int value)
        => value <= 0 ? MessageStrings.ValueLessThanOrEqualToZero : null;

    // The first of baseName1, baseName2, ... that is not a folder in location yet. A search that is no longer wanted
    // stops before it asks about the next number.
    public static string UniqueName(
        string location, string baseName, Func<string, bool> directoryExists, CancellationToken cancellationToken)
    {
        int n = 1;

        while (directoryExists(Path.Combine(location, baseName + n)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            n++;
        }

        return baseName + n;
    }

    // Asks on a thread of its own, as Directory.Exists on a network drive that does not answer blocks for about 21
    // seconds, which must hold neither the UI thread nor a thread of the pool. Cancellation ends the wait; the question
    // goes on until the drive answers.
    public static Task<T> AskDiskAsync<T>(Func<T> ask, CancellationToken cancellationToken)
        => Task.Factory.StartNew(ask, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(cancellationToken);

    // Finds out whether folder can be made and takes files, and leaves the disk as it was.
    public static void TryFolder(string folder)
    {
        var missing = new List<string>();
        for (string? path = folder; !string.IsNullOrEmpty(path) && !Directory.Exists(path); path = Path.GetDirectoryName(path))
            missing.Add(path);

        try
        {
            Directory.CreateDirectory(folder);
            using var file = new FileStream(
                Path.Combine(folder, $".beutl-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 0, FileOptions.DeleteOnClose);
            file.Write(new byte[4096]);
            file.Flush(flushToDisk: true);
        }
        finally
        {
            foreach (string path in missing)
            {
                // One that got a file meanwhile stays.
                try { Directory.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public static string DescribeFolderFailure(Exception failure, string folder)
        => IsNetworkFailure(failure) || (failure is DirectoryNotFoundException && folder.StartsWith(@"\\", StringComparison.Ordinal))
            ? Strings.CreateNewProject_NoAnswer
            : OutputFailureText.Describe(failure) ?? failure.Message;

    // The errors of a network that is away or does not answer: those of Windows, and the numbers of errno on Linux and macOS.
    private static bool IsNetworkFailure(Exception failure)
        => failure is IOException && (OperatingSystem.IsWindows()
            ? (failure.HResult & 0xFFFF) is 51 or 53 or 54 or 55 or 59 or 64 or 67 or 121 or 1203 or 1222 or 1231 or 1232 or 1236
            : OperatingSystem.IsMacOS()
                ? failure.HResult is 50 or 51 or 57 or 60 or 64 or 65 or 70
                : failure.HResult is 100 or 101 or 107 or 110 or 112 or 113 or 116);
}
