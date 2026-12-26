using Beutl.Language;

namespace Beutl.Editor;

public sealed class HistoryEntry
{
    private HistoryEntry(
        long? transactionId,
        string? name,
        string? displayName,
        DateTime timestamp,
        bool isIsolatedEdit = false,
        HistoryOrigin? origin = null
    )
    {
        TransactionId = transactionId;
        Name = name;
        DisplayName = displayName;
        Timestamp = timestamp;
        IsIsolatedEdit = isIsolatedEdit;
        Origin = origin ?? HistoryOrigin.User;
    }

    public DateTime Timestamp { get; }

    public HistoryOrigin Origin { get; }

    public bool IsInitial => TransactionId is null;

    public long? TransactionId { get; }

    public string? Name { get; }

    public string? DisplayName { get; }
    internal bool IsIsolatedEdit { get; }

    public string DisplayLabel => IsInitial ? Strings.History_Initial : DisplayName ?? Name ?? Strings.History_Unnamed;

    public string TransactionLabel => TransactionId?.ToString() ?? "•";

    internal static HistoryEntry CreateInitial()
    {
        return new HistoryEntry(null, null, null, DateTime.Now);
    }

    internal static HistoryEntry FromTransaction(HistoryTransaction transaction, bool isIsolatedEdit = false)
    {
        return new HistoryEntry(
            transaction.Id,
            transaction.Name,
            transaction.DisplayName,
            DateTime.Now,
            isIsolatedEdit,
            transaction.Origin
        );
    }
}
