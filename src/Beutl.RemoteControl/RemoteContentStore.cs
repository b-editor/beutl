using System.Security.Cryptography;

namespace Beutl.RemoteControl;

// What other computers have sent, each under the SHA-256 of its contents. It stays for the next time, so that only what
// has changed is sent again.
public sealed class RemoteContentStore : IRemoteContentTarget
{
    private readonly string _directory;
    private readonly object _gate = new();
    // Contents that someone is getting. Another transfer that needs the same ones waits for them.
    private readonly Dictionary<string, TaskCompletionSource> _receiving = [];

    public RemoteContentStore(string directory) => _directory = directory;

    // Where the contents are once they are here.
    public string GetPath(RemoteContent content) => Path.Combine(_directory, content.Sha256);

    public bool Contains(RemoteContent content) => new FileInfo(GetPath(content)) is { Exists: true } file && file.Length == content.Size;

    // How many bytes of the contents are not here yet, or null when they are here in full. Asking keeps them for another while.
    // Zero means that all bytes are here, but nobody has checked them yet, as when Beutl ended at that moment.
    public long? GetMissing(RemoteContent content)
    {
        string path = GetPath(content);
        if (Contains(content))
        {
            Keep(path);
            return null;
        }
        var partial = new FileInfo(RemotePartialContent.GetPath(path, content));
        if (!partial.Exists) return content.Size;
        long missing = Math.Max(0, content.Size - partial.Length);
        Keep(partial.FullName);
        return missing;
    }

    private static void Keep(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is pruned earlier then, and sent again.
        }
    }

    // How many bytes fit on the drive.
    public long GetFreeSpace()
    {
        if (FreeSpace is { } space) return space;
        string? path = Path.GetFullPath(_directory);
        while (path is not null && !Directory.Exists(path)) path = Path.GetDirectoryName(path);
        try { return new DriveInfo(path ?? _directory).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Nothing is known about it, as with some network drives. Writing says it then.
            return long.MaxValue;
        }
    }

    // In place of what the drive has, for tests.
    internal long? FreeSpace { get; set; }

    // Deletes what nobody has used for that long, and what has not arrived in full in that time.
    public void Prune(TimeSpan unused)
    {
        if (!Directory.Exists(_directory)) return;
        DateTime limit = DateTime.UtcNow - unused;
        foreach (string path in Directory.EnumerateFiles(_directory))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(path) < limit) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use, or for the next time.
            }
        }
    }

    async Task<bool> IRemoteContentTarget.BeginAsync(RemoteContentFile file, CancellationToken cancellationToken)
    {
        while (true)
        {
            TaskCompletionSource? other;
            lock (_gate)
            {
                if (Contains(file.Content)) return false;
                if (!_receiving.TryGetValue(file.Content.Sha256, out other))
                {
                    _receiving[file.Content.Sha256] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    return true;
                }
            }
            await other.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    void IRemoteContentTarget.Arrive(RemoteContentFile file, long there) { }

    void IRemoteContentTarget.End(RemoteContentFile file, bool isHere)
    {
        TaskCompletionSource? done;
        lock (_gate) _receiving.Remove(file.Content.Sha256, out done);
        done?.TrySetResult();
    }
}

// Contents on their way into a file. They are in a file beside it until they are complete, which stays when the connection
// drops, and the next attempt goes on from there.
internal sealed class RemotePartialContent : IAsyncDisposable
{
    private const int BufferSize = 1024 * 1024;
    private readonly RemoteContent _content;
    private readonly string _path;
    private readonly FileStream _file;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _disposed;

    private RemotePartialContent(RemoteContent content, string path, FileStream file)
    {
        _content = content;
        _path = path;
        _file = file;
    }

    // The hash in the name keeps what arrived earlier from going on with other contents.
    internal static string GetPath(string path, RemoteContent content)
        => content.IsValid ? $"{path}.{content.Sha256[..16]}.part" : throw new ArgumentException("These are no contents.", nameof(content));

    // Whether a part of the contents was here before.
    internal bool WasStarted { get; private set; }

    // How many bytes are here.
    internal long Received { get; private set; }

    internal long Missing => _content.Size - Received;

    internal static async Task<RemotePartialContent> OpenAsync(RemoteContent content, string path, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var file = new FileStream(GetPath(path, content), new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        });
        var partial = new RemotePartialContent(content, path, file);
        try
        {
            await partial.ReadAsync(cancellationToken).ConfigureAwait(false);
            return partial;
        }
        catch
        {
            await partial.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // The hash is of all the contents, so what arrived earlier is read again.
    private async Task ReadAsync(CancellationToken cancellationToken)
    {
        if (_file.Length > _content.Size) _file.SetLength(0);
        if (_file.Length == 0) return;
        byte[] buffer = new byte[Math.Min(BufferSize, _file.Length)];
        int read;
        while ((read = await _file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            _hash.AppendData(buffer, 0, read);
            Received += read;
            WasStarted = true;
        }
    }

    internal async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        await _file.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        _hash.AppendData(data.Span);
        Received += data.Length;
    }

    // Puts the contents in place. False when they are not what they were to be, and the next attempt starts over.
    internal async Task<bool> CompleteAsync()
    {
        bool matches = Missing == 0 && Convert.ToHexStringLower(_hash.GetHashAndReset()) == _content.Sha256;
        string partial = _file.Name;
        await DisposeAsync().ConfigureAwait(false);
        if (matches)
        {
            // Who may read a file does not change with its contents.
            if (!OperatingSystem.IsWindows() && File.Exists(_path)) File.SetUnixFileMode(partial, File.GetUnixFileMode(_path));
            File.Move(partial, _path, overwrite: true);
        }
        else
        {
            File.Delete(partial);
        }
        return matches;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _file.DisposeAsync().ConfigureAwait(false);
        _hash.Dispose();
    }
}
