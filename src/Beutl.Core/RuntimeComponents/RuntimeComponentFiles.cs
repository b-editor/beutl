using System.Diagnostics;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.RuntimeComponents;

/// <summary>Works on the folders that a <see cref="RuntimeComponent"/> is installed in.</summary>
public static class RuntimeComponentFiles
{
    internal const string WorkPrefix = ".install-";
    internal const string OldPrefix = ".old-";
    internal const string RemovedPrefix = ".removed-";
    private const string LockName = ".install.lock";

    // How long a caller waits for another one that is moving its files in; that takes seconds at most.
    private static readonly TimeSpan s_lockTimeout = TimeSpan.FromMinutes(2);

    // How long a folder is waited for that has an open file in it.
    private static readonly TimeSpan s_inUseTimeout = TimeSpan.FromSeconds(5);

    // What a program that crashed left. One that still runs has written to its folder more recently.
    private static readonly TimeSpan s_leftoverAge = TimeSpan.FromDays(1);

    // An installation of another version is one that this program does not use, but another version of Beutl may.
    private static readonly TimeSpan s_unusedAge = TimeSpan.FromDays(14);

    private static readonly ILogger s_logger = Log.CreateLogger(typeof(RuntimeComponentFiles));

    /// <summary>Deletes an installed folder with everything in it, or nothing of it when files in it are in use.</summary>
    /// <exception cref="RuntimeComponentException">Files in the folder are in use.</exception>
    public static async Task DeleteDirectoryAsync(string directory, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(directory))
            return;
        string parent = Path.GetDirectoryName(directory)!;
        string removed = GetTemporaryPath(parent, RemovedPrefix);
        using (await LockAsync(parent, cancellationToken).ConfigureAwait(false))
        {
            // Renamed first: a folder that is deleted file by file looks installed until it is found to be broken.
            await MoveAsync(directory, removed, cancellationToken).ConfigureAwait(false);
        }

        TryDelete(removed, s_logger);
    }

    internal static string GetTemporaryPath(string parent, string prefix) =>
        Path.Combine(parent, prefix + Guid.NewGuid().ToString("N")[..8]);

    // Windows refuses to rename a folder while a file in it is open, as by a virus scanner that looks at what is new or by a program that is
    // ending, so that is tried again for a moment. A folder that a program runs from, or has loaded a library from, is renamed.
    internal static async Task MoveAsync(string directory, string destination, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.Move(directory, destination);
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
            {
                if (waited.Elapsed > s_inUseTimeout)
                    throw new RuntimeComponentException($"{directory} is in use: {ex.Message}", ex)
                    {
                        Kind = RuntimeComponentFailureKind.InUse,
                    };
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    // A file that the caller holds open without sharing it: the operating system gives it up when the process ends, however it ends, so
    // a caller that crashed cannot keep the others waiting. It is not deleted afterwards; deleting a lock that others may be about to
    // take would let two of them hold it.
    internal static async Task<FileStream> LockAsync(string directory, CancellationToken cancellationToken)
    {
        string path = Path.Combine(directory, LockName);
        var waited = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    1,
                    FileOptions.None
                );
            }
            catch (IOException) when (waited.Elapsed < s_lockTimeout)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new RuntimeComponentException("Another installation did not finish in time.", ex)
                {
                    Kind = RuntimeComponentFailureKind.InUse,
                };
            }
        }
    }

    internal static void DeleteLeftovers(string parent, ILogger logger)
    {
        foreach (string directory in Directory.EnumerateDirectories(parent, ".*", s_withHidden))
        {
            string name = Path.GetFileName(directory);
            // What was removed is of no use to anybody. Windows keeps the library in it that was loaded then until the program ends.
            if (
                name.StartsWith(RemovedPrefix, StringComparison.Ordinal)
                || (
                    (
                        name.StartsWith(WorkPrefix, StringComparison.Ordinal)
                        || name.StartsWith(OldPrefix, StringComparison.Ordinal)
                    )
                    && Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow - s_leftoverAge
                )
            )
            {
                TryDelete(directory, logger);
            }
        }
    }

    // A name with a dot is hidden on Unix, and hidden folders are left out by default.
    private static readonly EnumerationOptions s_withHidden = new() { AttributesToSkip = 0 };

    /// <summary>
    /// Deletes the installed versions below <paramref name="parent"/> other than <paramref name="current"/> that nothing has used for two
    /// weeks: several versions of Beutl can share a home, and each may need another one.
    /// </summary>
    /// <param name="markerName">The file in each of them that <see cref="MarkUsed"/> is given.</param>
    internal static void DeleteUnusedVersions(string parent, string current, string markerName, ILogger logger)
    {
        if (!Directory.Exists(parent))
            return;
        DeleteLeftovers(parent, logger);
        foreach (string directory in Directory.EnumerateDirectories(parent))
        {
            if (Path.GetFileName(directory).StartsWith('.') || Path.GetFullPath(directory) == Path.GetFullPath(current))
                continue;
            string marker = Path.Combine(directory, markerName);
            DateTime used = File.Exists(marker)
                ? File.GetLastWriteTimeUtc(marker)
                : Directory.GetLastWriteTimeUtc(directory);
            if (used < DateTime.UtcNow - s_unusedAge)
            {
                logger.LogInformation("Deleting {Directory}, which nothing has used since {Used:d}", directory, used);
                TryDelete(directory, logger);
            }
        }
    }

    // Best effort: an installation that cannot be written to is only deleted sooner than it could be, and then installed again.
    internal static void MarkUsed(string marker)
    {
        try
        {
            if (File.GetLastWriteTimeUtc(marker) < DateTime.UtcNow.AddDays(-1))
                File.SetLastWriteTimeUtc(marker, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void TryDelete(string directory, ILogger logger)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {Directory}", directory);
        }
    }
}
