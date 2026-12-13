using System.Security.Cryptography;

namespace Beutl.Serialization;

// Only attached to a loaded editor project. A file session can write the same path in this process,
// so only a write from this particular copy advances its baseline.
internal sealed class ProjectFileGuard(string path, string? expected, Action<string?> report)
{
    private readonly object _gate = new();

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
            if (current == expected) return true;
        }

        report(current);
        return false;
    }

    // Check at publication too: serializing a project can itself write many files.
    internal void Publish(string temporary, string destination)
    {
        lock (_gate)
        {
            if (destination != path)
            {
                StorageWriteTransaction.MoveIntoPlace(temporary, destination, overwrite: true, isCompatibilityGate: true);
                return;
            }

            string? written = Fingerprint(temporary);
            if (!Check()) throw new IOException($"The project file changed on disk: {path}");
            StorageWriteTransaction.MoveIntoPlace(temporary, destination, overwrite: true, isCompatibilityGate: true);
            string? previous = expected;
            expected = written;
            StorageWriteTransaction.Current?.OnRollback(() =>
            {
                lock (_gate) expected = previous;
            });
        }
    }

    // The confirmation covers exactly the version shown. A later external edit needs a new decision.
    internal void Overwrite(Project project, string? confirmed)
    {
        lock (_gate)
        {
            string? previous = expected;
            expected = confirmed;
            try
            {
                if (!Check())
                {
                    expected = previous;
                    return;
                }
                CoreSerializer.StoreToUri(project, project.Uri!, CoreSerializationMode.Write);
            }
            catch
            {
                expected = previous;
                throw;
            }
        }
    }
}
