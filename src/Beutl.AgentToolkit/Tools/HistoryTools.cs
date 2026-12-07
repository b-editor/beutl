using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record HistoryOriginSummary(
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ThreadId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? TurnId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ClientId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ClientName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SessionId = null);

public sealed record HistoryChangeSummary(
    string Kind,
    string Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? TargetId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? TargetType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? TargetName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Property = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? OldValue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? NewValue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Items = null,
    // The owning element, kept apart from the target so editing a nested object does not hide
    // which object changed nor which element the reader has to look at.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ElementId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ElementName = null);

public sealed record HistoryEntrySummary(
    string Id,
    string? Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    HistoryOriginSummary? Origin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? Timestamp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<HistoryChangeSummary>? Changes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? OperationCount = null);

public sealed record HistoryStateResponse(
    IReadOnlyList<HistoryEntrySummary> Applied,
    bool CanUndo,
    bool CanRedo,
    int UndoCount,
    int RedoCount,
    HistoryEntrySummary? NextUndo,
    HistoryEntrySummary? NextRedo,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<HistoryEntrySummary>? Entries = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    HistoryOriginSummary? CallerOrigin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? HasExternalEditsSinceLastSelfEdit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? ExternalEditsSinceLastSelfEditCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? HasSelfEditInHistory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LastSelfEditId = null);

[McpServerToolType]
public sealed class HistoryTools(AgentSessionManager sessions) : ToolBase
{
    private const int MaxSteps = 50;

    [McpServerTool(Name = "undo")]
    [Description("Reverts the most recent edit transactions on the active session, newest first, and reports what was reverted. Use this to back out an experiment instead of authoring a compensating patch — a compensating patch has to reconstruct prior state by hand, while undo restores it exactly. Every mutating tool call (apply_edit, duplicate_object, and similar) is one transaction. In a LiveEditor session the undo stack is the editor's own, so a step may revert a human's edit rather than yours; call read_history immediately before undo and inspect that response's nextUndo when that matters. LiveEditor undo pauses and drains active preview playback, flushes pending editor work, performs every requested step, and captures the returned snapshot inside one guarded batch. The undo response's applied list reports what was reverted, while its nextUndo is the transaction that remains next. File-backed sessions still need save_project to persist the reverted state.")]
    public ValueTask<ToolResult<HistoryStateResponse>> Undo(
        [Description("How many transactions to revert, newest first. Clamped to 1..50. Stops early when the undo stack empties.")]
        int steps = 1,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(() => MoveAsync(steps, redo: false, cancellationToken));
    }

    [McpServerTool(Name = "redo")]
    [Description("Re-applies transactions previously reverted by undo, oldest-reverted first, and reports what was re-applied. The redo stack is cleared by any new edit, so redo only works when nothing has been authored since the undo. LiveEditor redo pauses and drains active preview playback, flushes pending editor work, performs every requested step, and captures the returned snapshot inside one guarded batch.")]
    public ValueTask<ToolResult<HistoryStateResponse>> Redo(
        [Description("How many transactions to re-apply. Clamped to 1..50. Stops early when the redo stack empties.")]
        int steps = 1,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(() => MoveAsync(steps, redo: true, cancellationToken));
    }

    [McpServerTool(Name = "read_history")]
    [Description("Reports the active session's undo/redo depth and the names of the next transaction in each direction without undoing or redoing anything. Pending editor work is flushed first so the reported stack is current. Call this before undo when you need to know what a step would revert. Pass sinceLastSelfEdit=true to get only the edits other actors (the user, another agent thread, another MCP client) made after this caller's own last edit, with their change details, so manual edits made between turns are not overwritten by mistake. Every entry carries its origin kind (user, agent_turn, external_mcp, file_session), timestamp and operation count; callerOrigin identifies the caller, and hasExternalEditsSinceLastSelfEdit, externalEditsSinceLastSelfEditCount, hasSelfEditInHistory and lastSelfEditId summarize the stack relative to it. limit caps the returned entries (0..100). In a LiveEditor session, that flush runs through the shared history guard; preview playback is paused and drained first only when pending work can mutate history.")]
    public ValueTask<ToolResult<HistoryStateResponse>> ReadHistory(
        [Description("When true, return only the transactions other actors made after this caller's own last edit, newest limit kept in chronological order. Defaults to false (the most recent transactions of the whole stack).")]
        bool sinceLastSelfEdit = false,
        [Description("Maximum number of history entries to return, clamped to 0..100. Defaults to 20.")]
        int limit = 20,
        [Description("Whether entries include their change summaries. Defaults to true when sinceLastSelfEdit is true, otherwise false.")]
        bool? includeChanges = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            IEditingSession session = sessions.RequireSession();
            int entryLimit = Math.Clamp(limit, 0, 100);
            bool withChanges = includeChanges ?? sinceLastSelfEdit;
            return await ExecuteHistoryOperationAsync(
                session,
                history => history.HasPendingOperations,
                history => CreateReadState(session, history, sinceLastSelfEdit, entryLimit, withChanges),
                cancellationToken).ConfigureAwait(false);
        });
    }

    private async ValueTask<HistoryStateResponse> MoveAsync(
        int steps,
        bool redo,
        CancellationToken cancellationToken)
    {
        IEditingSession session = sessions.RequireSession();
        int requested = Math.Clamp(steps, 1, MaxSteps);
        HistoryStateResponse state = await ExecuteHistoryOperationAsync(
            session,
            history => (redo ? history.CanRedo : history.CanUndo) || history.HasPendingOperations,
            history =>
            {
                var applied = new List<HistoryEntrySummary>();
                for (int i = 0; i < requested; i++)
                {
                    // Peek first: Undo/Redo pops the transaction, so this is the last point it can be named.
                    HistoryTransaction? next = redo ? history.PeekRedo() : history.PeekUndo();
                    if (next is null || !(redo ? history.Redo() : history.Undo()))
                    {
                        // A gesture that began after the wait holds history; the stack itself is not empty.
                        if (next is not null && history.IsEditing)
                            throw new UserEditingException();
                        break;
                    }

                    applied.Add(ToSummary(next)!);
                }

                string verb = redo ? "Re-applied" : "Reverted";
                string message = applied.Count == 0
                    ? redo
                        ? "Nothing to redo. The redo stack is cleared by any new edit."
                        : "Nothing to undo. The undo stack is empty for this session."
                    : applied.Count < requested
                        ? $"{verb} {applied.Count} of {requested} requested transactions; the stack emptied first."
                        : $"{verb} {applied.Count} transaction(s).";

                // Capture the point-in-time response before leaving the guarded mutation dispatch.
                return CreateState(history, applied, message);
            },
            cancellationToken,
            waitForEditSession: true).ConfigureAwait(false);

        if (state.Applied.Count > 0)
        {
            session.MarkDirtyIfFileSession();
        }

        return state;
    }

    private static HistoryStateResponse CreateState(
        HistoryManager history,
        IReadOnlyList<HistoryEntrySummary> applied,
        string message)
    {
        return new HistoryStateResponse(
            applied,
            history.CanUndo,
            history.CanRedo,
            history.UndoCount,
            history.RedoCount,
            ToSummary(history.PeekUndo()),
            ToSummary(history.PeekRedo()),
            message);
    }

    private static HistoryStateResponse CreateReadState(
        IEditingSession session,
        HistoryManager history,
        bool sinceLastSelfEdit,
        int limit,
        bool includeChanges)
    {
        // Inside the operation the ambient origin is the caller's: a live binding re-enters it on the
        // UI thread, and a file session enters its own. Fall back to the file session's identity for
        // a session that does not enter a scope.
        HistoryOrigin? callerOrigin = HistoryOriginScope.Current;
        if (callerOrigin is null && session is FileEditingSession fileSession)
            callerOrigin = HistoryOrigin.ForFileSession(fileSession.SessionId);

        HistoryTransaction[] undo = history.GetUndoTransactionsSnapshot();
        int lastSelfIndex = -1;
        if (callerOrigin is not null)
        {
            for (int i = undo.Length - 1; i >= 0; i--)
            {
                if (undo[i].Origin.IsSameActor(callerOrigin))
                {
                    lastSelfIndex = i;
                    break;
                }
            }
        }

        // Use the caller's latest committed commit-order sequence as the cutoff (even if an older
        // self-edit survives on the undo stack after a newer self-edit was undone), and include
        // pending outside work from open edit sessions so in-flight user adjustments are not missed.
        long? lastCommittedSelfSequence = callerOrigin is null ? null : history.GetLastCommittedSequence(callerOrigin);
        IEnumerable<(HistoryTransaction Transaction, bool Pending)> committedOutside = callerOrigin is null
            ? undo.Select(transaction => (Transaction: transaction, Pending: false))
            : lastCommittedSelfSequence is { } cutoff
                ? undo.Where(transaction => transaction.CommitSequence > cutoff && !transaction.Origin.IsSameActor(callerOrigin))
                    .Select(transaction => (Transaction: transaction, Pending: false))
                : undo.Where(transaction => !transaction.Origin.IsSameActor(callerOrigin))
                    .Select(transaction => (Transaction: transaction, Pending: false));
        IEnumerable<(HistoryTransaction Transaction, bool Pending)> pendingOutside = history.GetPendingTransactionsSnapshot()
            .Where(transaction => callerOrigin is null || !transaction.Origin.IsSameActor(callerOrigin))
            .Select(transaction => (Transaction: transaction, Pending: true));
        (HistoryTransaction Transaction, bool Pending)[] outside = [.. committedOutside.Concat(pendingOutside)];

        (HistoryTransaction Transaction, bool Pending)[] selected;
        if (sinceLastSelfEdit)
        {
            // Keep the most recent limit, still in chronological order.
            selected = outside.Length <= limit ? outside : outside[^limit..];
        }
        else
        {
            HistoryTransaction[] undoSelected = undo.Length <= limit ? undo : undo[^limit..];
            selected = [.. undoSelected.Select(transaction => (Transaction: transaction, Pending: false))];
        }

        Scene? scene = session.Root as Scene;
        var entries = new HistoryEntrySummary[selected.Length];
        for (int i = 0; i < selected.Length; i++)
            entries[i] = ToSummary(selected[i].Transaction, includeChanges, scene, selected[i].Pending)!;

        int externalCount = callerOrigin is null ? 0 : outside.Length;
        bool hasSelfEdit = lastSelfIndex >= 0;
        string? lastSelfEditId = hasSelfEdit
            ? undo[lastSelfIndex].Id.ToString(CultureInfo.InvariantCulture)
            : null;

        return new HistoryStateResponse(
            [],
            history.CanUndo,
            history.CanRedo,
            history.UndoCount,
            history.RedoCount,
            ToSummary(history.PeekUndo(), includeChanges, scene),
            ToSummary(history.PeekRedo(), includeChanges, scene),
            CreateReadMessage(callerOrigin is not null, hasSelfEdit, lastCommittedSelfSequence is not null, externalCount),
            entries,
            callerOrigin is null ? null : HistoryChangeSummarizer.ToOriginSummary(callerOrigin),
            callerOrigin is null ? null : externalCount > 0,
            callerOrigin is null ? null : externalCount,
            callerOrigin is null ? null : hasSelfEdit,
            lastSelfEditId);
    }

    private static string CreateReadMessage(bool hasCallerOrigin, bool hasSelfEdit, bool hasEarlierSelfEdit, int externalCount)
    {
        const string message = "History state only; nothing was changed.";
        if (!hasCallerOrigin)
            return message;

        if (hasSelfEdit)
        {
            return message + (externalCount > 0
                ? $" {externalCount} edit(s) from other actors happened since this caller's last edit."
                : " No edits from other actors happened since this caller's last edit.");
        }

        if (hasEarlierSelfEdit)
        {
            return message + (externalCount > 0
                ? $" This caller's earlier edit is no longer on the undo stack (undone or replaced); {externalCount} edit(s) from other actors happened after it."
                : " This caller's earlier edit is no longer on the undo stack (undone or replaced).");
        }

        return message + (externalCount > 0
            ? $" This caller has no edits in the history yet; {externalCount} edit(s) from other actors are on the undo stack."
            : " This caller has no edits in the history yet.");
    }

    private static async ValueTask<TResult> ExecuteHistoryOperationAsync<TResult>(
        IEditingSession session,
        Func<HistoryManager, bool> shouldPause,
        Func<HistoryManager, TResult> operation,
        CancellationToken cancellationToken,
        bool waitForEditSession = false)
    {
        if (session is LiveEditingSession liveSession)
        {
            return await liveSession.ExecuteHistoryMutationAsync(
                shouldPause,
                operation,
                cancellationToken,
                waitForEditSession).ConfigureAwait(false);
        }

        TResult result = default!;
        session.InvokeOnSession(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            HistoryManager history = session.History;
            // File sessions have no preview player. They still flush pending work before the
            // operation so the returned stack snapshot has the same semantics as a live session.
            history.FlushPendingMutations();
            result = operation(history);
        });
        return result;
    }

    private static HistoryEntrySummary? ToSummary(
        HistoryTransaction? transaction, bool includeChanges = false, Scene? scene = null, bool pending = false)
    {
        return transaction is null
            ? null
            : new HistoryEntrySummary(
                transaction.Id.ToString(CultureInfo.InvariantCulture),
                transaction.DisplayName ?? transaction.Name ?? (pending ? "Pending edit" : null),
                HistoryChangeSummarizer.ToOriginSummary(transaction.Origin),
                transaction.Timestamp == default ? null : transaction.Timestamp,
                includeChanges ? HistoryChangeSummarizer.Summarize(transaction, scene) : null,
                transaction.OperationCount);
    }
}
