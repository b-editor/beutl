using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beutl.IO;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

public sealed partial class AgentThreadStore
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentThreadStore>();
    private static readonly ConcurrentDictionary<string, Task<bool>> s_folderMoves = new();
    private readonly ConcurrentDictionary<string, ProjectFolder> _projectFolders = new();

    private readonly ConcurrentDictionary<string, string[]> _projectScenes = new();

    private sealed record ProjectFolder(DateTime WriteTime, long Length, string Directory);

    // Named after the Id the project's file keeps, so a moved or renamed project keeps its threads.
    internal string ProjectDirectory(string projectPath)
    {
        string path = CanonicalPath(projectPath);
        var file = new FileInfo(path);
        _projectFolders.TryGetValue(path, out var known);
        if (!file.Exists)
            return known?.Directory ?? PathDirectory(path);
        if (known is not null && known.WriteTime == file.LastWriteTimeUtc && known.Length == file.Length)
            return known.Directory;

        Guid? id;
        try
        {
            id = ReadProjectId(path);
        }
        catch (Exception ex) when (known is not null && ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return known.Directory;
        }
        string directory = id is { } value ? Path.Combine(_root, value.ToString("N")) : PathDirectory(path);
        _projectFolders[path] = new(file.LastWriteTimeUtc, file.Length, directory);
        return directory;
    }

    // The folder that holds the project's threads, if it can be told without waiting for a lock; null when the
    // project file is absent or unreadable and its folder was never seen. A folder that may have moved with the
    // project's Id is not known.
    internal string? ProjectDirectoryIfKnown(string projectPath)
    {
        string path = CanonicalPath(projectPath);
        var file = new FileInfo(path);
        _projectFolders.TryGetValue(path, out var known);
        if (!file.Exists)
            return known?.Directory;
        if (known is not null && known.WriteTime == file.LastWriteTimeUtc && known.Length == file.Length)
            return known.Directory;

        Guid? id;
        try
        {
            id = ReadProjectId(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return known?.Directory;
        }
        string directory = id is { } value ? Path.Combine(_root, value.ToString("N")) : PathDirectory(path);
        _projectFolders[path] = new(file.LastWriteTimeUtc, file.Length, directory);
        return directory;
    }

    // Earlier builds kept the threads in a folder named after the project's path; the first use moves them in.
    internal async Task<string> OpenProjectDirectoryAsync(string projectPath)
    {
        string directory = ProjectDirectory(projectPath);
        string former = PathDirectory(CanonicalPath(projectPath));
        if (former != directory && Directory.Exists(former))
            await s_folderMoves.GetOrAdd(former, _ => MoveThreadsAsync(former, directory)).ConfigureAwait(false);
        if (_projectScenes.TryGetValue(CanonicalPath(projectPath), out string[]? scenes))
        {
            foreach (string scene in scenes)
                await JoinSceneThreadsAsync(scene, directory).ConfigureAwait(false);
        }
        return directory;
    }

    // A scene edited outside a project keeps its threads under its own Id; they join the project that has it.
    internal void SetProjectScenes(string projectPath, IEnumerable<string> scenePaths)
        => _projectScenes[CanonicalPath(projectPath)] = [.. scenePaths];

    private async Task JoinSceneThreadsAsync(string scenePath, string directory)
    {
        string own;
        try
        {
            own = ProjectDirectory(scenePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            s_logger.LogWarning(ex, "Could not look for the agent threads of a scene.");
            return;
        }

        if (own == directory || !Directory.Exists(own))
            return;

        // The scene can be edited on its own again, so the next look moves what was written then. One that kept an unsent
        // thread is left alone until the next start: a tab of the project would type over a draft that joined under it.
        if (await s_folderMoves.GetOrAdd(own, _ => MoveThreadsAsync(own, directory, leavesUnsent: true)).ConfigureAwait(false))
            s_folderMoves.TryRemove(own, out _);
    }

    private static string CanonicalPath(string projectPath)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        return OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
    }

    private string PathDirectory(string canonicalPath)
        => Path.Combine(_root, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPath))));

    private static Guid? ReadProjectId(string path)
    {
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);
        return document.RootElement is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty("Id", out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out Guid value)
            ? value
            : null;
    }

    // With leavesUnsent, a new thread that is not sent yet stays in source when target has one too, and false is returned.
    private static async Task<bool> MoveThreadsAsync(string source, string target, bool leavesUnsent = false)
    {
        try
        {
            await using (var targetLock = await LockAsync(target, CancellationToken.None).ConfigureAwait(false))
            await using (var sourceLock = await LockAsync(source, CancellationToken.None).ConfigureAwait(false))
            {
                var moved = await ReadIndexAsync(source, CancellationToken.None).ConfigureAwait(false);
                var threads = await ReadIndexAsync(target, CancellationToken.None).ConfigureAwait(false);
                foreach (var thread in moved)
                {
                    // Each step can run again after a crash: a moved transcript or a listed thread is left as it is.
                    if (File.Exists(TimelinePath(source, thread.Id)) && !File.Exists(TimelinePath(target, thread.Id)))
                        File.Move(TimelinePath(source, thread.Id), TimelinePath(target, thread.Id));
                    if (!threads.Exists(existing => existing.Id == thread.Id))
                        threads.Add(thread);
                }
                if (moved.Count > 0)
                    await WriteIndexAsync(target, threads, CancellationToken.None).ConfigureAwait(false);

                string sourceDrafts = Path.Combine(source, "drafts.json");
                Dictionary<string, AgentDraftEntry> left = [];
                if (File.Exists(sourceDrafts))
                {
                    string targetDrafts = Path.Combine(target, "drafts.json");
                    var drafts = await AgentDraftStore.ReadAsync(targetDrafts, CancellationToken.None).ConfigureAwait(false);
                    foreach (var (key, entry) in await AgentDraftStore.ReadAsync(sourceDrafts, CancellationToken.None).ConfigureAwait(false))
                    {
                        if (!drafts.TryAdd(key, entry) && leavesUnsent && key == AgentDraftStore.DefaultDraftKey)
                            left[key] = entry;
                    }
                    await WriteJsonAtomicAsync(targetDrafts, drafts, CancellationToken.None).ConfigureAwait(false);
                }
                File.Delete(Path.Combine(source, "index.json"));
                if (left.Count > 0)
                {
                    await WriteJsonAtomicAsync(sourceDrafts, left, CancellationToken.None).ConfigureAwait(false);
                    return false;
                }
                File.Delete(sourceDrafts);
            }
            Directory.Delete(source, recursive: true);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not move agent threads into their project's folder.");
        }
        return true;
    }

    private static string TimelinePath(string directory, Guid id) => Path.Combine(directory, $"{id:N}.jsonl");

    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectoryMode = PrivateFileMode | UnixFileMode.UserExecute;

    internal static async Task<FileStream> LockAsync(string directory, CancellationToken cancellationToken)
    {
        CreatePrivateDirectory(directory);
        string path = Path.Combine(directory, ".lock");
        var options = CreatePrivateFileOptions(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, options);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(30, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static async Task WriteJsonAtomicAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            CreatePrivateDirectory(directory);
        await WriteStagedAsync(path, stream => JsonSerializer.SerializeAsync(stream, value, AgentJson.StoredOptions, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteStagedAsync(string path, Func<FileStream, Task> write, CancellationToken cancellationToken)
    {
        using var output = new StagedOutputFile(path);
        var options = CreatePrivateFileOptions(FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
        await using (var stream = new FileStream(output.TemporaryPath, options))
            await write(stream).ConfigureAwait(false);
        output.Commit(cancellationToken);
    }

    private static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }
        if (Path.GetDirectoryName(directory) is { Length: > 0 } parent && !Directory.Exists(parent))
            Directory.CreateDirectory(parent, PrivateDirectoryMode);
        Directory.CreateDirectory(directory, PrivateDirectoryMode);
    }

    private static FileStreamOptions CreatePrivateFileOptions(
        FileMode mode, FileAccess access, FileShare share, FileOptions options = FileOptions.None)
    {
        var result = new FileStreamOptions { Mode = mode, Access = access, Share = share, Options = options };
        if (!OperatingSystem.IsWindows())
            result.UnixCreateMode = PrivateFileMode;
        return result;
    }

    private static async Task<List<AgentThreadMetadata>> ReadIndexAsync(string directory, CancellationToken cancellationToken)
    {
        string path = Path.Combine(directory, "index.json");
        if (!File.Exists(path))
            return [];
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<List<AgentThreadMetadata>>(stream, AgentJson.StoredOptions, cancellationToken)
            .ConfigureAwait(false) ?? throw new JsonException("Expected an agent thread index.");
    }

    private static Task WriteIndexAsync(
        string directory, List<AgentThreadMetadata> threads, CancellationToken cancellationToken)
        => WriteJsonAtomicAsync(Path.Combine(directory, "index.json"), threads, cancellationToken);

    private static async Task WriteTimelineAsync(
        string path, IEnumerable<AgentTimelineEvent> entries, CancellationToken cancellationToken)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            CreatePrivateDirectory(directory);
        await WriteStagedAsync(path, async stream =>
        {
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await JsonSerializer.SerializeAsync<AgentTimelineEvent>(stream, entry, AgentJson.StoredOptions, cancellationToken)
                    .ConfigureAwait(false);
                stream.WriteByte((byte)'\n');
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AppendTimelineFileAsync(string directory, AgentTimelineEvent entry, CancellationToken cancellationToken)
    {
        CreatePrivateDirectory(directory);
        string path = TimelinePath(directory, entry.ThreadId);
        var options = CreatePrivateFileOptions(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
        await using var stream = new FileStream(path, options);
        RepairIncompleteLine(stream);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(entry, AgentJson.StoredOptions);
        cancellationToken.ThrowIfCancellationRequested();
        long start = stream.Position;
        try
        {
            await stream.WriteAsync(json).ConfigureAwait(false);
            stream.WriteByte((byte)'\n');
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch
        {
            stream.SetLength(start);
            throw;
        }
    }

    private static async Task<List<AgentTimelineEvent>> ReadTimelineFileAsync(string path, CancellationToken cancellationToken)
    {
        var entries = new List<AgentTimelineEvent>();
        int number = 0;
        await foreach (var line in ReadTimelineLinesAsync(path, cancellationToken).ConfigureAwait(false))
        {
            number++;
            try
            {
                entries.Add(ThreadFilePaths.Resolve(JsonSerializer.Deserialize<AgentTimelineEvent>(line, AgentJson.StoredOptions)
                    ?? throw new JsonException("Expected a timeline event.")));
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                // A line from another version, or a damaged one, must not hide the rest of the thread.
                s_logger.LogWarning(ex, "Skipped line {Line} of agent transcript {File} that could not be read.",
                    number, Path.GetFileName(path));
            }
        }
        return entries;
    }

    private static async IAsyncEnumerable<string> ReadTimelineLinesAsync(
        string path, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            yield break;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        bool complete = stream.Length == 0 || stream.ReadByteAtEnd() == '\n';
        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        while (line != null)
        {
            string? next = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (!complete && next == null)
                yield break;
            yield return line;
            line = next;
        }
    }

    private static void RepairIncompleteLine(FileStream stream)
    {
        if (stream.Length == 0 || stream.ReadByteAtEnd() == '\n')
            return;

        Span<byte> buffer = stackalloc byte[4096];
        long end = stream.Length;
        while (end > 0)
        {
            int count = (int)Math.Min(end, buffer.Length);
            long offset = end - count;
            stream.Position = offset;
            stream.ReadExactly(buffer[..count]);
            int lastNewline = buffer[..count].LastIndexOf((byte)'\n');
            if (lastNewline >= 0)
            {
                stream.Position = offset + lastNewline + 1;
                stream.SetLength(stream.Position);
                return;
            }
            end = offset;
        }
        stream.SetLength(0);
        stream.Position = 0;
    }
}

file static class TimelineStreamExtensions
{
    internal static int ReadByteAtEnd(this FileStream stream)
    {
        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte();
    }
}
