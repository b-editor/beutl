using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Agents;
using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Services;

// What the project list is made of. The app's implementation reads the recent list, the loaded projects, the agent
// runtime and the thumbnails; tests give their own.
internal interface IRemoteProjectSources
{
    // The recent project files, most recent first.
    Task<IReadOnlyList<string>> GetRecentProjectsAsync();

    // The project files loaded now, in any window, shown or in the background.
    Task<IReadOnlyList<string>> GetOpenProjectsAsync();

    IReadOnlyList<AgentThreadActivity> GetActiveThreads();

    Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string projectFile, CancellationToken cancellationToken);

    string GetThumbnailPath(string projectFile);

    // Raised when any of the above may have changed; the argument names the project file when only one is affected.
    event Action<string?>? Changed;
}

// The project list a phone opens on (#5525): the recent projects with what the list shows, without loading them, and
// what changed since. One catalog serves every phone.
internal sealed class RemoteProjectCatalog : IDisposable
{
    // As many as the start screen shows.
    internal const int MaxProjects = 100;

    // The largest picture projects/thumbnail sends, base64 included, with room for the rest of the message.
    internal const int MaxThumbnailBase64Bytes = RemoteProtocol.MaxMessageBytes - 4 * 1024;

    private static readonly ILogger s_logger = Log.CreateLogger<RemoteProjectCatalog>();
    private readonly IRemoteProjectSources _sources;
    private readonly TimeSpan _settle;
    private readonly SemaphoreSlim _build = new(1, 1);
    private readonly Dictionary<string, FileDetails> _files = new(PathComparer);
    private readonly Dictionary<string, (int Threads, int Unread)> _threads = new(PathComparer);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    // Which project file holds each project-file ID, so a copy's ID does not move to the other when the order changes.
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);
    // Project IDs held by open phone leases, so a copy entering or leaving the recent window cannot move an ID away
    // from a file a phone is holding.
    private readonly Dictionary<string, (string File, int Count)> _held = new(StringComparer.Ordinal);
    private IReadOnlyList<RemoteProject>? _published;
    private bool _refreshQueued;
    // Counts the changes, so a list or a count read across one is not taken as current.
    private long _changes;

    public RemoteProjectCatalog(IRemoteProjectSources sources, TimeSpan? settle = null)
    {
        _sources = sources;
        _settle = settle ?? TimeSpan.FromMilliseconds(200);
        _sources.Changed += OnSourcesChanged;
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // What changed since the list was last sent, coalesced over a short wait so a burst of events sends one message.
    public event Action<RemoteProjectsChanged>? Changed;

    public async Task<RemoteProjectList> ListAsync(CancellationToken cancellationToken)
    {
        long changes;
        lock (_gate) changes = _changes;
        IReadOnlyList<RemoteProject> projects = await BuildAsync(cancellationToken).ConfigureAwait(false);
        // Only the first list sets the baseline: later changes are measured from what every phone has been told, so a
        // second phone listing in the middle of a change cannot hide it from the first.
        bool refresh = false;
        lock (_gate)
        {
            if (_published is null)
            {
                _published = projects;
                // A change while the first list was read is sent once it is the baseline.
                refresh = _changes != changes && !_refreshQueued;
                _refreshQueued |= refresh;
            }
        }
        if (refresh)
            _ = RefreshAsync();
        return new RemoteProjectList(projects);
    }

    public async Task<RemoteThumbnail> GetThumbnailAsync(RemoteThumbnailParams parameters, CancellationToken cancellationToken)
    {
        if (parameters.MaxSize <= 0)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "maxSize must be positive.");
        string file = await GetFileAsync(parameters.Id, cancellationToken).ConfigureAwait(false);
        string path = _sources.GetThumbnailPath(file);
        if (ThumbnailVersion(path) is not { } version)
            throw new RemoteRpcException(RemoteErrorCodes.ThumbnailNotFound, "The project has no thumbnail.");
        if (parameters.Version == version)
            return new RemoteThumbnail(version, 0, 0);

        return await Task.Run(() => EncodeThumbnail(path, version, parameters.MaxSize), cancellationToken).ConfigureAwait(false)
            ?? throw new RemoteRpcException(RemoteErrorCodes.ThumbnailNotFound, "The project's thumbnail cannot be read.");
    }

    // The project file of a listed project; throws ProjectNotFound when the ID is not in the list. IDs are the list's, so
    // a copy of a project finds its own file.
    internal async Task<string> GetFileAsync(string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_held.TryGetValue(id, out var held) && File.Exists(held.File))
                return held.File;
        }
        await _build.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<string> recent = await _sources.GetRecentProjectsAsync()
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            // Only each file's own ID is needed. Describing the project, counting its threads and stating its thumbnail is
            // the list's work, and a scrub asks for the file on every seek.
            var assigned = await AssignIdsAsync<string>(recent,
                (file, ct) => new ValueTask<(string, string)>(Task.Run(() => (ReadId(file), file), ct)),
                cancellationToken).ConfigureAwait(false);
            return assigned.FirstOrDefault(entry => entry.Id == id).File
                   ?? throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound, "The project is not in the list.");
        }
        finally
        {
            _build.Release();
        }
    }

    internal static Guid ParseThreadId(string threadId)
        => Guid.TryParse(threadId, out Guid id) ? id
            : throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "threadId is not a thread ID.");

    internal bool TryHold(string id, string file)
    {
        file = Normalize(file);
        lock (_gate)
        {
            if (_held.TryGetValue(id, out var held) && PathComparer.Equals(held.File, file))
            {
                _held[id] = (file, held.Count + 1);
                return true;
            }
            if (_held.ContainsKey(id))
                return false;
            _held[id] = (file, 1);
            return true;
        }
    }

    internal void ReleaseHold(string id)
    {
        bool removed = false;
        lock (_gate)
        {
            if (!_held.TryGetValue(id, out var held))
                return;
            if (held.Count <= 1)
            {
                _held.Remove(id);
                removed = true;
            }
            else
                _held[id] = (held.File, held.Count - 1);
        }
        if (removed)
            OnSourcesChanged(null);
    }

    // The thread of a listed project; throws ThreadNotFound when the project does not have it.
    internal async Task<(string File, AgentThreadMetadata Thread)> FindThreadAsync(string projectId, string threadId,
        CancellationToken cancellationToken)
    {
        Guid id = ParseThreadId(threadId);
        string file = await GetFileAsync(projectId, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AgentThreadMetadata> threads = await _sources.ListThreadsAsync(file, cancellationToken).ConfigureAwait(false);
        return (file, threads.FirstOrDefault(thread => thread.Id == id)
            ?? throw new RemoteRpcException(RemoteErrorCodes.ThreadNotFound, "The thread is not in the project."));
    }

    private void OnSourcesChanged(string? projectFile)
    {
        lock (_gate)
        {
            _changes++;
            if (projectFile is not null)
            {
                string file = Normalize(projectFile);
                _threads.Remove(file);
                // Copies with the same project-file ID share their threads.
                if (_files.TryGetValue(file, out FileDetails? changed))
                {
                    foreach (var (other, details) in _files)
                    {
                        if (details.Id == changed.Id)
                            _threads.Remove(other);
                    }
                }
            }
            else
            {
                _threads.Clear();
            }

            // Nothing was sent yet, so there is nothing to tell a phone it changed.
            if (_published is null || _refreshQueued)
                return;
            _refreshQueued = true;
        }
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        try
        {
            await Task.Delay(_settle, _lifetime.Token).ConfigureAwait(false);
            lock (_gate) _refreshQueued = false;
            IReadOnlyList<RemoteProject> projects = await BuildAsync(_lifetime.Token).ConfigureAwait(false);
            RemoteProjectsChanged? change;
            lock (_gate)
            {
                change = Compare(_published ?? [], projects);
                _published = projects;
            }
            if (change is not null)
                Changed?.Invoke(change);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Disposed: no phone is told about it.
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not refresh the remote project list.");
        }
    }

    internal static RemoteProjectsChanged? Compare(IReadOnlyList<RemoteProject> before, IReadOnlyList<RemoteProject> after)
    {
        var old = before.ToDictionary(project => project.Id);
        var changed = after.Where(project => !old.TryGetValue(project.Id, out var previous) || previous != project).ToArray();
        var ids = after.Select(project => project.Id).ToHashSet();
        var removed = before.Where(project => !ids.Contains(project.Id)).Select(project => project.Id).ToArray();
        bool reordered = !before.Select(project => project.Id).SequenceEqual(after.Select(project => project.Id));
        return changed.Length == 0 && removed.Length == 0 && !reordered
            ? null
            : new RemoteProjectsChanged(changed, removed, [.. after.Select(project => project.Id)]);
    }

    private async Task<IReadOnlyList<RemoteProject>> BuildAsync(CancellationToken cancellationToken)
    {
        await _build.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<string> recent = await _sources.GetRecentProjectsAsync()
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            var (open, activity) = await GetStatesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            var assigned = await AssignIdsAsync<RemoteProject>(recent,
                async (file, ct) =>
                {
                    RemoteProject described = await DescribeAsync(file, open, activity, ct).ConfigureAwait(false);
                    return (described.Id, described);
                }, cancellationToken).ConfigureAwait(false);
            return [.. assigned.Select(entry => entry.Entry with { Id = entry.Id })];
        }
        finally
        {
            _build.Release();
        }
    }

    // Gives the recent files their list IDs in list order, so a copy's ID does not move to the other when the order
    // changes. read gives each file's own ID and what the caller keeps of it; both paths go through this loop so
    // _owners ends up the same whichever one ran last. Called with _build held, after the sources were read.
    private async Task<IReadOnlyList<(string File, string Id, T Entry)>> AssignIdsAsync<T>(
        IReadOnlyList<string> recent,
        Func<string, CancellationToken, ValueTask<(string OwnId, T Entry)>> read,
        CancellationToken cancellationToken)
    {
        string[] files = [.. recent.Select(Normalize).Distinct(PathComparer).Take(MaxProjects)];
        var listed = files.ToHashSet(PathComparer);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var assigned = new List<(string, string, T)>(files.Length);
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string ownId, T entry) = await read(file, cancellationToken).ConfigureAwait(false);
            string? heldIdForFile = null;
            lock (_gate)
            {
                foreach (var pair in _held)
                {
                    if (PathComparer.Equals(pair.Value.File, file))
                    {
                        heldIdForFile = pair.Key;
                        break;
                    }
                }
            }
            if (heldIdForFile is not null && ids.Add(heldIdForFile))
            {
                assigned.Add((file, heldIdForFile, entry));
                continue;
            }
            // A copy of a project keeps its ID; the one that did not have it first is told apart by its path. An
            // owner whose file is gone (the project was moved) no longer holds the ID.
            bool taken = _owners.TryGetValue(ownId, out string? owner) && !PathComparer.Equals(owner, file)
                         && listed.Contains(owner) && File.Exists(owner);
            lock (_gate)
            {
                if (_held.TryGetValue(ownId, out var heldForId) && !PathComparer.Equals(heldForId.File, file))
                    taken = true;
            }
            string id = !taken && ids.Add(ownId) ? ownId : PathId(file);
            if (id == ownId)
                _owners[id] = file;
            ids.Add(id);
            assigned.Add((file, id, entry));
        }
        return assigned;
    }

    // The entry of one project as the list shows it now, with the list's ID.
    internal async Task<RemoteProject> DescribeAsync(string file, CancellationToken cancellationToken)
    {
        string path = Normalize(file);
        string? heldId = null;
        lock (_gate)
        {
            foreach (var pair in _held)
            {
                if (PathComparer.Equals(pair.Value.File, path))
                {
                    heldId = pair.Key;
                    break;
                }
            }
        }
        if (heldId is not null)
        {
            var (heldOpen, heldActivity) = await GetStatesAsync().ConfigureAwait(false);
            RemoteProject described = await DescribeAsync(path, heldOpen, heldActivity, cancellationToken).ConfigureAwait(false);
            return described with { Id = heldId };
        }
        if ((await BuildAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(project => PathComparer.Equals(project.Path, path)) is { } listed)
            return listed;
        var (open, activity) = await GetStatesAsync().ConfigureAwait(false);
        return await DescribeAsync(path, open, activity, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(HashSet<string> Open, Dictionary<string, RemoteAgentState> Activity)> GetStatesAsync()
    {
        var open = (await _sources.GetOpenProjectsAsync().ConfigureAwait(false)).Select(Normalize).ToHashSet(PathComparer);
        var activity = _sources.GetActiveThreads()
            .GroupBy(thread => Normalize(thread.ProjectPath), PathComparer)
            .ToDictionary(group => group.Key, group => StateOf(group), PathComparer);
        return (open, activity);
    }

    private static RemoteAgentState StateOf(IEnumerable<AgentThreadActivity> threads)
        => threads.Any(thread => thread.IsWaitingForUser) ? RemoteAgentState.NeedsApproval : RemoteAgentState.Working;

    private async Task<RemoteProject> DescribeAsync(string file, HashSet<string> open,
        Dictionary<string, RemoteAgentState> activity, CancellationToken cancellationToken)
    {
        FileDetails details = await Task.Run(() => ReadFile(file), cancellationToken).ConfigureAwait(false);
        (int threads, int unread) = details.IsMissing ? (0, 0) : await CountThreadsAsync(file, cancellationToken).ConfigureAwait(false);
        string thumbnail = _sources.GetThumbnailPath(file);
        string? version = details.IsMissing ? null : ThumbnailVersion(thumbnail);
        return new RemoteProject(
            details.Id,
            Path.GetFileNameWithoutExtension(file),
            file,
            details.IsMissing,
            threads,
            unread,
            activity.GetValueOrDefault(file, RemoteAgentState.Idle),
            open.Contains(file),
            details.IsMissing ? null : LastEdited(file, thumbnail),
            details.Scene,
            version);
    }

    // A project's agent threads, pinned first, then the most recently changed, with what each one's agent does now.
    internal async Task<RemoteThreadList> ListThreadsAsync(string file, CancellationToken cancellationToken,
        int limit, bool boundBytes, string? after = null, bool includeArchived = true)
    {
        IReadOnlyList<AgentThreadMetadata> threads = await _sources.ListThreadsAsync(file, cancellationToken).ConfigureAwait(false);
        int start = 0;
        if (after is not null)
        {
            Guid id = ParseThreadId(after);
            while (start < threads.Count && threads[start].Id != id) start++;
            if (start == threads.Count)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The thread cursor is no longer in the project.");
            start++;
        }

        var active = _sources.GetActiveThreads()
            .GroupBy(thread => thread.ThreadId)
            .ToDictionary(group => group.Key, group => StateOf(group));
        var page = new List<RemoteThreadSummary>();
        int bytes = 0;
        for (int i = start; i < threads.Count; i++)
        {
            AgentThreadMetadata thread = threads[i];
            if (!includeArchived && thread.IsArchived) continue;
            if (page.Count == limit) return new RemoteThreadList(page, page[^1].Id);

            var summary = new RemoteThreadSummary(thread.Id.ToString("D"), thread.Title, thread.ProviderId,
                thread.IsPinned, thread.IsArchived, thread.IsUnread, active.GetValueOrDefault(thread.Id, RemoteAgentState.Idle),
                thread.UpdatedAt, thread.Model, thread.LastActivityAt);
            if (!boundBytes)
            {
                page.Add(summary);
                continue;
            }

            // Account for JSON escapes and separators. Even one exceptionally long title must let the page advance.
            int size = RemoteJson.Utf8Length(RemoteJson.ToElement(summary)) + 1;
            if (size > RemoteThreadStreams.MaxPageBytes)
            {
                // Leave room for three strings even when each byte needs a six-byte JSON escape.
                const int budget = (RemoteThreadStreams.MaxPageBytes - 1024) / (3 * 6);
                summary = summary with
                {
                    Title = RemoteThreadStreams.Cut(summary.Title, budget),
                    Provider = RemoteThreadStreams.Cut(summary.Provider, budget),
                    Model = summary.Model is { } model ? RemoteThreadStreams.Cut(model, budget) : null,
                };
                size = RemoteJson.Utf8Length(RemoteJson.ToElement(summary)) + 1;
            }
            if (bytes + size > RemoteThreadStreams.MaxPageBytes)
                return new RemoteThreadList(page, page[^1].Id);
            page.Add(summary);
            bytes += size;
        }
        return new RemoteThreadList(page);
    }

    private async Task<(int Threads, int Unread)> CountThreadsAsync(string file, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_threads.TryGetValue(file, out var counts))
                return counts;
        }

        long changes;
        lock (_gate) changes = _changes;
        (int, int) result;
        try
        {
            var threads = await _sources.ListThreadsAsync(file, cancellationToken).ConfigureAwait(false);
            var shown = threads.Where(thread => !thread.IsArchived).ToArray();
            result = (shown.Length, shown.Count(thread => thread.IsUnread));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A thread index that cannot be read lists the project without threads; the Agent tab reports the error.
            s_logger.LogDebug(ex, "Could not list the agent threads of {Project}.", file);
            return (0, 0);
        }

        lock (_gate)
        {
            // A count read across a change may be stale; the refresh that change queued reads it again.
            if (_changes == changes)
                _threads[file] = result;
        }
        return result;
    }

    // As the start screen: saving a scene leaves the project file alone, while closing the project renews the picture.
    private static DateTimeOffset LastEdited(string file, string thumbnail)
    {
        DateTime edited = File.GetLastWriteTimeUtc(file);
        if (File.Exists(thumbnail))
        {
            DateTime pictured = File.GetLastWriteTimeUtc(thumbnail);
            if (pictured > edited)
                edited = pictured;
        }
        return new DateTimeOffset(edited, TimeSpan.Zero);
    }

    private static string? ThumbnailVersion(string thumbnail)
    {
        var info = new FileInfo(thumbnail);
        return info.Exists ? $"{info.LastWriteTimeUtc.Ticks:x}-{info.Length:x}" : null;
    }

    // The thumbnail resized on the desktop as a JPEG, small enough for one message.
    internal static RemoteThumbnail? EncodeThumbnail(string path, string version, int maxSize)
    {
        using SKBitmap? source = SKBitmap.Decode(path);
        if (source is null || source.Width <= 0 || source.Height <= 0)
            return null;

        double scale = Math.Min(1, (double)maxSize / Math.Max(source.Width, source.Height));
        int width = Math.Max(1, (int)Math.Round(source.Width * scale));
        int height = Math.Max(1, (int)Math.Round(source.Height * scale));
        using SKBitmap? resized = width == source.Width && height == source.Height
            ? null
            : source.Resize(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using SKImage image = SKImage.FromBitmap(resized ?? source);

        // The thumbnail is at most 480 x 270, which fits at any of these qualities; the loop only guards a larger file.
        foreach (int quality in (ReadOnlySpan<int>)[85, 70, 50, 30])
        {
            using SKData? data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
            if (data is null)
                return null;
            string base64 = Convert.ToBase64String(data.AsSpan());
            if (base64.Length <= MaxThumbnailBase64Bytes)
                return new RemoteThumbnail(version, width, height, base64);
        }
        return null;
    }

    // A lookup needs only the project's ID. Unlike ReadFile this never reads a scene, and even a cache hit does not
    // stat one; the stamp still covers the project file and its view state, as in ReadFile. _files is left alone, so
    // the list still describes a project in full the first time it asks.
    private string ReadId(string file)
    {
        var project = new FileInfo(file);
        if (!project.Exists)
            return PathId(file);

        DateTime viewState = File.GetLastWriteTimeUtc(ProjectViewState.GetPath(file));
        lock (_gate)
        {
            if (_files.TryGetValue(file, out var cached)
                && cached.ProjectStamp == (project.LastWriteTimeUtc, project.Length, viewState))
                return cached.Id;
        }

        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (JsonNode.Parse(stream) is JsonObject root
                && root["Id"] is JsonValue idValue && idValue.TryGetValue(out string? text)
                && Guid.TryParse(text, out Guid guid))
                return guid.ToString("D");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException
                                       or InvalidOperationException)
        {
            s_logger.LogDebug(ex, "Could not read the ID of {Project}.", file);
        }
        return PathId(file);
    }

    private FileDetails ReadFile(string file)
    {
        var project = new FileInfo(file);
        if (!project.Exists)
            return new FileDetails(PathId(file), true, null, default);

        string? sceneFile = null;
        DateTime viewState = File.GetLastWriteTimeUtc(ProjectViewState.GetPath(file));
        lock (_gate)
        {
            if (_files.TryGetValue(file, out var cached)
                && cached.ProjectStamp == (project.LastWriteTimeUtc, project.Length, viewState)
                && cached.SceneStamp == SceneStamp(cached.SceneFile))
            {
                return cached;
            }
        }

        string id = PathId(file);
        RemoteSceneSummary? scene = null;
        Rational? legacyRate = null;
        try
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (JsonNode.Parse(stream) is JsonObject root)
                {
                    if (root["Id"] is JsonValue idValue && idValue.TryGetValue(out string? text) && Guid.TryParse(text, out Guid guid))
                        id = guid.ToString("D");
                    sceneFile = SelectScene(file, root);
                    legacyRate = LegacyFrameRate(root);
                }
            }
            if (sceneFile is not null)
                scene = ReadScene(sceneFile, legacyRate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException
                                       or InvalidOperationException)
        {
            // A project that cannot be read is still listed, as on the start screen, without a scene.
            s_logger.LogDebug(ex, "Could not read the summary of {Project}.", file);
        }

        var details = new FileDetails(id, false, scene, (project.LastWriteTimeUtc, project.Length, viewState))
        {
            SceneFile = sceneFile,
            SceneStamp = SceneStamp(sceneFile),
        };
        lock (_gate) _files[file] = details;
        return details;
    }

    private static (DateTime, long) SceneStamp(string? sceneFile)
    {
        if (sceneFile is null)
            return default;
        var info = new FileInfo(sceneFile);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
    }

    // The scene saved as the one to open on, or else the project's first scene, as the editor does.
    private static string? SelectScene(string file, JsonObject root)
    {
        string directory = Path.GetDirectoryName(file)!;
        var scenes = (root["items"] as JsonArray ?? [])
            .Select(item => item is JsonValue value && value.TryGetValue(out string? relative) ? relative : null)
            .OfType<string>()
            // Absolute references are saved as file URIs.
            .Select(reference => Uri.TryCreate(reference, UriKind.Absolute, out Uri? uri) && uri.IsFile
                ? uri.LocalPath
                : Path.GetFullPath(reference, directory))
            .ToArray();
        try
        {
            if (ProjectViewState.ReadSelectedSceneFile(file) is { } selected
                && scenes.FirstOrDefault(scene => PathComparer.Equals(scene, selected)) is { } match)
            {
                return match;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // As when the editor opens it: a state that cannot be read leaves the project on its first scene.
            s_logger.LogDebug(ex, "Could not read the selected scene of {Project}.", file);
        }
        return scenes.FirstOrDefault();
    }

    // Reads the size, rate and length from the scene file alone; its elements are not read.
    // Projects before 2.0.0-preview.17 kept the rate on the project, as a member or earlier as a variable; their
    // scenes inherit it, as Scene.Deserialize does.
    private static Rational? LegacyFrameRate(JsonObject root)
    {
        string? text = root["FrameRate"] is JsonValue member && member.TryGetValue(out string? value) ? value
            : root["variables"]?["framerate"] is JsonValue variable && variable.TryGetValue(out string? legacy) ? legacy
            : null;
        return text is not null && Rational.TryParse(text, CultureInfo.InvariantCulture, out Rational rate) && rate > Rational.Zero
            ? rate
            : null;
    }

    internal static RemoteSceneSummary? ReadScene(string sceneFile, Rational? projectRate = null)
    {
        if (!File.Exists(sceneFile))
            return null;
        using var stream = new FileStream(sceneFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (JsonNode.Parse(stream) is not JsonObject root)
            return null;

        int width = root["Width"]?.GetValue<int>() ?? 0;
        int height = root["Height"]?.GetValue<int>() ?? 0;
        Rational rate = root["FrameRate"] is JsonValue rateValue && rateValue.TryGetValue(out string? rateText)
                        && Rational.TryParse(rateText, out Rational parsed) && parsed > Rational.Zero
            ? parsed
            // A scene without a rate of its own inherits its project's, or runs at the default, 30 frames per second.
            : projectRate ?? new Rational(30);
        double duration = root["Duration"] switch
        {
            JsonValue value when value.TryGetValue(out long flicks) => new MediaTime(flicks).ToSeconds(),
            JsonValue value when value.TryGetValue(out string? text) && TimeSpan.TryParse(text, out TimeSpan span) => span.TotalSeconds,
            _ => 0,
        };
        return new RemoteSceneSummary(width, height, RateText(rate), duration);
    }

    // The frame rate as the protocol writes it: "30/1", where Rational.ToString writes "30".
    internal static string RateText(Rational rate) => $"{rate.Numerator}/{rate.Denominator}";

    private static string Normalize(string file) => Path.GetFullPath(file);

    // For a project whose file cannot be read: stable for its path.
    private static string PathId(string file)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? file.ToUpperInvariant() : file));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }

    public void Dispose()
    {
        _sources.Changed -= OnSourcesChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed record FileDetails(
        string Id, bool IsMissing, RemoteSceneSummary? Scene, (DateTime Write, long Length, DateTime ViewState) ProjectStamp)
    {
        public string? SceneFile { get; init; }

        public (DateTime, long) SceneStamp { get; init; }
    }
}
