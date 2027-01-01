using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Operations;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.AgentHost;

internal sealed class AgentTurnHistoryTracker
{
    // About what an hour of work on a large scene takes up.
    private const long MaxKeptSize = 64 * 1024 * 1024;

    private static readonly ILogger s_logger = Log.CreateLogger<AgentTurnHistoryTracker>();
    private static readonly AsyncLocal<Turn?> s_requestTurn = new();
    private readonly ConcurrentDictionary<Guid, Turn> _activeTurns = new();
    private readonly ConditionalWeakTable<HistoryManager, Dictionary<Guid, long[]>> _committed = new();
    private readonly ConditionalWeakTable<HistoryManager, IDisposable> _watches = new();
    // A scene's name outlives its history, which is collected after its editor closes, so a revert can still name it.
    private readonly Dictionary<Guid, (WeakReference<HistoryManager> History, string Scene)[]> _turnScenes = [];
    private readonly HashSet<Guid> _forgottenTurns = [];
    // What the turns' scenes were like, oldest first. They go with the history that holds the turns' edits.
    private readonly ConditionalWeakTable<HistoryManager, List<(Guid TurnId, AgentTurnScene Scene)>> _scenes = new();

    // Reads the texts of the HTML compositions in the scene of a history, by their paths, or is null where nobody follows their files.
    internal Func<HistoryManager, IReadOnlyDictionary<string, string>?>? ReadHtmlTexts { get; init; }

    // Raised when a history that holds a finished turn changes, which can change whether the turn can be reverted.
    internal event EventHandler? HistoryChanged;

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

    // projectFile is the project of the Agent tab the thread belongs to, and editor the editor of that tab; history and
    // editor are null for a turn without an open editor, such as a phone's.
    internal Turn? TryBegin(
        Guid threadId, Guid turnId, HistoryManager? history, string? projectFile = null, IEditorContext? editor = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        var turn = new Turn(threadId, turnId, history, projectFile, editor) { ReadHtmlTexts = ReadHtmlTexts };
        if (!_activeTurns.TryAdd(threadId, turn)) return null;

        AgentEditObserver.BeginTurn(history, turnId);
        return turn;
    }

    // Agents write the files of HTML compositions with tools of their own, which Beutl sees only as files that change. One that changes while a turn
    // runs in its project is the turn's edit. Of several turns nobody can tell which one it was, and then it counts as the user's.
    internal void ReadFileChange(HistoryManager history, Scene scene, Action read)
    {
        Dispatcher.UIThread.VerifyAccess();
        string? project = ProjectFileOf(scene);
        Turn[] turns = [.. _activeTurns.Values.Where(turn => project is not null && turn.ProjectFile is { } file
            && FilePathComparison.AreSameCanonicalPath(file, project))];
        if (turns is not [var turn])
        {
            read();
            return;
        }

        using (HistoryOriginScope.Enter(HistoryOrigin.ForAgentTurn(turn.ThreadId, turn.Id)))
            turn.TrackEdit(history, read, scene);
    }

    // A scene that is edited alone has threads of its own.
    internal static string? ProjectFileOf(Scene scene)
        => (scene.FindHierarchicalParent<Project>()?.Uri ?? scene.Uri) is { IsFile: true } uri ? uri.LocalPath : null;

    // The project was renamed, and the turns of its threads go on in it.
    internal void MoveProject(string file, string renamed)
    {
        foreach (Turn turn in _activeTurns.Values)
        {
            if (turn.ProjectFile is { } own && FilePathComparison.AreSameCanonicalPath(own, file)) turn.ProjectFile = renamed;
        }
    }

    // The scene and the number of transactions of each history the turn left edits in, in the order it first edited them.
    internal IReadOnlyList<(HistoryManager History, string Scene, int Count)> Finish(Turn turn)
    {
        Dispatcher.UIThread.VerifyAccess();
        turn.IsFinished = true;
        _activeTurns.TryRemove(turn.ThreadId, out _);
        var edited = turn.Edited;
        foreach (var (history, _, transactions) in edited)
        {
            _committed.GetOrCreateValue(history)[turn.Id] = transactions;
            Watch(history);
        }
        if (edited.Count > 0)
            _turnScenes[turn.Id] = [.. edited.Select(edit => (new WeakReference<HistoryManager>(edit.History), edit.Scene))];
        AgentEditObserver.EndTurn(turn.Id);
        return [.. edited.Select(edit => (edit.History, edit.Scene, edit.Transactions.Length))];
    }

    // The scenes that still hold transactions of the turn, each with its history, or null once the history was collected.
    internal IReadOnlyList<(HistoryManager? History, string Scene)> HistoriesToRevert(Guid turnId)
        => [.. (HistoriesOf(turnId) ?? []).Where(target =>
            target.History is not { } history || (_committed.TryGetValue(history, out var turns) && turns.ContainsKey(turnId)))];

    // The scenes that the turn edited, or null for a turn of an earlier run of Beutl.
    internal IReadOnlyList<(HistoryManager? History, string Scene)>? HistoriesOf(Guid turnId)
    {
        Dispatcher.UIThread.VerifyAccess();
        return _turnScenes.GetValueOrDefault(turnId)?
            .Select(target => (target.History.TryGetTarget(out var history) ? history : null, target.Scene)).ToArray();
    }

    internal void Keep(Guid turnId, HistoryManager history, AgentTurnScene scene)
    {
        Dispatcher.UIThread.VerifyAccess();
        var kept = _scenes.GetOrCreateValue(history);
        kept.Add((turnId, scene));
        while (kept.Count > 1 && kept.Sum(entry => entry.Scene.Size) > MaxKeptSize)
            kept.RemoveAt(0);
    }

    // The scenes of the turn that are still kept, each with its history.
    internal IReadOnlyList<(HistoryManager History, AgentTurnScene Scene)> ScenesOf(Guid turnId)
        => [.. (HistoriesOf(turnId) ?? []).Select(target => target.History).OfType<HistoryManager>()
            .SelectMany(history => _scenes.TryGetValue(history, out var kept)
                ? kept.Where(entry => entry.TurnId == turnId).Select(entry => (history, entry.Scene)) : [])];

    // What a history would undo of the turns' edits, oldest first. Some may have been undone already, one by one.
    internal static HistoryTransaction[] FindApplied(HistoryManager history, IReadOnlySet<Guid> turnIds)
        => [.. history.GetUndoTransactionsSnapshot().Where(edit => edit.Origin.TurnId is { } id && turnIds.Contains(id))];

    // Whether nothing but these turns' edits would be undone. As Revert, it takes the turns as one.
    internal static bool CanRevert(HistoryManager history, IReadOnlySet<Guid> turnIds)
        => history.CanUndoTransactions(TransactionIds(history, turnIds));

    internal static AgentTurnRevertResult Revert(HistoryManager history, IReadOnlySet<Guid> turnIds)
        => history.UndoTransactions(TransactionIds(history, turnIds)) ? AgentTurnRevertResult.Reverted : AgentTurnRevertResult.HistoryChanged;

    private static long[] TransactionIds(HistoryManager history, IReadOnlySet<Guid> turnIds)
        => [.. FindApplied(history, turnIds).Select(edit => edit.Id)];

    // A turn that its thread went back before. What becomes of its edits is nothing to tell the agent, which no longer
    // knows of them.
    internal void Forget(Guid turnId)
    {
        Dispatcher.UIThread.VerifyAccess();
        _forgottenTurns.Add(turnId);
        foreach (var (history, _) in HistoriesOf(turnId) ?? [])
        {
            if (history is not null && _scenes.TryGetValue(history, out var kept))
                kept.RemoveAll(entry => entry.TurnId == turnId);
        }
    }

    internal bool IsForgotten(HistoryTransaction edit) => edit.Origin.TurnId is { } id && _forgottenTurns.Contains(id);

    internal bool CanRevert(HistoryManager history, Guid turnId)
    {
        Dispatcher.UIThread.VerifyAccess();
        return _committed.TryGetValue(history, out var turns)
            && turns.TryGetValue(turnId, out var transactions)
            && history.CanUndoTransactions(transactions);
    }

    internal AgentTurnRevertResult Revert(HistoryManager history, Guid turnId)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!_committed.TryGetValue(history, out var turns) || !turns.TryGetValue(turnId, out var transactions))
            return AgentTurnRevertResult.Unavailable;
        if (!history.UndoTransactions(transactions))
            return AgentTurnRevertResult.HistoryChanged;

        turns.Remove(turnId);
        return AgentTurnRevertResult.Reverted;
    }

    private void Watch(HistoryManager history)
    {
        if (_watches.TryGetValue(history, out _))
            return;
        try
        {
            _watches.Add(history, history.StateChanged.Subscribe(_ => HistoryChanged?.Invoke(this, EventArgs.Empty)));
        }
        catch (ObjectDisposedException)
        {
            // Its editor closed during the turn, so the history can no longer change.
        }
    }

    internal sealed class Turn(
        Guid threadId, Guid id, HistoryManager? history, string? projectFile = null, IEditorContext? editor = null)
    {
        private const int ChangeLimit = 50;
        private readonly Dictionary<(HistoryManager, long), string> _labels = [];
        private readonly Dictionary<HistoryManager, string> _scenes = [];
        private readonly List<(HistoryManager History, long Transaction)> _applied = [];
        private readonly List<(HistoryManager History, long Transaction)> _undone = [];
        // Each scene as it was when the turn first reached it.
        private readonly Dictionary<HistoryManager, (Scene Scene, SceneSnapshot.SceneCapture? Before, IReadOnlyDictionary<string, string>? HtmlTexts)> _before = [];

        internal Guid ThreadId { get; } = threadId;
        internal Guid Id { get; } = id;
        internal HistoryManager? History { get; } = history;
        // The project the thread belongs to. Live calls of the turn resolve a scene ID that several loaded projects share
        // to this project's scene.
        internal string? ProjectFile { get; set; } = projectFile;
        // The editor of the thread's Agent tab. A live call of the turn without a sceneId works there rather than in the tab
        // the user selected, which can be of another project.
        internal IEditorContext? Editor { get; } = editor;
        internal Func<HistoryManager, IReadOnlyDictionary<string, string>?>? ReadHtmlTexts { get; init; }
        internal bool IsFinished { get; set; }
        internal IReadOnlyList<string> Changes => [.. _applied.Take(ChangeLimit).Select(entry => _labels[entry])];

        internal IReadOnlyList<(HistoryManager History, string Scene, long[] Transactions)> Edited
            => [.. _applied.Select(entry => entry.History).Distinct().Select(target => (target, _scenes.GetValueOrDefault(target, ""),
                _applied.Where(entry => ReferenceEquals(entry.History, target)).Select(entry => entry.Transaction).ToArray()))];

        internal void TrackEdit(HistoryManager target, Action edit, Scene? scene = null)
        {
            Dispatcher.UIThread.VerifyAccess();
            if (IsFinished)
            {
                edit();
                return;
            }

            if (scene is not null)
            {
                _scenes[target] = scene.Name.Value;
                // Whether the call edits is not known yet, and afterwards is too late.
                if (!_before.ContainsKey(target))
                    _before[target] = (scene, Capture(scene), ReadHtmlTexts?.Invoke(target));
            }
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

        // The scenes that the turn edited, before and after it. Call it as the turn ends, before anyone else edits them.
        internal IReadOnlyList<AgentTurnSceneCapture> CaptureScenes()
        {
            Dispatcher.UIThread.VerifyAccess();
            var scenes = new List<AgentTurnSceneCapture>();
            foreach (var (history, _, transactions) in Edited)
            {
                HistoryTransaction[] undo;
                try
                {
                    undo = history.GetUndoTransactionsSnapshot();
                }
                catch (ObjectDisposedException)
                {
                    // Its editor has closed during the turn.
                    continue;
                }
                if (_before.TryGetValue(history, out var entry) && entry.Before is { } before && Capture(entry.Scene) is { } after)
                    scenes.Add(new(history, before, after, FindTouched(undo.Where(edit => transactions.Contains(edit.Id))), entry.HtmlTexts, ReadHtmlTexts?.Invoke(history)));
            }
            return scenes;
        }

        private static SceneSnapshot.SceneCapture? Capture(Scene scene)
        {
            try
            {
                return SceneSnapshot.Capture(scene);
            }
            catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
            {
                s_logger.LogWarning(ex, "Could not keep the scene that an agent turn edits.");
                return null;
            }
        }

        // The Ids of all that the edits went to, or null when one of them does not say.
        private static HashSet<Guid>? FindTouched(IEnumerable<HistoryTransaction> edits)
        {
            var touched = new HashSet<Guid>();
            foreach (ChangeOperation operation in edits.SelectMany(edit => edit.Operations))
            {
                // A custom operation with no values of its own names no object either; the rest of the edits say what the turn touched.
                if (operation is CustomOperation { RetainsNoValues: true })
                    continue;
                var (target, items) = ChangeOperationTargets.Find(operation);
                if (target is not CoreObject changed)
                    return null;
                touched.Add(changed.Id.Value);
                touched.UnionWith(items.OfType<CoreObject>().Select(item => item.Id.Value));
            }
            return touched;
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
