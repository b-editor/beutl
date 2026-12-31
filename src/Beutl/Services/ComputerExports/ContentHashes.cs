using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ComputerExports;

// The hashes by which computers know the contents of files. Reading a file for its hash takes as long as copying it, so they
// are remembered for as long as the file has the same size and time. Without a path they are only kept in memory.
internal sealed class ContentHashes(string? path)
{
    private const int BufferSize = 1024 * 1024;
    private const int MaxEntries = 20_000;
    private readonly ILogger _logger = Log.CreateLogger<ContentHashes>();
    private readonly Lazy<ConcurrentDictionary<string, Entry>> _entries = new(() => Read(path));
    private readonly Lock _saving = new();

    // Used is the day on which the hash was last asked for, counted from the year 1.
    private sealed record Entry(string Sha256, long Size, long Time, int Used);

    // Null when the file has not been read as it is now.
    public RemoteContent? Find(string file)
    {
        var info = new FileInfo(file);
        return info.Exists && _entries.Value.TryGetValue(info.FullName, out Entry? entry)
            && entry.Size == info.Length && entry.Time == info.LastWriteTimeUtc.Ticks
            ? new RemoteContent(entry.Sha256, entry.Size)
            : null;
    }

    public async Task<RemoteContent> GetAsync(string file, CancellationToken cancellationToken)
    {
        var info = new FileInfo(file);
        // Before it is read: one that is written meanwhile is read again the next time.
        (long size, long time) = (info.Length, info.LastWriteTimeUtc.Ticks);
        RemoteContent content = Find(file) ?? await ComputeAsync(file, cancellationToken).ConfigureAwait(false);
        if (content.Size == size)
            _entries.Value[info.FullName] = new Entry(content.Sha256, size, time, DateOnly.FromDateTime(DateTime.UtcNow).DayNumber);

        return content;
    }

    // For a file that has just been made of these contents.
    public void Remember(string file, RemoteContent content)
    {
        var info = new FileInfo(file);
        if (info.Exists && info.Length == content.Size)
            _entries.Value[info.FullName] = new Entry(content.Sha256, info.Length, info.LastWriteTimeUtc.Ticks, DateOnly.FromDateTime(DateTime.UtcNow).DayNumber);
    }

    // Files that have been read before and still have these contents, by hash.
    public ILookup<string, string> FindFiles(IReadOnlySet<string> hashes)
        => _entries.Value.Where(entry => hashes.Contains(entry.Value.Sha256) && Find(entry.Key) is not null).ToLookup(entry => entry.Value.Sha256, entry => entry.Key);

    // For a file whose size and time tell nothing of its contents.
    public void Forget(string file) => _entries.Value.TryRemove(Path.GetFullPath(file), out _);

    public void Save()
    {
        if (path is null || !_entries.IsValueCreated) return;
        try
        {
            var kept = _entries.Value.OrderByDescending(pair => pair.Value.Used).Take(MaxEntries).ToDictionary();
            lock (_saving)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                JsonHelper.WriteAtomically(path, writer => JsonSerializer.Serialize(writer, kept), journal: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save the hashes of files.");
        }
    }

    private static ConcurrentDictionary<string, Entry> Read(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path)
                && JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllBytes(path)) is { } entries)
                return new ConcurrentDictionary<string, Entry>(entries, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The files are read again.
        }

        return new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);
    }

    public static async Task<RemoteContent> ComputeAsync(string file, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(file, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        });
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long size = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                size += read;
            }

            return new RemoteContent(Convert.ToHexStringLower(hash.GetHashAndReset()), size);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
