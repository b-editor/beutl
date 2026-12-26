using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor;

public sealed partial class HistoryManager : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<HistoryManager>();
    private readonly Stack<HistoryTransaction> _undoStack = new();
    private readonly Stack<HistoryTransaction> _redoStack = new();
    private readonly OperationSequenceGenerator _sequenceGenerator;
    private readonly FaultIsolatedSubject<HistoryState> _stateChanged;
    private readonly FaultIsolatedSubject<System.Reactive.Unit> _beforeMutation;
    private readonly FaultIsolatedSubject<System.Reactive.Unit> _beforeReplay;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly List<EntrySubscriber> _entrySubscribers = [];

    // A branched undo can take an actor's last edit off the undo stack; the commit-order boundary
    // it left behind still separates that actor's later work from edits that predate it.
    private readonly List<(HistoryOrigin Actor, long LastCommitSequence)> _lastActorCommitSequences = [];
    private readonly object _lock = new();
    private readonly ObservableCollection<HistoryEntry> _entries = new();
    private readonly ReadOnlyObservableCollection<HistoryEntry> _readOnlyEntries;
    private long _transactionIdCounter;
    private long _commitSequenceCounter;
    private HistoryTransaction _currentTransaction;
    private int _minimumReplayIndex;
    private int _maximumReplayIndex = int.MaxValue;
    private int _entryPublicationDepth;
    private long _lastDescribedPendingSequence;
    private readonly AsyncLocal<BeforeMutationDispatch?> _beforeMutationDispatch = new();
    private bool _isolatedTransactionActive;
    private HistoryTransaction? _activeIsolatedTransaction;
    private bool _isDisposed;
    private long _changeVersion;

    // Includes pending edits and history replay, including editor-only changes that raise no Scene.Edited.
    internal long ChangeVersion => Interlocked.Read(ref _changeVersion);

    public HistoryManager(OperationSequenceGenerator sequenceGenerator)
    {
        _stateChanged = new FaultIsolatedSubject<HistoryState>(ex =>
            _logger.LogError(ex, "A history state observer failed; continuing publication.")
        );
        _beforeMutation = new FaultIsolatedSubject<System.Reactive.Unit>(ex =>
            _logger.LogError(ex, "A BeforeMutation observer failed; continuing publication.")
        );
        _beforeReplay = new FaultIsolatedSubject<System.Reactive.Unit>(ex =>
            _logger.LogError(ex, "A BeforeReplay observer failed; continuing the replay.")
        );
        _sequenceGenerator = sequenceGenerator ?? throw new ArgumentNullException(nameof(sequenceGenerator));
        _currentTransaction = CreateTransaction();
        _entries.Add(HistoryEntry.CreateInitial());
        _readOnlyEntries = new IsolatedEntryCollection(_entries, _logger);
    }

    public bool CanUndo => _undoStack.Count > _minimumReplayIndex;
    public bool CanRedo => _redoStack.Count > 0 && _undoStack.Count < _maximumReplayIndex;

    public int UndoCount => _undoStack.Count;

    public int RedoCount => _redoStack.Count;

    public IObservable<HistoryState> StateChanged => _stateChanged.AsObservable();

    // Undo / Redo / JumpTo の直前に発火する。debounce 等で未コミットの操作を抱えている
    // 購読側 (例: タイムラインの Nudge) が、ヒストリ操作に巻き込まれる前に
    // 自前で Commit を流し切るためのフック。
    public IObservable<System.Reactive.Unit> BeforeMutation => _beforeMutation.AsObservable();

    // Fires before each committed step that undo, redo or a jump replays, so several times in a jump, for changes that follow from the step before
    // and are otherwise made a moment later. It fires under the lock: an observer must record and commit nothing.
    internal IObservable<System.Reactive.Unit> BeforeReplay => _beforeReplay.AsObservable();

    /// <summary>
    /// Fires <see cref="BeforeMutation"/> now, so a pending debounced edit is flushed before the caller
    /// decides whether <see cref="Undo"/> / <see cref="Redo"/> / <see cref="JumpTo"/> would change anything.
    /// </summary>
    public void FlushPendingMutations()
    {
        ThrowIfDisposed();
        FireBeforeMutation();
        DrainQueuedEdits();
    }

    public ReadOnlyObservableCollection<HistoryEntry> Entries => _readOnlyEntries;

    // Read synchronously from an Entries Add observer. Keep HistoryEntry itself
    // lightweight: UI snapshots must not retain scene graphs through operations.
    internal IReadOnlyList<ChangeOperation> GetLatestCommittedOperations(long? transactionId)
    {
        lock (_lock)
        {
            return _undoStack.TryPeek(out HistoryTransaction? transaction) && transaction.Id == transactionId
                ? transaction.Operations
                : [];
        }
    }

    internal ChangeOperation[] GetRetainedOperations()
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            return
            [
                .. _undoStack.Concat(_redoStack).SelectMany(transaction => transaction.Operations),
                .. _currentTransaction.Operations,
                .. _activeSession?.Transaction.Operations ?? [],
            ];
        }
    }

    // Oldest first, newest last, so a caller reading forward sees edits in the order they were made.
    internal HistoryTransaction[] GetUndoTransactionsSnapshot()
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            return [.. _undoStack.Reverse()];
        }
    }

    // Uncommitted work still belongs to its actor and may already have changed the scene, so a reader
    // that only looks at committed transactions can miss a manual edit. Never commits or flushes.
    private List<HistoryTransaction> CollectPendingTransactions_NoLock()
    {
        var pending = new List<HistoryTransaction>(2);
        // A session's older entry stays below the pending transaction that follows it.
        if (_activeSession is not null && _activeSession.Transaction.HasOperations)
            pending.Add(_activeSession.Transaction);
        if (_currentTransaction.HasOperations)
            pending.Add(_currentTransaction);
        return pending;
    }

    // The commit sequence of the newest transaction this actor committed to this history, even
    // after a branched undo removed that transaction from the undo stack. Null when the actor never edited here.
    internal long? GetLastCommittedSequence(HistoryOrigin actor)
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            return GetLastCommittedSequence_NoLock(actor);
        }
    }

    private long? GetLastCommittedSequence_NoLock(HistoryOrigin actor)
    {
        foreach ((HistoryOrigin candidate, long commitSequence) in _lastActorCommitSequences)
        {
            if (candidate.IsSameActor(actor))
                return commitSequence;
        }

        return null;
    }

    // Reads everything a reader outside the actor needs in one consistent snapshot, so an edit that
    // lands between two stack reads cannot be counted twice or missed. Never commits or flushes.
    internal HistoryOutsideEditsSnapshot CaptureOutsideEditsSnapshot(HistoryOrigin? actor)
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            HistoryTransaction[] undo = [.. _undoStack.Reverse()];
            HistoryTransaction[] redo = [.. _redoStack];
            List<HistoryTransaction> pending = CollectPendingTransactions_NoLock();

            var outside = new List<HistoryTransactionSnapshot>(undo.Length + pending.Count);
            int lastSelfUndoIndex = -1;
            long? lastCommittedSelfSequence = null;
            int undoneSelfEditsCount = 0;
            if (actor is null)
            {
                outside.AddRange(
                    undo.Select(static transaction => new HistoryTransactionSnapshot(transaction, IsPending: false))
                );
                outside.AddRange(
                    pending.Select(static transaction => new HistoryTransactionSnapshot(transaction, IsPending: true))
                );
            }
            else
            {
                for (int i = undo.Length - 1; i >= 0; i--)
                {
                    if (undo[i].Origin.IsSameActor(actor))
                    {
                        lastSelfUndoIndex = i;
                        break;
                    }
                }

                // The latest committed boundary still separates this actor's later work from edits
                // that predate it, even when a branched undo took its newest edit off the stack.
                lastCommittedSelfSequence = GetLastCommittedSequence_NoLock(actor)
                    ?? (lastSelfUndoIndex >= 0 ? undo[lastSelfUndoIndex].CommitSequence : null);
                undoneSelfEditsCount = redo.Count(transaction => transaction.Origin.IsSameActor(actor));

                foreach (HistoryTransaction transaction in undo)
                {
                    if (
                        (lastCommittedSelfSequence is not { } cutoff || transaction.CommitSequence > cutoff)
                        && !transaction.Origin.IsSameActor(actor)
                    )
                    {
                        outside.Add(new HistoryTransactionSnapshot(transaction, IsPending: false));
                    }
                }

                foreach (HistoryTransaction transaction in pending)
                {
                    if (!transaction.Origin.IsSameActor(actor))
                        outside.Add(new HistoryTransactionSnapshot(transaction, IsPending: true));
                }
            }

            return new HistoryOutsideEditsSnapshot(
                undo,
                redo,
                [.. outside],
                lastSelfUndoIndex,
                lastCommittedSelfSequence,
                undoneSelfEditsCount
            );
        }
    }

    // Next to redo first, matching what Redo would replay.
    internal HistoryTransaction[] GetRedoTransactionsSnapshot()
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            return [.. _redoStack];
        }
    }

    public int CurrentIndex => _undoStack.Count;

    /// <summary>
    /// Whether the current uncommitted transaction holds operations, so a mutation can still
    /// change scene state even when <see cref="CanUndo"/> / <see cref="CanRedo"/> are false.
    /// </summary>
    public bool HasPendingOperations
    {
        get
        {
            ThrowIfDisposed();
            lock (_lock)
            {
                return _currentTransaction.HasOperations || _activeSession?.Transaction.HasOperations == true;
            }
        }
    }

    internal string? DescribeNewPendingOperations()
    {
        lock (_lock)
        {
            ChangeOperation[] added =
            [
                .. _currentTransaction.Operations.Where(o => o.SequenceNumber > _lastDescribedPendingSequence),
            ];
            if (added.Length == 0)
                return null;

            _lastDescribedPendingSequence = added.Max(o => o.SequenceNumber);
            return string.Join(
                ", ",
                added.Select(static o =>
                {
                    string type = o.GetType().Name.Split('`')[0];
                    return o is IPropertyPathProvider provider ? $"{type} {provider.PropertyPath}" : type;
                })
            );
        }
    }

    /// <summary>
    /// Returns a thread-safe snapshot of the current entries taken under the
    /// internal lock. Use this from threads other than the writer to avoid
    /// racing with concurrent <see cref="Commit"/>, <see cref="Clear"/>, or
    /// <see cref="JumpTo"/> mutations.
    /// </summary>
    public HistoryEntry[] GetEntriesSnapshot()
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            return [.. _entries];
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if <see cref="JumpTo"/> with <paramref name="index"/>
    /// would mutate state — the index is reachable and either differs from
    /// <see cref="CurrentIndex"/> or a pending transaction would be rolled back.
    /// </summary>
    public bool WouldJumpToMove(int index)
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            if (!IsReplayIndexReachable_NoLock(index))
            {
                return false;
            }

            return index != _undoStack.Count
                || _currentTransaction.HasOperations
                || _activeSession?.Transaction.HasOperations == true;
        }
    }

    /// <summary>
    /// Atomically snapshots <see cref="Entries"/> and the current index and subscribes, so no change is
    /// missed between the two.
    /// </summary>
    public (IDisposable Subscription, HistoryEntry[] InitialSnapshot, int InitialCurrentIndex) SubscribeEntries(
        NotifyCollectionChangedEventHandler handler
    )
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(handler);

        var subscriber = new EntrySubscriber(handler);
        HistoryEntry[] snapshot;
        int currentIndex;
        lock (_lock)
        {
            snapshot = [.. _entries];
            currentIndex = _undoStack.Count;
            _entrySubscribers.Add(subscriber);
        }

        // Unsubscribe under the same lock that mutators hold so a concurrent
        // Commit/Clear/JumpTo cannot fire one last event after Dispose returns.
        var subscription = Disposable.Create(() =>
        {
            lock (_lock)
            {
                _entrySubscribers.Remove(subscriber);
            }
        });

        return (subscription, snapshot, currentIndex);
    }

    public void Commit(string? name = null, [CallerArgumentExpression(nameof(name))] string? expression = null)
    {
        ThrowIfDisposed();

        bool sessionCompleted;
        lock (_lock)
        {
            ThrowIfHistoryControlIsBlocked_NoLock();
            sessionCompleted = CompleteYieldingSessionBeforeCommit_NoLock();
            CommitCurrentTransaction_NoLock(name, expression);
        }

        NotifyStateChanged();
        if (sessionCompleted)
            DrainQueuedEdits();
    }

    // A service's own commit: inside ExecuteInTransaction the outer call commits what the service recorded.
    internal void CommitUnlessJoined(string? name, [CallerArgumentExpression(nameof(name))] string? expression = null)
    {
        if (!IsInsideIsolatedAction())
            Commit(name, expression);
    }

    // Ahead of a service's edit, so that an edit still pending keeps an entry of its own. An isolated transaction would
    // do the same, but nothing the edit removes from the screen could end its open edit session inside one.
    internal void CommitPendingUnlessJoined() => CommitUnlessJoined(name: null, expression: null);

    public void Rollback()
    {
        ThrowIfDisposed();

        bool attemptedMutation = false;
        try
        {
            lock (_lock)
            {
                ThrowIfHistoryControlIsBlocked_NoLock();
                attemptedMutation = _currentTransaction.HasOperations;
                RollbackCurrentTransaction_NoLock();
            }
        }
        finally
        {
            if (attemptedMutation)
                NotifyStateChanged();
        }
    }

    /// <summary>
    /// Commits already pending operations as a separate history entry, then executes and commits
    /// <paramref name="action"/> as one isolated transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The action is synchronous and must not call <see cref="Commit"/>, <see cref="Rollback"/>,
    /// <see cref="Undo"/>, <see cref="Redo"/>, <see cref="Clear"/> or <see cref="JumpTo"/>.
    /// Operations recorded while the pending entry is published, such as by an entry subscriber, are
    /// committed with the action.
    /// </para>
    /// <para>
    /// A call of this method from inside the action joins the outer transaction: its action runs at once, its
    /// name is ignored, and what it records is committed or rolled back with the outer action. When the outer
    /// action catches an exception from it, what it recorded before failing stays in the transaction.
    /// </para>
    /// </remarks>
    public void ExecuteInTransaction(
        Action action,
        string? name = null,
        [CallerArgumentExpression(nameof(name))] string? expression = null,
        CancellationToken cancellationToken = default
    )
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        // Joined before BeforeMutation: a listener would commit, which the outer transaction refuses.
        if (IsInsideIsolatedAction())
        {
            action();
            return;
        }

        FireBeforeMutation();

        HistoryOrigin transactionOrigin = HistoryOriginScope.CurrentOrUser;
        bool stateChanged = false;
        try
        {
            lock (_lock)
            {
                ThrowIfHistoryControlIsBlocked_NoLock();
                cancellationToken.ThrowIfCancellationRequested();
                _isolatedTransactionActive = true;
                try
                {
                    // Pending edits keep their own origin: an agent transaction must not claim work
                    // the user made before it started.
                    stateChanged |= CommitCurrentTransaction_NoLock(name: null, expression: null);
                    _currentTransaction.Origin = transactionOrigin;
                    _activeIsolatedTransaction = _currentTransaction;
                    try
                    {
                        action();
                        _activeIsolatedTransaction = null;
                        stateChanged |= CommitCurrentTransaction_NoLock(name, expression, isIsolatedEdit: true);
                    }
                    catch (Exception actionFailure)
                    {
                        try
                        {
                            RollbackIsolatedTransaction_NoLock(ref stateChanged);
                        }
                        catch (Exception rollbackFailure)
                        {
                            throw new AggregateException(
                                "An isolated history transaction and its rollback both failed.",
                                [actionFailure, .. GetRollbackFailures(rollbackFailure)]
                            );
                        }
                        throw;
                    }
                }
                finally
                {
                    _activeIsolatedTransaction = null;
                    _isolatedTransactionActive = false;
                }
            }
        }
        finally
        {
            if (stateChanged)
                NotifyStateChanged();
            DrainQueuedEdits();
        }
    }

    // Only the thread running the outer action holds _lock. Publication and rollback do not count.
    private bool IsInsideIsolatedAction() =>
        Monitor.IsEntered(_lock)
        && _activeIsolatedTransaction is not null
        && ReferenceEquals(_activeIsolatedTransaction, _currentTransaction)
        && _entryPublicationDepth == 0
        && !IsInSessionScope_NoLock();

    private void ThrowIfHistoryControlIsBlocked_NoLock()
    {
        if (_isolatedTransactionActive)
        {
            throw new InvalidOperationException(
                "History cannot commit or roll back from inside an isolated transaction."
            );
        }
        if (_entryPublicationDepth > 0)
        {
            throw new InvalidOperationException(
                "History control cannot run while history entry changes are being published."
            );
        }
        if (IsInSessionScope_NoLock())
        {
            throw new InvalidOperationException("History control cannot run inside an edit session's scope.");
        }
    }

    private HistoryTransaction CreateTransaction() => new(Interlocked.Increment(ref _transactionIdCounter));

    private bool CommitCurrentTransaction_NoLock(string? name, string? expression, bool isIsolatedEdit = false)
    {
        if (!_currentTransaction.HasOperations)
        {
            _logger.LogDebug("Commit called but no operations to commit");
            return false;
        }

        HistoryTransaction transaction = _currentTransaction;
        _currentTransaction = CreateTransaction();
        PushTransaction_NoLock(transaction, name, expression, isIsolatedEdit);
        return true;
    }

    private void PushTransaction_NoLock(
        HistoryTransaction transaction,
        string? name,
        string? expression,
        bool isIsolatedEdit = false
    )
    {
        transaction.Name = expression;
        transaction.DisplayName = name;
        transaction.Timestamp = DateTimeOffset.UtcNow;
        transaction.CommitSequence = ++_commitSequenceCounter;
        RecordActorCommit_NoLock(transaction);
        _logger.LogDebug(
            "Committing transaction: {TransactionName} (ID: {TransactionId}, Operations: {OperationCount})",
            expression,
            transaction.Id,
            transaction.OperationCount
        );
        int currentEntryIndex = _undoStack.Count;
        _undoStack.Push(transaction);
        _redoStack.Clear();
        // A new branch can replay its own edits, but cannot undo past an
        // earlier failure whose surviving model state is uncertain.
        _maximumReplayIndex = int.MaxValue;
        TruncateEntriesAfter(currentEntryIndex);
        AddEntry(HistoryEntry.FromTransaction(transaction, isIsolatedEdit));
    }

    private void RecordActorCommit_NoLock(HistoryTransaction transaction)
    {
        for (int i = 0; i < _lastActorCommitSequences.Count; i++)
        {
            (HistoryOrigin actor, long lastCommitSequence) = _lastActorCommitSequences[i];
            if (!actor.IsSameActor(transaction.Origin))
                continue;

            if (transaction.CommitSequence > lastCommitSequence)
                _lastActorCommitSequences[i] = (actor, transaction.CommitSequence);
            return;
        }

        // A scene has very few distinct actors, so a list stays small and reads without hashing.
        _lastActorCommitSequences.Add((transaction.Origin, transaction.CommitSequence));
    }

    private void RollbackCurrentTransaction_NoLock()
    {
        if (_currentTransaction.HasOperations)
        {
            _logger.LogDebug(
                "Rolling back current transaction (ID: {TransactionId}, Operations: {OperationCount})",
                _currentTransaction.Id,
                _currentTransaction.OperationCount
            );
            ReplayTransaction_NoLock(_currentTransaction, redo: false);
        }

        _currentTransaction = CreateTransaction();
    }

    private void RollbackIsolatedTransaction_NoLock(ref bool stateChanged)
    {
        HistoryTransaction transaction = _currentTransaction;
        _currentTransaction = CreateTransaction();
        RevertDetachedTransaction_NoLock(transaction, ref stateChanged);
    }

    private void RevertDetachedTransaction_NoLock(HistoryTransaction transaction, ref bool stateChanged)
    {
        if (transaction.HasOperations)
        {
            _logger.LogDebug(
                "Rolling back isolated transaction (ID: {TransactionId}, Operations: {OperationCount})",
                transaction.Id,
                transaction.OperationCount
            );
            List<Exception>? failures = null;
            bool incompleteRollback = false;
            using (HistoryReplay.EnterReplay())
            using (HistoryReplay.EnterUndo())
            {
                for (int i = transaction.Operations.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        transaction.Operations[i].Revert();
                    }
                    catch (Exception ex)
                    {
                        // Even an unchanged Revert leaves its original edit applied.
                        // This detached transaction cannot be retried, so only a
                        // completed Revert preserves the previous replay baseline.
                        incompleteRollback |=
                            transaction.Operations[i].FailureState != ChangeOperationFailureState.Completed;
                        (failures ??= []).Add(ex);
                    }
                }
            }

            if (incompleteRollback)
            {
                RestrictReplayToCurrentIndex_NoLock();
                stateChanged = true;
                _logger.LogError(
                    "Isolated history rollback did not complete; preserving history and blocking replay across the failure boundary."
                );
            }

            if (failures is [var failure])
                throw failure;
            if (failures is { Count: > 1 })
                throw new AggregateException("One or more history rollback operations failed.", failures);
        }
    }

    private static IEnumerable<Exception> GetRollbackFailures(Exception failure)
    {
        return failure is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [failure];
    }

    internal long GetNextSequenceNumber() => _sequenceGenerator.GetNext();

    public void Record(ChangeOperation operation)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(operation);

        // A pending transaction belongs to the actor that started it; a different one commits it first.
        HistoryOrigin currentOrigin = HistoryOriginScope.CurrentOrUser;
        bool committedPrevious = false;
        bool sessionCompleted = false;
        lock (_lock)
        {
            if (HistoryReplay.IsActive)
            {
                _logger.LogDebug("Recording suppressed, ignoring operation: {OperationType}", operation.GetType().Name);
                return;
            }

            if (IsInSessionScope_NoLock())
            {
                // An open gesture owns its undo entry; another actor's write would silently merge into it.
                if (_activeSession!.Transaction.Origin != currentOrigin)
                {
                    throw new InvalidOperationException(
                        "Cannot record operations from a different history origin inside an active edit session."
                    );
                }

                _activeSession.Transaction.AddOperation(operation);
                Interlocked.Increment(ref _changeVersion);
            }
            else
            {
                HistoryTransaction? previousToPublish = null;
                if (!_currentTransaction.HasOperations)
                {
                    if (!ReferenceEquals(_currentTransaction, _activeIsolatedTransaction))
                        _currentTransaction.Origin = currentOrigin;
                }
                else if (
                    !_isolatedTransactionActive
                    && _entryPublicationDepth == 0
                    && _currentTransaction.Origin != currentOrigin
                )
                {
                    // Detach the earlier actor's pending transaction and stage the already-applied
                    // incoming operation first, so a synchronous entry observer cannot record a
                    // later mutation ahead of it. Complete any yielding session before publishing
                    // the earlier entry so undo order stays chronological.
                    previousToPublish = _currentTransaction;
                    _currentTransaction = CreateTransaction();
                    _currentTransaction.Origin = currentOrigin;
                }

                _currentTransaction.AddOperation(operation);
                Interlocked.Increment(ref _changeVersion);

                if (previousToPublish is not null)
                {
                    sessionCompleted = CompleteYieldingSessionBeforeCommit_NoLock();
                    PushTransaction_NoLock(previousToPublish, name: null, expression: null);
                    committedPrevious = true;
                }
            }
        }

        if (committedPrevious || sessionCompleted)
            NotifyStateChanged();
        if (sessionCompleted)
            DrainQueuedEdits();
    }

    public bool Undo() => MoveHistory(redo: false);

    public bool Redo() => MoveHistory(redo: true);

    private bool MoveHistory(bool redo)
    {
        ThrowIfDisposed();
        FireBeforeMutation();
        bool attemptedMutation = false;
        try
        {
            lock (_lock)
            {
                ThrowIfHistoryControlIsBlocked_NoLock();
                if (IsEditSessionOpen_NoLock("Undo/Redo"))
                    return false;

                attemptedMutation = _currentTransaction.HasOperations;
                RollbackCurrentTransaction_NoLock();
                // Uncommitted edits, such as a drag outside an edit session, are all that this move takes back.
                if (attemptedMutation)
                    return true;

                Stack<HistoryTransaction> source = redo ? _redoStack : _undoStack;
                if (!(redo ? CanRedo : CanUndo))
                    return false;

                HistoryTransaction transaction = source.Peek();
                _logger.LogDebug(
                    "{Action} transaction: {TransactionName} (ID: {TransactionId})",
                    redo ? "Redoing" : "Undoing",
                    transaction.Name,
                    transaction.Id
                );
                attemptedMutation = true;
                ReplayTopTransaction_NoLock(transaction, redo);
                return true;
            }
        }
        finally
        {
            // A failing operation can already have changed the model. Publish the
            // surviving state even when replay was stopped at a failure boundary.
            if (attemptedMutation)
                NotifyStateChanged();
            DrainQueuedEdits();
        }
    }

    public void Clear()
    {
        ThrowIfDisposed();

        lock (_lock)
        {
            ThrowIfHistoryControlIsBlocked_NoLock();
            if (_activeSession is not null)
                throw new InvalidOperationException("History cannot be cleared while an edit session is open.");

            ClearHistory_NoLock();
        }

        NotifyStateChanged();
    }

    private void ClearHistory_NoLock()
    {
        int undoCount = _undoStack.Count;
        int redoCount = _redoStack.Count;
        _undoStack.Clear();
        _redoStack.Clear();
        _minimumReplayIndex = 0;
        _maximumReplayIndex = int.MaxValue;

        // Avoid Clear() + Add(): a VM mirror on a different thread would
        // queue both events; the Reset path would resync to the already
        // re-added initial entry, and the queued Add would then duplicate
        // it. Emitting Replace + RemoveAt lets each event apply
        // independently without a Reset.
        HistoryEntry newInitial = HistoryEntry.CreateInitial();
        ReplaceEntry(0, newInitial);
        for (int i = _entries.Count - 1; i > 0; i--)
        {
            RemoveEntryAt(i);
        }

        _logger.LogDebug("Cleared history stacks (Undo: {UndoCount}, Redo: {RedoCount})", undoCount, redoCount);
    }

    public bool JumpTo(int index) => JumpTo(index, expectedUndoSuffix: null);

    internal bool CanUndoTransactions(IReadOnlyList<long> transactionIds)
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            return MatchesUndoSuffix_NoLock(transactionIds);
        }
    }

    internal bool UndoTransactions(IReadOnlyList<long> transactionIds) => JumpTo(0, transactionIds);

    private bool MatchesUndoSuffix_NoLock(IReadOnlyList<long> transactionIds)
    {
        int target = _undoStack.Count - transactionIds.Count;
        if (
            transactionIds.Count == 0
            || _activeSession is not null
            || _currentTransaction.HasOperations
            || !IsReplayIndexReachable_NoLock(target)
        )
            return false;

        for (int i = 0; i < transactionIds.Count; i++)
        {
            if (_entries[target + i + 1].TransactionId != transactionIds[i])
                return false;
        }
        return true;
    }

    private bool JumpTo(int index, IReadOnlyList<long>? expectedUndoSuffix)
    {
        ThrowIfDisposed();

        FireBeforeMutation();

        bool moved = false;
        bool stateMutated = false;
        Exception? failure = null;

        try
        {
            lock (_lock)
            {
                ThrowIfHistoryControlIsBlocked_NoLock();
                if (IsEditSessionOpen_NoLock("JumpTo"))
                    return false;

                // BeforeMutation can commit a user's debounced edit. Verify after it runs,
                // under the same lock that protects the entire replay.
                if (expectedUndoSuffix is not null)
                {
                    if (!MatchesUndoSuffix_NoLock(expectedUndoSuffix))
                        return false;
                    index = _undoStack.Count - expectedUndoSuffix.Count;
                }

                if (!IsReplayIndexReachable_NoLock(index))
                {
                    _logger.LogDebug(
                        "JumpTo requested with unreachable index: {Index} (Entries: {EntryCount})",
                        index,
                        _entries.Count
                    );
                    return false;
                }

                if (_currentTransaction.HasOperations)
                {
                    _logger.LogDebug("Rolling back current transaction before JumpTo");
                    // The outer finally publishes the state even when the revert throws.
                    stateMutated = true;
                    DiscardPendingTransaction_NoLock();
                }

                try
                {
                    while (_undoStack.Count > index)
                    {
                        HistoryTransaction transaction = _undoStack.Peek();
                        _logger.LogDebug(
                            "JumpTo undoing transaction: {TransactionName} (ID: {TransactionId})",
                            transaction.Name,
                            transaction.Id
                        );
                        stateMutated = true;
                        ReplayTopTransaction_NoLock(transaction, redo: false);
                        moved = true;
                    }

                    while (_undoStack.Count < index && _redoStack.Count > 0)
                    {
                        HistoryTransaction transaction = _redoStack.Peek();
                        _logger.LogDebug(
                            "JumpTo redoing transaction: {TransactionName} (ID: {TransactionId})",
                            transaction.Name,
                            transaction.Id
                        );
                        stateMutated = true;
                        ReplayTopTransaction_NoLock(transaction, redo: true);
                        moved = true;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "JumpTo failed at undo={UndoCount}, redo={RedoCount}, target={Target}",
                        _undoStack.Count,
                        _redoStack.Count,
                        index
                    );
                    failure = ex;
                }
            }
        }
        finally
        {
            if (stateMutated)
            {
                NotifyStateChanged();
            }

            DrainQueuedEdits();
        }

        if (failure is not null)
        {
            throw failure;
        }
        return moved;
    }

    // Always replace the current transaction even if Revert throws,
    // otherwise the same operations would re-apply on the next commit.
    private void DiscardPendingTransaction_NoLock()
    {
        try
        {
            ReplayTransaction_NoLock(_currentTransaction, redo: false);
        }
        finally
        {
            _currentTransaction = CreateTransaction();
        }
    }

    private bool IsReplayIndexReachable_NoLock(int index) =>
        index >= 0 && index < _entries.Count && index >= _minimumReplayIndex && index <= _maximumReplayIndex;

    // Both retryable and uncertain failures retain the transaction on its
    // originating stack; only retryable failures may be replayed again.
    private void ReplayTopTransaction_NoLock(HistoryTransaction transaction, bool redo)
    {
        _beforeReplay.OnNext(System.Reactive.Unit.Default);
        ReplayTransaction_NoLock(transaction, redo);

        Stack<HistoryTransaction> source = redo ? _redoStack : _undoStack;
        Stack<HistoryTransaction> destination = redo ? _undoStack : _redoStack;
        source.Pop();
        destination.Push(transaction);
    }

    private void ReplayTransaction_NoLock(HistoryTransaction transaction, bool redo)
    {
        try
        {
            using (HistoryReplay.EnterReplay())
            using (redo ? null : HistoryReplay.EnterUndo())
            {
                if (redo)
                    transaction.Apply();
                else
                    transaction.Revert();
            }
        }
        catch (Exception ex) when (transaction.HasUncertainFailure)
        {
            // Preserve all committed history, but neither direction can safely
            // replay from this uncertain model state. New edits start above this
            // boundary and remain undoable without revisiting the failed operation.
            _logger.LogError(
                ex,
                "History replay partially failed; preserving history and blocking replay across the failure boundary."
            );
            RestrictReplayToCurrentIndex_NoLock();
            if (ReferenceEquals(transaction, _currentTransaction))
                _currentTransaction = CreateTransaction();
            throw new HistoryReplayException(ex);
        }
    }

    private void RestrictReplayToCurrentIndex_NoLock()
    {
        _minimumReplayIndex = _undoStack.Count;
        _maximumReplayIndex = _undoStack.Count;
    }

    public IDisposable Subscribe(IOperationObserver observer)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(observer);

        var subscription = observer.Operations.Subscribe(Record);
        lock (_subscriptions)
        {
            _subscriptions.Add(subscription);
        }
        return subscription;
    }

    public HistoryTransaction? PeekUndo()
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            return _undoStack.Count > 0 ? _undoStack.Peek() : null;
        }
    }

    public HistoryTransaction? PeekRedo()
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            return _redoStack.Count > 0 ? _redoStack.Peek() : null;
        }
    }

    public void Record(Action doAction, Action undoAction)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(doAction);
        ArgumentNullException.ThrowIfNull(undoAction);

        var operation = CustomOperation.Create(doAction, undoAction, _sequenceGenerator);
        Record(operation);
    }

    private void NotifyStateChanged()
    {
        Interlocked.Increment(ref _changeVersion);
        _stateChanged.OnNext(new HistoryState(CanUndo, CanRedo, UndoCount, RedoCount));
    }

    // FaultIsolatedSubject isolates subscriber exceptions from the operation that fires this.
    private void FireBeforeMutation()
    {
        if (_beforeMutationDispatch.Value is { IsActive: true })
            return;
        BeforeMutationDispatch? previous = _beforeMutationDispatch.Value;
        var dispatch = new BeforeMutationDispatch();
        _beforeMutationDispatch.Value = dispatch;
        try
        {
            // A flushed debounced edit belongs to the user, not to an agent whose mutation is
            // flushing it: a listener may record and commit its own pending work from here.
            using (HistoryOriginScope.Enter(null))
            {
                _beforeMutation.OnNext(System.Reactive.Unit.Default);
            }
        }
        finally
        {
            dispatch.Complete();
            _beforeMutationDispatch.Value = previous;
        }
    }

    private sealed class BeforeMutationDispatch
    {
        private int _active = 1;
        public bool IsActive => Volatile.Read(ref _active) != 0;

        public void Complete() => Volatile.Write(ref _active, 0);
    }

    // For writes history must not record, such as a relink; handlers keep recorded children as during a replay.
    internal IDisposable SuppressRecording()
    {
        ThrowIfDisposed();
        return HistoryReplay.Enter();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        DropEditSessions();
        lock (_subscriptions)
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }
            _subscriptions.Clear();
        }
        lock (_lock)
        {
            _entrySubscribers.Clear();
        }
        _stateChanged.OnCompleted();
        _stateChanged.Dispose();
        _beforeMutation.OnCompleted();
        _beforeMutation.Dispose();
        _beforeReplay.OnCompleted();
        _beforeReplay.Dispose();
        _undoStack.Clear();
        _redoStack.Clear();
    }
}

public readonly record struct HistoryState(bool CanUndo, bool CanRedo, int UndoCount, int RedoCount);
