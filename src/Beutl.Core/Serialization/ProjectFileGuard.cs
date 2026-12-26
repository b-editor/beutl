using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Beutl.Serialization;

internal sealed class ProjectFileConflictException(string path)
    : IOException($"The project file changed on disk: {path}");

// Only attached to a loaded editor project. A file session can write the same path in this process,
// so only a write from this particular copy advances its baseline.
internal sealed class ProjectFileGuard(string path, string? expected, Action<string?> report)
{
    private static readonly StringComparer s_pathComparer = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

    private static readonly ConcurrentDictionary<string, object> s_publishLocks = new(s_pathComparer);

    private readonly object _gate = new();

    internal static object PublishLockFor(string file) =>
        s_publishLocks.GetOrAdd(Path.GetFullPath(file), static _ => new object());

    internal static string? Fingerprint(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal bool Check()
    {
        string? current;
        lock (_gate)
        {
            current = Fingerprint(path);
            if (current == expected)
                return true;
        }

        report(current);
        return false;
    }

    // Check at publication too: serializing a project can itself write many files.
    // Serialize in-process writers to the same project file across the check and atomic replacement.
    internal void Publish(string temporary, string destination)
    {
        lock (PublishLockFor(destination))
            lock (_gate)
            {
                if (!s_pathComparer.Equals(Path.GetFullPath(destination), Path.GetFullPath(path)))
                {
                    StorageWriteTransaction.MoveIntoPlace(
                        temporary,
                        destination,
                        overwrite: true,
                        isCompatibilityGate: true
                    );
                    return;
                }

                string? written = Fingerprint(temporary);
                if (!Check())
                    throw new ProjectFileConflictException(path);
                StorageWriteTransaction.MoveIntoPlace(
                    temporary,
                    destination,
                    overwrite: true,
                    isCompatibilityGate: true
                );
                string? previous = expected;
                expected = written;
                StorageWriteTransaction.Current?.OnCompatibilityGateRestored(destination, () =>
                {
                    lock (_gate)
                        expected = previous;
                });
            }
    }

    // The confirmation covers exactly the version shown. A later external edit needs a new decision.
    internal bool Overwrite(Project project, string? confirmed)
    {
        lock (PublishLockFor(path))
            lock (_gate)
            {
                string? previous = expected;
                expected = confirmed;
                try
                {
                    if (!Check())
                    {
                        expected = previous;
                        return false;
                    }
                    CoreSerializer.StoreToUri(project, project.Uri!, CoreSerializationMode.Write);
                    return true;
                }
                catch
                {
                    expected = previous;
                    throw;
                }
            }
    }
}
