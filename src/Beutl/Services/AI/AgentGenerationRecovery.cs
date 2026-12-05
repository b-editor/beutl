using System.Text;
using System.Threading;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Logging;
using Beutl.NodeGraph.Generative;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.AI;

internal static class AgentGenerationRecovery
{
    // A requestKey recovers a request only within the app session that sent it, so a month is far
    // longer than any retry can need. Files older than this are from sessions that can no longer
    // refer to them and are removed instead of growing the directory without a limit (#4930).
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private static readonly ILogger s_logger = Log.CreateLogger(typeof(AgentGenerationRecovery));

    public static bool MatchesOrSave(string recoveryStorePath, string requestSeed, string operation, string?[] parts)
    {
        string path = GetPath(recoveryStorePath, requestSeed, ".fingerprint");
        using FileStream guard = AcquireLock(Path.GetDirectoryName(path)!);
        PruneExpired(Path.GetDirectoryName(path)!);
        // Use the resolved inputs that name the service request. A changed resolution must never
        // send the same caller action under a different idempotency key.
        return MatchesOrSaveFile(path, GenerativeFingerprint.Combine([operation, .. parts]));
    }

    public static void SaveServiceKey(string recoveryStorePath, string requestSeed, string serviceKey)
    {
        string path = GetPath(recoveryStorePath, requestSeed, ".key");
        using FileStream guard = AcquireLock(Path.GetDirectoryName(path)!);
        PruneExpired(Path.GetDirectoryName(path)!);
        if (!MatchesOrSaveFile(path, serviceKey))
            throw new InvalidDataException("The service key for this generation changed.");
    }

    // Serializes pruning with every reader and writer, including another Beutl instance. The lock
    // is held only for the short file operations below.
    private static FileStream AcquireLock(string directory)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, ".recovery.lock");
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(10);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                s_logger.LogError(ex, "Could not lock the agent generation recovery files.");
                throw;
            }
        }
    }

    private static FileStream? TryAcquireLookupLock(string directory)
    {
        try
        {
            return AcquireLock(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not lock the agent generation recovery files; skipping recovery lookup.");
            return null;
        }
    }

    // Best effort: a file another process still uses or an unreadable directory must not fail the
    // generation that calls this.
    private static void PruneExpired(string directory)
    {
        DateTime cutoff = DateTime.UtcNow - Retention;
        try
        {
            if (!Directory.Exists(directory))
                return;
            foreach (string path in Directory.EnumerateFiles(directory))
            {
                if (Path.GetExtension(path) is not (".fingerprint" or ".key" or ".tmp"))
                    continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                        File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    s_logger.LogWarning(ex, "Could not delete an expired agent generation recovery file.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not clean up expired agent generation recovery files.");
        }
    }

    public static AiPendingAttempt? FindAttempt(AiRequestRecoveryContext context, string accountId, string operation, string requestSeed)
    {
        string path = GetPath(context.Store.StoragePath, requestSeed, ".key");
        using FileStream? guard = TryAcquireLookupLock(Path.GetDirectoryName(path)!);
        // A lookup that cannot lock is a miss: the caller starts a new attempt rather than failing the generation.
        if (guard is null)
            return null;

        bool expired = File.Exists(path) && File.GetLastWriteTimeUtc(path) < DateTime.UtcNow - Retention;
        PruneExpired(Path.GetDirectoryName(path)!);
        // An expired key must not recover the job it named: its retention ended with the session that wrote it.
        if (expired)
            return null;

        string? serviceKey = TryReadServiceKey(path);
        // A pending job can be looked up again while it still runs: this use keeps the key inside the window.
        if (serviceKey is not null)
            RefreshRetention(path);
        AiPendingAttempt? pending = context.Store.PendingFor(accountId, operation).FirstOrDefault(attempt =>
            attempt.Operation == operation && (serviceKey is not null
                ? attempt.Key == serviceKey
                : attempt.Fingerprint.StartsWith(requestSeed + "-", StringComparison.Ordinal)));
        return pending ?? (serviceKey is null ? null : new AiPendingAttempt(accountId, operation, requestSeed, serviceKey));
    }

    private static string? TryReadServiceKey(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file that vanished or cannot be read is no recovery: the caller starts a new attempt.
            s_logger.LogWarning(ex, "Could not read an agent generation recovery file.");
            return null;
        }
    }

    // Best effort: the key stays usable even when its timestamp cannot be refreshed.
    private static void RefreshRetention(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not refresh an agent generation recovery file.");
        }
    }

    private static string GetPath(string recoveryStorePath, string requestSeed, string extension)
        => Path.Combine(Path.GetDirectoryName(recoveryStorePath)!, "agent-generations",
            GenerativeFingerprint.Combine([requestSeed]) + extension);

    private static bool MatchesOrSaveFile(string path, string value)
    {
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                using (FileStream stream = StorageWriteTransaction.CreateTemporaryFile(temporary, path, privateContents: true))
                {
                    stream.Write(Encoding.UTF8.GetBytes(value));
                    stream.Flush(flushToDisk: true);
                }

                StorageWriteTransaction.MoveIntoPlace(temporary, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another app instance recorded this key first.
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        if (File.ReadAllText(path) != value)
            return false;

        // A key in active use stays inside the retention window, even when the app session outlives it.
        RefreshRetention(path);
        return true;
    }
}
