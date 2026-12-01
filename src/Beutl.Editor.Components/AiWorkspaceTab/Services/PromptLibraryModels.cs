namespace Beutl.Editor.Components.AiWorkspaceTab.Services;

internal enum PromptTaskKind
{
    Image,
    ImageEdit,
    Video,
}

internal sealed record PromptHistoryEntry(
    Guid Id,
    PromptTaskKind TaskKind,
    string Prompt,
    DateTimeOffset LastUsedAtUtc,
    int UseCount,
    bool IsPinned);

internal sealed record PromptTemplate(
    Guid Id,
    string Name,
    PromptTaskKind TaskKind,
    string Prompt,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    bool IsPinned);

// The entries a library file keeps: the pinned history and the templates. Unpinned history is in no file.
internal sealed record PromptLibraryPersistedEntries(
    IReadOnlyList<PromptHistoryEntry> History,
    IReadOnlyList<PromptTemplate> Templates);

// What one write changed among the entries the file keeps: those it added or changed, and the ids of those it removed.
// Unpinning a prompt removes it, as the file no longer keeps it.
internal sealed record PromptLibraryEdit(
    IReadOnlyList<PromptHistoryEntry> History,
    IReadOnlyList<PromptTemplate> Templates,
    IReadOnlyList<Guid> RemovedHistory,
    IReadOnlyList<Guid> RemovedTemplates)
{
    public bool IsEmpty
        => History.Count == 0 && Templates.Count == 0 && RemovedHistory.Count == 0 && RemovedTemplates.Count == 0;

    public static PromptLibraryEdit Between(PromptLibraryPersistedEntries before, PromptLibraryPersistedEntries after)
    {
        Dictionary<Guid, PromptHistoryEntry> oldHistory = before.History.ToDictionary(item => item.Id);
        Dictionary<Guid, PromptTemplate> oldTemplates = before.Templates.ToDictionary(item => item.Id);
        HashSet<Guid> newHistory = [.. after.History.Select(item => item.Id)];
        HashSet<Guid> newTemplates = [.. after.Templates.Select(item => item.Id)];
        return new PromptLibraryEdit(
            [.. after.History.Where(item => !(oldHistory.TryGetValue(item.Id, out PromptHistoryEntry? old) && old == item))],
            [.. after.Templates.Where(item => !(oldTemplates.TryGetValue(item.Id, out PromptTemplate? old) && old == item))],
            [.. before.History.Select(item => item.Id).Where(id => !newHistory.Contains(id))],
            [.. before.Templates.Select(item => item.Id).Where(id => !newTemplates.Contains(id))]);
    }
}

// Tests shorten the recent history; the app always uses the default.
internal sealed record PromptLibraryOptions
{
    public const int DefaultMaxRecentItems = 50;

    public int MaxRecentItems { get; init; } = DefaultMaxRecentItems;
}
