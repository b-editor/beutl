namespace Beutl.Editor;

public enum HistoryOriginKind
{
    User,
    AgentTurn,
    ExternalMcp,
    FileSession,
}

// Who authored a history transaction. The user, an agent thread, an external MCP client and a file
// session are distinct actors, so a reader can tell a human's edit from its own earlier ones.
public sealed record HistoryOrigin(
    HistoryOriginKind Kind,
    Guid? ThreadId = null,
    Guid? TurnId = null,
    string? ClientId = null,
    string? ClientName = null,
    string? SessionId = null
)
{
    public static HistoryOrigin User { get; } = new(HistoryOriginKind.User);

    public static HistoryOrigin ForAgentTurn(Guid threadId, Guid? turnId = null) =>
        new(HistoryOriginKind.AgentTurn, threadId, turnId);

    public static HistoryOrigin ForExternalMcp(string? clientId = null, string? clientName = null) =>
        new(HistoryOriginKind.ExternalMcp, ClientId: clientId, ClientName: clientName);

    public static HistoryOrigin ForFileSession(string sessionId, string? clientId = null, string? clientName = null) =>
        new(HistoryOriginKind.FileSession, ClientId: clientId, ClientName: clientName, SessionId: sessionId);

    // Whether both origins come from the same author. A thread stays the same actor across its turns,
    // so a later turn still recognizes the edits its earlier turns made.
    public bool IsSameActor(HistoryOrigin? other)
    {
        if (other is null || Kind != other.Kind)
            return false;

        return Kind switch
        {
            HistoryOriginKind.User => true,
            HistoryOriginKind.AgentTurn => ThreadId.HasValue && ThreadId == other.ThreadId,
            HistoryOriginKind.ExternalMcp => IsSameExternalMcp(other),
            // A file session is one actor per client that reaches it, so two MCP clients sharing a
            // session still see each other's edits as outside work.
            HistoryOriginKind.FileSession => StringComparer.Ordinal.Equals(SessionId, other.SessionId)
                && IsSameExternalMcp(other),
            _ => false,
        };
    }

    private bool IsSameExternalMcp(HistoryOrigin other)
    {
        bool hasClientId = !string.IsNullOrEmpty(ClientId);
        bool otherHasClientId = !string.IsNullOrEmpty(other.ClientId);
        if (hasClientId || otherHasClientId)
            return hasClientId && otherHasClientId && StringComparer.Ordinal.Equals(ClientId, other.ClientId);

        bool hasClientName = !string.IsNullOrEmpty(ClientName);
        bool otherHasClientName = !string.IsNullOrEmpty(other.ClientName);
        if (hasClientName || otherHasClientName)
            return hasClientName && otherHasClientName && StringComparer.Ordinal.Equals(ClientName, other.ClientName);

        // A direct HTTP client that sends no identity headers is one anonymous actor.
        return true;
    }
}

// A transaction as a reader sees it: committed ones sit on the undo stack, while pending ones belong
// to an open session or the in-flight transaction and have no entry yet.
internal readonly record struct HistoryTransactionSnapshot(HistoryTransaction Transaction, bool IsPending);

// One consistent read of everything outside a caller's own work: both stacks, the actor's
// commit-order boundary, and the pending transactions it has not committed.
internal sealed record HistoryOutsideEditsSnapshot(
    HistoryTransaction[] Undo,
    HistoryTransaction[] Redo,
    HistoryTransactionSnapshot[] OutsideEdits,
    int LastSelfUndoIndex,
    long? LastCommittedSelfSequence,
    int UndoneSelfEditsCount
);

// The origin of the edit the current async call is making. It flows across awaits, so a tool call
// that dispatches onto the editor's UI thread still records its edits as its own.
internal static class HistoryOriginScope
{
    private static readonly AsyncLocal<HistoryOrigin?> s_current = new();

    internal static HistoryOrigin? Current => s_current.Value;

    // The origin an edit made now is recorded with: the ambient one, else the user's.
    internal static HistoryOrigin CurrentOrUser => s_current.Value ?? HistoryOrigin.User;

    internal static IDisposable Enter(HistoryOrigin? origin)
    {
        HistoryOrigin? previous = s_current.Value;
        s_current.Value = origin;
        return new Scope(previous);
    }

    private sealed class Scope(HistoryOrigin? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            s_current.Value = previous;
        }
    }
}
