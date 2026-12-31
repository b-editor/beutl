using System.Diagnostics;

namespace Beutl.IO;

// Keep the destination intact until the writer has closed a complete output. The staging
// directory lives beside it so publication is a same-filesystem rename, including overwrites.
internal sealed class StagedOutputFile : IDisposable
{
    private readonly string _directory;
    private bool _keepDirectory;

    public StagedOutputFile(string destinationPath)
    {
        string requestedPath = Path.GetFullPath(destinationPath);
        var destination = new FileInfo(requestedPath);
        DestinationPath = destination.LinkTarget is null
            ? requestedPath
            : destination.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
        string parent = Path.GetDirectoryName(DestinationPath)!;
        if (!Directory.Exists(parent))
            throw new DirectoryNotFoundException(parent);

        _directory = Path.Combine(parent, $".beutl-output-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(_directory);
        else
            Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Preserve the filename/extension: encoders use them to select the container format.
        TemporaryPath = Path.Combine(_directory, Path.GetFileName(requestedPath));
    }

    public string DestinationPath { get; }

    public string TemporaryPath { get; }

    // An export may have taken long to encode, so its whole output stays where the failure says when it cannot be published.
    internal bool KeepsUnpublishedOutput { get; init; }

    // Nobody allowed to replace a file, so publishing fails where one is, also under the names an encoder made up.
    internal bool KeepsExistingFiles { get; init; }

    public void Commit(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RefuseExisting([DestinationPath], TemporaryPath);
        try
        {
            if (!OperatingSystem.IsWindows() && File.Exists(DestinationPath))
            {
                // Read at publication time: permissions can change while an encoder is running.
                // A failure to preserve them must leave the previous output intact.
                File.SetUnixFileMode(TemporaryPath, File.GetUnixFileMode(DestinationPath));
            }

            Move(TemporaryPath, DestinationPath);
        }
        catch (Exception ex) when (KeepsUnpublishedOutput && ex is (IOException or UnauthorizedAccessException)
                                   && File.Exists(TemporaryPath))
        {
            throw KeepOutput(ex, TemporaryPath);
        }
    }

    /// <summary>
    /// Publishes files written directly in the staging directory, each beside the destination under its own
    /// name, and returns where they went. <see cref="TemporaryPath"/> goes to <see cref="DestinationPath"/>.
    /// </summary>
    /// <remarks>
    /// Every file is checked before the first one moves, and a failure part way puts back what was already
    /// replaced, so the destination folder ends up with all of the files or none. A previous file that cannot be
    /// put back stays in a folder the exception names, and so do the new files when
    /// <see cref="KeepsUnpublishedOutput"/> is set.
    /// </remarks>
    public IReadOnlyList<string> Commit(IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (string Source, string Destination)[] moves = [.. files.Select(GetMove)];
        // A chosen path that links to a name the encoder also wrote would lose one of the two.
        if (moves.DistinctBy(move => move.Destination).Count() != moves.Length)
            throw new InvalidOperationException("Several output files would be published to the same path.");

        if (moves is [{ Source: var only }] && only == TemporaryPath)
        {
            Commit(cancellationToken);
            return [DestinationPath];
        }

        RefuseExisting(moves.Select(move => move.Destination), _directory);
        string backups = Path.Combine(_directory, $".previous-{Guid.NewGuid():N}");
        var started = new Stack<(string Source, string Destination, string? Backup)>();
        try
        {
            Directory.CreateDirectory(backups);
            foreach ((string source, string destination) in moves)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var existing = new FileInfo(destination);
                if (!KeepsExistingFiles && (existing.Exists || existing.LinkTarget != null))
                {
                    if (!OperatingSystem.IsWindows() && existing.LinkTarget == null)
                        File.SetUnixFileMode(source, File.GetUnixFileMode(destination));

                    string backup = Path.Combine(backups, Path.GetFileName(source));
                    File.Move(destination, backup);
                    started.Push((source, destination, backup));
                    File.Move(source, destination);
                }
                else
                {
                    if (KeepsExistingFiles) Move(source, destination);
                    else File.Move(source, destination);
                    // Only now is the file there this one: a file that appeared since the check is not ours to delete.
                    started.Push((source, destination, null));
                }
            }
        }
        catch (Exception ex)
        {
            string[] stuck = [.. started
                .Where(item => !TryRestore(item.Source, item.Destination, item.Backup))
                .Select(item => item.Destination)];
            if (stuck.Length == 0)
            {
                if (!KeepsUnpublishedOutput || ex is not (IOException or UnauthorizedAccessException))
                    throw;

                DeleteDirectory(backups);
                throw KeepOutput(ex, _directory);
            }

            // The staging directory now holds the only copy of what could not be put back.
            _keepDirectory = true;
            throw new IOException(
                $"The output could not be published, and these files could not be put back: {string.Join(", ", stuck)}. Any earlier versions are in '{backups}'.",
                ex);
        }

        // Here and not in Dispose, which runs on the UI thread: a long sequence replaces many files.
        DeleteDirectory(backups);
        return [.. moves.Select(move => move.Destination)];
    }

    private void RefuseExisting(IEnumerable<string> destinations, string output)
    {
        if (!KeepsExistingFiles || destinations.FirstOrDefault(Path.Exists) is not { } existing) return;

        var failure = new ExistingOutputException(existing);
        throw KeepsUnpublishedOutput ? KeepOutput(failure, output) : failure;
    }

    // A file can appear after the check.
    private void Move(string source, string destination)
    {
        try
        {
            File.Move(source, destination, overwrite: !KeepsExistingFiles);
        }
        catch (IOException) when (KeepsExistingFiles && Path.Exists(destination) && File.Exists(source))
        {
            throw new ExistingOutputException(destination);
        }
    }

    private (string Source, string Destination) GetMove(string file)
    {
        string source = Path.GetFullPath(file);
        if (Path.GetDirectoryName(source) != _directory)
            throw new InvalidOperationException($"'{file}' is not in the output's staging directory, so it cannot be published.");
        if (!File.Exists(source))
            throw new FileNotFoundException("An output file was not written.", source);

        // Only the path the user chose follows a link. The others are names an encoder made up, so one that
        // happens to be a link is replaced rather than written through to wherever it points.
        return (source, source == TemporaryPath
            ? DestinationPath
            : Path.Combine(Path.GetDirectoryName(DestinationPath)!, Path.GetFileName(source)));
    }

    // Another program holding a published file open is what makes this fail in practice, which a test cannot arrange.
    internal Action<string, string, string?> RestoreFile { private get; init; } = static (source, destination, backup) =>
    {
        var published = new FileInfo(destination);
        if (published.Exists || published.LinkTarget != null)
            File.Move(destination, source);

        if (backup != null)
            File.Move(backup, destination, overwrite: true);
    };

    private bool TryRestore(string source, string destination, string? backup)
    {
        try
        {
            RestoreFile(source, destination, backup);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Failed to restore output {0}: {1}", destination, ex.Message);
            return false;
        }
    }

    private UnpublishedOutputException KeepOutput(Exception failure, string location)
    {
        _keepDirectory = true;
        return new UnpublishedOutputException(location, failure);
    }

    // Callers that hide exception messages, such as the agent tools, still report where the output is.
    internal sealed class UnpublishedOutputException(string keptPath, Exception failure)
        : IOException($"The output could not be published and is kept in '{keptPath}'. {failure.Message}", failure)
    {
        public string KeptPath { get; } = keptPath;
    }

    internal sealed class ExistingOutputException(string path) : IOException($"'{path}' exists already.")
    {
        public string ExistingPath { get; } = path;
    }

    public void Dispose()
    {
        if (!_keepDirectory)
            DeleteDirectory(_directory);
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup must not mask the original failure or turn a published output into a failure.
            Trace.TraceWarning("Failed to remove output staging directory {0}: {1}", directory, ex.Message);
        }
    }
}
