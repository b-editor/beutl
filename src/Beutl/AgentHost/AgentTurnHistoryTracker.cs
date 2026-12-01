using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;

namespace Beutl.AgentHost;

internal sealed class AgentTurnHistoryTracker
{
    private static readonly AsyncLocal<Turn?> s_requestTurn = new();
    private readonly ConcurrentDictionary<Guid, Turn> _activeTurns = new();
    private readonly ConditionalWeakTable<HistoryManager, Dictionary<Guid, Committed>> _committed = new();
    private readonly Dictionary<Guid, WeakReference<HistoryManager>[]> _turnHistories = [];

    private sealed record Committed(long[] Transactions, string Scene);

    internal static Turn? RequestTurn => s_requestTurn.Value;

    internal async Task RunRequestAsync(Guid threadId, Func<Task> run)
    {
        var previous = s_requestTurn.Value;
        s_requestTurn.Value = _activeTurns.GetValueOrDefault(threadId);
        try
        {
            await run().ConfigureAwait(false);
        }
        finally
        {
            s_requestTurn.Value = previous;
        }
    }

    internal Turn? TryBegin(Guid threadId, Guid turnId, HistoryManager history)
    {
        Dispatcher.UIThread.VerifyAccess();
        var turn = new Turn(threadId, turnId, history);
        return _activeTurns.TryAdd(threadId, turn) ? turn : null;
    }

    // The scene and the number of transactions of each history the turn left edits in, in the order it first edited them.
    internal IReadOnlyList<(HistoryManager History, string Scene, int Count)> Finish(Turn turn)
    {
        Dispatcher.UIThread.VerifyAccess();
        turn.IsFinished = true;
        _activeTurns.TryRemove(turn.ThreadId, out _);
        var edited = turn.Edited;
        foreach (var (history, scene, transactions) in edited)
            _committed.GetOrCreateValue(history)[turn.Id] = new(transactions, scene);
        if (edited.Count > 0)
            _turnHistories[turn.Id] = [.. edited.Select(edit => new WeakReference<HistoryManager>(edit.History))];
        return [.. edited.Select(edit => (edit.History, edit.Scene, edit.Transactions.Length))];
    }

    // The histories that still hold transactions of the turn, each with its scene.
    internal IReadOnlyList<(HistoryManager History, string Scene)> HistoriesToRevert(Guid turnId)
    {
        Dispatcher.UIThread.VerifyAccess();
        var histories = new List<(HistoryManager, string)>();
        foreach (var reference in _turnHistories.GetValueOrDefault(turnId) ?? [])
        {
            if (reference.TryGetTarget(out var history) && _committed.TryGetValue(history, out var turns)
                && turns.TryGetValue(turnId, out var committed))
                histories.Add((history, committed.Scene));
        }
        if (histories.Count == 0)
            _turnHistories.Remove(turnId);
        return histories;
    }

    internal bool CanRevert(HistoryManager history, Guid turnId)
    {
        Dispatcher.UIThread.VerifyAccess();
        return _committed.TryGetValue(history, out var turns)
            && turns.TryGetValue(turnId, out var committed)
            && history.CanUndoTransactions(committed.Transactions);
    }

    internal AgentTurnRevertResult Revert(HistoryManager history, Guid turnId)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!_committed.TryGetValue(history, out var turns) || !turns.TryGetValue(turnId, out var committed))
            return AgentTurnRevertResult.Unavailable;
        if (!history.UndoTransactions(committed.Transactions))
            return AgentTurnRevertResult.HistoryChanged;

        turns.Remove(turnId);
        return AgentTurnRevertResult.Reverted;
    }

    internal sealed class Turn(Guid threadId, Guid id, HistoryManager history)
    {
        private const int ChangeLimit = 50;
        private readonly Dictionary<(HistoryManager, long), string> _labels = [];
        private readonly Dictionary<HistoryManager, string> _scenes = [];
        private readonly List<(HistoryManager History, long Transaction)> _applied = [];
        private readonly List<(HistoryManager History, long Transaction)> _undone = [];

        internal Guid ThreadId { get; } = threadId;
        internal Guid Id { get; } = id;
        internal HistoryManager History { get; } = history;
        internal bool IsFinished { get; set; }
        internal IReadOnlyList<string> Changes => [.. _applied.Take(ChangeLimit).Select(entry => _labels[entry])];

        internal IReadOnlyList<(HistoryManager History, string Scene, long[] Transactions)> Edited
            => [.. _applied.Select(entry => entry.History).Distinct().Select(target => (target, _scenes.GetValueOrDefault(target, ""),
                _applied.Where(entry => ReferenceEquals(entry.History, target)).Select(entry => entry.Transaction).ToArray()))];

        internal void TrackEdit(HistoryManager target, Action edit, string? scene = null)
        {
            Dispatcher.UIThread.VerifyAccess();
            if (IsFinished)
            {
                edit();
                return;
            }

            if (scene is not null)
                _scenes[target] = scene;
            // An isolated edit can also commit a pending user operation before its own work.
            // Only the isolated transaction belongs to the live MCP request.
            var (subscription, _, _) = target.SubscribeEntries((_, args) =>
            {
                if (args.Action == NotifyCollectionChangedAction.Add
                    && args.NewItems?[0] is HistoryEntry { IsIsolatedEdit: true, TransactionId: long transactionId } entry)
                {
                    _applied.Add((target, transactionId));
                    _labels[(target, transactionId)] = entry.DisplayLabel;
                }
            });
            using (subscription)
                edit();
            FollowUndoStack(target);
        }

        // The agent's own undo takes this turn's transactions off the undo stack, and its redo puts them back.
        private void FollowUndoStack(HistoryManager target)
        {
            var (probe, entries, undoCount) = target.SubscribeEntries(static (_, _) => { });
            probe.Dispose();
            long[] onStack = [.. entries.Skip(1).Take(undoCount).Select(entry => entry.TransactionId ?? 0)];
            foreach (var entry in _applied.Where(entry => ReferenceEquals(entry.History, target) && !onStack.Contains(entry.Transaction)).ToArray())
            {
                _applied.Remove(entry);
                _undone.Add(entry);
            }
            foreach (long transaction in onStack)
            {
                if (_undone.Remove((target, transaction)))
                    _applied.Add((target, transaction));
            }
        }
    }
}
