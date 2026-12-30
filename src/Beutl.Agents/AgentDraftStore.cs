using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.Agents;

public sealed record AgentDraft(
    string? Prompt, IReadOnlyList<AgentAttachedFile> Attachments, bool IncludeSceneContext = true,
    IReadOnlyList<AgentContextMention>? Mentions = null, IReadOnlyList<AgentReviewNote>? Notes = null)
{
    // A saved draft without the member restores with no attachments instead of failing to load.
    public IReadOnlyList<AgentAttachedFile> Attachments { get; init; } = Attachments ?? [];

    // The attachments, and the pictures of the notes.
    public IEnumerable<string> GetFilePaths()
        => Attachments.Select(file => file.Path).Concat((Notes ?? []).Select(note => note.ImagePath).OfType<string>());
}

public sealed record AgentDraftEntry(AgentDraft? Draft, string[] History, int Version = AgentThreadStore.FormatVersion)
{
    // Members a newer build wrote, kept so that saving the entry here does not drop them.
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

public sealed class AgentDraftStore(string? beutlHome = null)
{
    public const int HistoryLimit = 50;
    public const string DefaultDraftKey = "draft";
    private readonly AgentThreadStore _threads = new(beutlHome);

    // An edit carries the order in which it was made, and its save attempt is watched until another save supersedes it.
    // The store keeps the newest failed attempt of each project directory and draft key, so the locked update can use it
    // as the base instead of the older draft in the file, and a late failure cannot look newer than a later save.
    internal sealed class SaveAttempt(long version, AgentDraft? draft)
    {
        public long Version { get; } = version;
        public AgentDraft? Draft { get; } = draft;
        public volatile bool Superseded;
    }

    private sealed class FailedEntry(string? directory, string projectPath, string key, WeakReference<SaveAttempt> attempt)
    {
        public string? Directory { get; } = directory;
        public string ProjectPath { get; } = projectPath;
        public string Key { get; } = key;
        public WeakReference<SaveAttempt> Attempt { get; } = attempt;
    }

    private static long s_version;
    private static readonly List<FailedEntry> s_failed = [];
    private static readonly Dictionary<(string Directory, string Key), long> s_savedDirectory = [];
    private static readonly Dictionary<(string Path, string Key), long> s_savedPath = [];
    private static readonly StringComparer s_pathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static long NextVersion() => Interlocked.Increment(ref s_version);

    // Only outstanding recoveries need to know which edits descend from their writes. A later
    // version alone can be an edit from a composer that has never seen those messages.
    internal sealed class Recovery(Func<AgentDraft?, AgentDraft> merge) : IDisposable
    {
        private static readonly List<Recovery> s_active = [];
        private readonly HashSet<long> _versions = [];

        private string? _directory;
        private string? _key;
        private readonly Func<AgentDraft?, AgentDraft> _merge = merge;

        public long Version { get; private set; }

        public AgentDraft? MergeEdit(long version, AgentDraft? draft)
        {
            lock (s_active)
            {
                if (_versions.Contains(version))
                    return draft;
            }
            return _merge(draft);
        }

        // An edit inherits the recoveries of the draft it was based on, plus just the messages
        // merged into this edit. A separate recovery may have read a different draft from disk.
        public static long NewEdit(long parent, Recovery? merged)
        {
            long version = NextVersion();
            lock (s_active)
            {
                foreach (var recovery in s_active)
                {
                    if (recovery == merged || recovery._versions.Contains(parent))
                        recovery._versions.Add(version);
                }
            }
            return version;
        }

        // A second locked update can read an ordinary edit that replaced an earlier recovery
        // before its UI follow-up ran. A tab loading this write must see both messages already.
        public AgentDraft Merge(string directory, string key, long version, long parent, AgentDraft? draft)
        {
            _directory = directory;
            _key = key;
            Version = version;
            List<Recovery> missing = [];
            lock (s_active)
            {
                foreach (var other in s_active)
                {
                    if (other._key != key || !s_pathComparer.Equals(other._directory, directory))
                        continue;
                    if (!other._versions.Contains(parent))
                        missing.Add(other);
                    other._versions.Add(version);
                }
            }

            foreach (var other in missing)
                draft = other._merge(draft);
            return _merge(draft);
        }

        public void MarkWritten()
        {
            lock (s_active)
            {
                _versions.Add(Version);
                s_active.Add(this);
            }
        }

        public void Dispose()
        {
            lock (s_active)
                s_active.Remove(this);
        }
    }

    public async Task<AgentDraftEntry> LoadByKeyAsync(
        string projectPath, string draftKey, CancellationToken cancellationToken = default)
        => (await LoadVersionedAsync(projectPath, draftKey, cancellationToken).ConfigureAwait(false)).Entry;

    // The entry and the version of the latest save in its storage, read under the same lock.
    internal async Task<(AgentDraftEntry Entry, long Version)> LoadVersionedAsync(
        string projectPath, string draftKey, CancellationToken cancellationToken = default)
    {
        string directory = await _threads.OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
        string canonical = CanonicalPath(projectPath);
        await using var projectLock = await AgentThreadStore.LockAsync(directory, cancellationToken).ConfigureAwait(false);
        var entries = await ReadAsync(Path.Combine(directory, "drafts.json"), cancellationToken).ConfigureAwait(false);
        long version;
        lock (s_failed)
            version = LatestSavedLocked(directory, canonical, draftKey);
        return (entries.GetValueOrDefault(draftKey) ?? new(null, []), version);
    }

    internal string? ProjectDirectoryIfKnown(string projectPath) => _threads.ProjectDirectoryIfKnown(projectPath);

    internal Task SaveEditAsync(string projectPath, string key, SaveAttempt attempt)
        => UpdateAsync(projectPath, key, entry => entry with { Draft = attempt.Draft }, default, attempt: attempt);

    public Task SaveByKeyAsync(string projectPath, string draftKey, AgentDraft? draft, CancellationToken cancellationToken = default)
    {
        long version = NextVersion();
        return UpdateAsync(projectPath, draftKey, entry => entry with { Draft = draft }, cancellationToken, version: version);
    }

    // Reads and writes the draft in one step, under the store's lock, so that what another window saved before is part of
    // what update is given. The newest failed edit that no later save has superseded is the base, or else the file's
    // draft. Returns the draft that was written.
    internal async Task<AgentDraft?> UpdateByKeyAsync(
        string projectPath, string draftKey, Recovery recovery,
        CancellationToken cancellationToken = default)
    {
        string directory = await _threads.OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
        string canonical = CanonicalPath(projectPath);
        AgentDraft? updated = null;
        await using (var projectLock = await AgentThreadStore.LockAsync(directory, cancellationToken).ConfigureAwait(false))
        {
            long version = NextVersion();
            await WriteEntryAsync(Path.Combine(directory, "drafts.json"), draftKey, entry =>
            {
                SaveAttempt? baseAttempt = NewestFailed(directory, canonical, draftKey);
                long parent = baseAttempt?.Version ?? LatestSaved(directory, canonical, draftKey);
                AgentDraft? baseDraft = baseAttempt is not null ? baseAttempt.Draft : entry.Draft;
                updated = recovery.Merge(directory, draftKey, version, parent, baseDraft);
                return entry with { Draft = updated };
            }, cancellationToken).ConfigureAwait(false);
            recovery.MarkWritten();
            MarkSaved(directory, canonical, draftKey, version);
        }
        return updated;
    }

    public Task RecordPromptAsync(
        string projectPath, Guid threadId, string prompt, CancellationToken cancellationToken = default)
        => UpdateAsync(projectPath, Key(threadId), entry => entry.History.LastOrDefault() == prompt
            ? entry : entry with { History = [.. entry.History.TakeLast(HistoryLimit - 1), prompt] }, cancellationToken, historyOnly: true);

    public Task SeedHistoryAsync(
        string projectPath, Guid threadId, IReadOnlyList<string> history, CancellationToken cancellationToken = default)
        => UpdateAsync(projectPath, Key(threadId), entry => entry.History.Length > 0
            ? entry : entry with { History = [.. history.TakeLast(HistoryLimit)] }, cancellationToken, historyOnly: true);

    public Task DeleteAsync(string projectPath, Guid threadId, CancellationToken cancellationToken = default)
    {
        long version = NextVersion();
        return UpdateAsync(projectPath, Key(threadId), _ => new(null, []), cancellationToken, version: version);
    }

    public static string Key(Guid? threadId) => threadId?.ToString("D") ?? DefaultDraftKey;

    private async Task UpdateAsync(
        string projectPath, string key, Func<AgentDraftEntry, AgentDraftEntry> update, CancellationToken cancellationToken,
        bool historyOnly = false, SaveAttempt? attempt = null, long? version = null)
    {
        string? directory = null;
        long? editVersion = attempt?.Version ?? version;
        try
        {
            directory = await _threads.OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
            string canonical = CanonicalPath(projectPath);
            await using var projectLock = await AgentThreadStore.LockAsync(directory, cancellationToken).ConfigureAwait(false);
            if (!historyOnly && editVersion is { } edit
                && ((attempt?.Superseded ?? false) || edit < LatestSaved(directory, canonical, key)))
            {
                if (attempt is not null)
                    attempt.Superseded = true;
                return;
            }
            await WriteEntryAsync(Path.Combine(directory, "drafts.json"), key, update, cancellationToken).ConfigureAwait(false);
            if (!historyOnly && editVersion is { } written)
                MarkSaved(directory, canonical, key, written);
        }
        catch (Exception) when (attempt != null)
        {
            RegisterFailure(directory, projectPath, key, attempt);
            throw;
        }
    }

    private static string CanonicalPath(string projectPath)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        return OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
    }

    private static long LatestSavedLocked(string? directory, string canonicalPath, string key)
    {
        long latest = s_savedPath.GetValueOrDefault((canonicalPath, key));
        if (directory is not null && s_savedDirectory.GetValueOrDefault((directory, key)) > latest)
            latest = s_savedDirectory[(directory, key)];
        return latest;
    }

    private static long LatestSaved(string directory, string canonicalPath, string key)
    {
        lock (s_failed)
            return LatestSavedLocked(directory, canonicalPath, key);
    }

    private static bool IsSameKey(FailedEntry entry, string directory, string canonicalPath, string key)
        => entry.Key == key && (entry.Directory is not null
            ? s_pathComparer.Equals(entry.Directory, directory)
            : s_pathComparer.Equals(entry.ProjectPath, canonicalPath));

    private static SaveAttempt? NewestFailed(string directory, string canonicalPath, string key)
    {
        lock (s_failed)
        {
            long latest = LatestSavedLocked(directory, canonicalPath, key);
            SaveAttempt? newest = null;
            long newestVersion = -1;
            s_failed.RemoveAll(entry =>
            {
                if (!entry.Attempt.TryGetTarget(out var attempt))
                    return true;
                if (!IsSameKey(entry, directory, canonicalPath, key))
                    return false;
                if (attempt.Superseded || attempt.Version <= latest)
                {
                    attempt.Superseded = true;
                    return true;
                }
                if (attempt.Version > newestVersion)
                {
                    newestVersion = attempt.Version;
                    newest = attempt;
                }
                return false;
            });
            return newest;
        }
    }

    private static void RegisterFailure(string? directory, string projectPath, string key, SaveAttempt attempt)
    {
        string canonical = CanonicalPath(projectPath);
        lock (s_failed)
        {
            if (attempt.Superseded
                || (directory is null ? s_savedPath.GetValueOrDefault((canonical, key)) : LatestSavedLocked(directory, canonical, key)) > attempt.Version)
            {
                attempt.Superseded = true;
                return;
            }
            s_failed.Add(new FailedEntry(directory, canonical, key, new WeakReference<SaveAttempt>(attempt)));
        }
    }

    private static void MarkSaved(string directory, string canonicalPath, string key, long version)
    {
        lock (s_failed)
        {
            if (version > LatestSavedLocked(directory, canonicalPath, key))
            {
                s_savedPath[(canonicalPath, key)] = version;
                s_savedDirectory[(directory, key)] = version;
            }
            s_failed.RemoveAll(entry =>
            {
                if (!entry.Attempt.TryGetTarget(out var attempt))
                    return true;
                if (!IsSameKey(entry, directory, canonicalPath, key))
                    return false;
                if (attempt.Version <= version)
                {
                    attempt.Superseded = true;
                    return true;
                }
                return false;
            });
        }
    }

    private static async Task WriteEntryAsync(
        string path, string key, Func<AgentDraftEntry, AgentDraftEntry> update, CancellationToken cancellationToken)
    {
        var entries = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
        var previous = entries.GetValueOrDefault(key) ?? new(null, []);
        var entry = update(previous);
        if (entry == previous)
            return;
        // Clearing a draft keeps the members a newer build wrote; DeleteAsync starts from an empty entry and drops them.
        if (entry.Draft is null && entry.History.Length == 0 && entry.ExtensionData is not { Count: > 0 })
        {
            if (!entries.Remove(key))
                return;
        }
        else
        {
            entries[key] = entry;
        }

        await AgentThreadStore.WriteJsonAtomicAsync(path, entries, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<Dictionary<string, AgentDraftEntry>> ReadAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return [];
        await using var stream = File.OpenRead(path);
        var entries = await JsonSerializer.DeserializeAsync<Dictionary<string, AgentDraftEntry>>(stream, AgentJson.StoredOptions, cancellationToken)
            .ConfigureAwait(false) ?? throw new JsonException("Expected agent drafts.");
        return entries.ToDictionary(entry => entry.Key, entry => ThreadFilePaths.Resolve(entry.Value));
    }
}
