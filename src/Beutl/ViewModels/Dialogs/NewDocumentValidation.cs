using Avalonia;

namespace Beutl.ViewModels.Dialogs;

/// <summary>
/// The checks the new project and new scene dialogs share: a name a folder can have, a frame that has a size,
/// positive rates, the first free default name, and the question to the disk that they ask off the UI thread.
/// </summary>
internal static class NewDocumentValidation
{
    // What is wrong with the name itself. Whether a folder has it already is asked of the disk apart.
    public static string? ValidateName(string? name) =>
        string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) > -1
            ? MessageStrings.InvalidString
            : null;

    public static string? ValidateSize(PixelSize size) =>
        size.Width <= 0 || size.Height <= 0 ? MessageStrings.ValueLessThanOrEqualToZero : null;

    public static string? ValidatePositive(int value) => value <= 0 ? MessageStrings.ValueLessThanOrEqualToZero : null;

    // The first of baseName1, baseName2, ... that is not a folder in location yet. A search that is no longer wanted
    // stops before it asks about the next number.
    public static string UniqueName(
        string location,
        string baseName,
        Func<string, bool> directoryExists,
        CancellationToken cancellationToken
    )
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
    public static Task<T> AskDiskAsync<T>(Func<T> ask, CancellationToken cancellationToken) =>
        Task
            .Factory.StartNew(ask, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(cancellationToken);
}
