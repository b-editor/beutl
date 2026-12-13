using System.Diagnostics;

namespace Beutl.Configuration;

// Two Beutl instances can run on one home (#5090). While one reads a file of the home, adds its changes and replaces
// the file, the other must not do the same, or the later write loses the earlier one's changes. The lock is a file
// beside that file that is held open with no sharing, so it is released even when its instance crashes. It is never
// deleted: an instance that waits for it and one that creates it anew would each hold a lock.
internal static class ConfigurationFileLock
{
    private const int RetryIntervalMilliseconds = 10;

    // A save can run on the UI thread, so it does not wait for longer than this.
    internal static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(1);

    // The lock of such a file, held until it is disposed. Null when it cannot be taken: another instance held it
    // for the whole wait, or the lock file cannot be opened, as in a folder that cannot be written. A save then goes
    // on without the lock, since losing a concurrent change is better than not saving at all.
    public static FileStream? TryAcquire(string file)
    {
        string path = file + ".lock";
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsContention(ex))
            {
                if (Stopwatch.GetElapsedTime(started) >= WaitLimit)
                    return null;

                Thread.Sleep(RetryIntervalMilliseconds);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    // Background downloads have their own deadline. Wait asynchronously and never publish without the lock.
    public static async Task<FileStream> AcquireAsync(string file, CancellationToken cancellationToken)
    {
        string path = file + ".lock";
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsContention(ex))
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // .NET reports ERROR_SHARING_VIOLATION on Windows and EWOULDBLOCK on Unix.
    private static bool IsContention(IOException exception)
        => exception.HResult == (OperatingSystem.IsWindows() ? unchecked((int)0x80070020)
            : OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 35 : 11);
}
