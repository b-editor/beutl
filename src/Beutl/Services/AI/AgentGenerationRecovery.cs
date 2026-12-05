using System.Text;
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
        PruneExpired(Path.GetDirectoryName(path)!);
        // Use the resolved inputs that name the service request. A changed resolution must never
        // send the same caller action under a different idempotency key.
        return MatchesOrSaveFile(path, GenerativeFingerprint.Combine([operation, .. parts]));
    }

    public static void SaveServiceKey(string recoveryStorePath, string requestSeed, string serviceKey)
    {
        string path = GetPath(recoveryStorePath, requestSeed, ".key");
        PruneExpired(Path.GetDirectoryName(path)!);
        if (!MatchesOrSaveFile(path, serviceKey))
            throw new InvalidDataException("The service key for this generation changed.");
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
                if (Path.GetExtension(path) is not (".fingerprint" or ".key"))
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
        string? serviceKey = File.Exists(path) ? File.ReadAllText(path) : null;
        AiPendingAttempt? pending = context.Store.PendingFor(accountId, operation).FirstOrDefault(attempt =>
            attempt.Operation == operation && (serviceKey is not null
                ? attempt.Key == serviceKey
                : attempt.Fingerprint.StartsWith(requestSeed + "-", StringComparison.Ordinal)));
        return pending ?? (serviceKey is null ? null : new AiPendingAttempt(accountId, operation, requestSeed, serviceKey));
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

        return File.ReadAllText(path) == value;
    }
}
