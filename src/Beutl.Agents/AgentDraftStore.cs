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

    public async Task<AgentDraftEntry> LoadByKeyAsync(
        string projectPath, string draftKey, CancellationToken cancellationToken = default)
    {
        string directory = await _threads.OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
        await using var projectLock = await AgentThreadStore.LockAsync(directory, cancellationToken).ConfigureAwait(false);
        var entries = await ReadAsync(Path.Combine(directory, "drafts.json"), cancellationToken).ConfigureAwait(false);
        return entries.GetValueOrDefault(draftKey) ?? new(null, []);
    }

    // A failed save is still useful in its window until another store saves this key, including a clear.
    // Watch the project directory (stable across renames) under the same lock that orders the writes.
    internal sealed class SaveAttempt
    {
        public volatile bool Superseded;
    }

    private static readonly List<(string Directory, string Key, WeakReference<SaveAttempt> Attempt)> s_failed = [];

    internal Task SaveEditAsync(string projectPath, string key, AgentDraft? draft, SaveAttempt attempt)
        => UpdateAsync(projectPath, key, entry => entry with { Draft = draft }, default, attempt: attempt);

    public Task SaveByKeyAsync(string projectPath, string draftKey, AgentDraft? draft, CancellationToken cancellationToken = default)
        => UpdateAsync(projectPath, draftKey, entry => entry with { Draft = draft }, cancellationToken);

    // Reads and writes the draft in one step, under the store's lock, so that what another window saved before is part of
    // what update is given. Returns the draft that was written.
    internal async Task<AgentDraft?> UpdateByKeyAsync(
        string projectPath, string draftKey, Func<AgentDraft?, AgentDraft?> update, CancellationToken cancellationToken = default)
    {
        AgentDraft? updated = null;
        await UpdateAsync(projectPath, draftKey, entry => entry with { Draft = updated = update(entry.Draft) }, cancellationToken)
            .ConfigureAwait(false);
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
        => UpdateAsync(projectPath, Key(threadId), _ => new(null, []), cancellationToken);

    public static string Key(Guid? threadId) => threadId?.ToString("D") ?? DefaultDraftKey;

    private async Task UpdateAsync(
        string projectPath, string key, Func<AgentDraftEntry, AgentDraftEntry> update, CancellationToken cancellationToken,
        bool historyOnly = false, SaveAttempt? attempt = null)
    {
        string directory = await _threads.OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
        await using var projectLock = await AgentThreadStore.LockAsync(directory, cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteEntryAsync(Path.Combine(directory, "drafts.json"), key, update, cancellationToken).ConfigureAwait(false);
        }
        catch when (attempt != null)
        {
            lock (s_failed)
                s_failed.Add((directory, key, new(attempt)));
            throw;
        }
        if (!historyOnly)
        {
            lock (s_failed)
            {
                s_failed.RemoveAll(item =>
                {
                    if (!item.Attempt.TryGetTarget(out var failed))
                        return true;
                    if (item.Directory != directory || item.Key != key)
                        return false;
                    failed.Superseded = true;
                    return true;
                });
            }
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
